using System.Buffers.Binary;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Serialization;

namespace Video2Subtitle.Core.Audio;

public sealed class AudioTrackUnavailableException() : IOException("音频还没按当前音轨重新抽取，请完成抽音后重新载入。");

public sealed class WaveformCache(ToolLocator tools, IProcessRunner runner)
{
    private const uint Magic = 0x46573256; // V2WF
    private const int Version = 2, HashBytes = 32, HeaderBytes = 32 + HashBytes;
    private readonly record struct Stamp(long Size, long Modified)
    {
        public static Stamp Read(string path)
        {
            var file = new FileInfo(path);
            if (!file.Exists) throw new FileNotFoundException("没有音频，请先完成抽音。");
            return new(file.Length, file.LastWriteTimeUtc.Ticks);
        }
    }

    public async Task<WaveformData> LoadAsync(ProjectPaths paths, Project loaded, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        async Task VerifyTrackAsync()
        {
            var current = await AtomicJson.ReadAsync(paths.Manifest, V2sJsonContext.Default.Project, ct);
            if (!ProjectExtraction.SameCompletedAudio(loaded, current))
                throw new AudioTrackUnavailableException();
        }
        var stamp = Stamp.Read(paths.Audio);
        await VerifyTrackAsync();
        var media = loaded.Media;
        byte[] trackHash = Convert.FromHexString(loaded.Stages[StageName.Extract].InputHash!);
        void CheckAudio()
        {
            if (Stamp.Read(paths.Audio) != stamp) throw new IOException("生成波形时音频已变化，请重新载入。");
        }

        if (await ReadAsync(paths.Waveform, stamp, trackHash, media, ct) is { } cached)
        {
            await VerifyTrackAsync();
            CheckAudio();
            return cached;
        }

        using var cells = new MemoryStream();
        long samples = 0;
        var request = new ProcessRequest(tools.Require("ffmpeg"), ["-nostdin", "-v", "error", "-i", paths.Audio,
            "-map", "0:a:0", "-ac", "1", "-ar", "16000", "-f", "s16le", "-c:a", "pcm_s16le", "pipe:1"])
        {
            CollectOutput = false,
            StdoutHandler = async (pcm, token) => samples = await AggregateAsync(pcm, cells, token)
        };
        var result = await runner.RunAsync(request, ct);
        ct.ThrowIfCancellationRequested();
        if (result.ExitCode != 0) throw new IOException($"ffmpeg 波形解码失败（{result.ExitCode}）：{result.StandardError.Trim()}");
        if (samples == 0) throw new InvalidDataException("没有音频样本。");
        byte[] bytes = cells.ToArray();
        await AtomicJson.WriteFileAsync(paths.Waveform, async stream =>
        {
            using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            writer.Write(Magic);
            writer.Write(Version);
            writer.Write(stamp.Size);
            writer.Write(stamp.Modified);
            writer.Write(samples);
            writer.Write(trackHash);
            await stream.WriteAsync(bytes, ct);
            await VerifyTrackAsync();
        }, temp =>
        {
            CheckAudio();
            File.Move(temp, paths.Waveform, true);
        }, ct);
        var wave = new WaveformData(bytes, samples, media);
        await VerifyTrackAsync();
        CheckAudio();
        return wave;
    }

    private static async Task<WaveformData?> ReadAsync(string path, Stamp stamp, byte[] trackHash, MediaInfo media, CancellationToken ct)
    {
        if (!File.Exists(path)) return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var reader = new BinaryReader(stream);
        if (stream.Length < HeaderBytes || reader.ReadUInt32() != Magic || reader.ReadInt32() != Version ||
            reader.ReadInt64() != stamp.Size || reader.ReadInt64() != stamp.Modified) return null;
        long samples = reader.ReadInt64();
        if (samples <= 0 || !reader.ReadBytes(HashBytes).AsSpan().SequenceEqual(trackHash)) return null;
        long length = ((samples - 1) / WaveformData.SamplesPerCell + 1) * 2;
        if (length > Array.MaxLength || length != stream.Length - HeaderBytes) return null;
        var cells = new byte[length];
        await stream.ReadExactlyAsync(cells, ct);
        return new(cells, samples, media);
    }

    private static async Task<long> AggregateAsync(Stream pcm, Stream cells, CancellationToken ct)
    {
        const int bytesPerCell = WaveformData.SamplesPerCell * 2;
        byte[] buffer = new byte[bytesPerCell * 128];
        long samples = 0;
        int read;
        while ((read = await pcm.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            if ((read & 1) != 0) throw new InvalidDataException("PCM 数据不完整。");
            samples += read / 2;
            for (int i = 0; i < read; i += bytesPerCell)
            {
                int end = Math.Min(read, i + bytesPerCell);
                int peak = 0;
                long squares = 0;
                for (int j = i; j < end; j += 2)
                {
                    int value = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(j));
                    peak = Math.Max(peak, Math.Abs(value));
                    squares += value * value;
                }
                cells.WriteByte(WaveformData.Encode(peak / 32768d));
                double rms = Math.Sqrt(squares / ((end - i) / 2d));
                cells.WriteByte(WaveformData.Encode(rms / 32768));
            }
        }
        return samples;
    }
}
