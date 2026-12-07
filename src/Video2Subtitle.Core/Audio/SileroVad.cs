using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Video2Subtitle.Core.Media;

namespace Video2Subtitle.Core.Audio;

public sealed record VadOptions(float Threshold = .5f, float NegThreshold = .35f,
    int MinSpeechMs = 250, int MinSilenceMs = 100, int SpeechPadMs = 30);

public sealed record SpeechInterval(long StartMs, long EndMs);
public sealed record VadResult(long DurationMs, int FrameMs, byte[] Probabilities, SpeechInterval[] Speech)
{
    internal bool IsComplete()
    {
        if (DurationMs < 0 || FrameMs != SileroVad.FrameMs || Probabilities?.LongLength != (DurationMs + FrameMs - 1) / FrameMs ||
            Speech is null) return false;
        long previousEnd = 0;
        foreach (var interval in Speech)
        {
            if (interval is null || interval.StartMs < previousEnd || interval.EndMs <= interval.StartMs || interval.EndMs > DurationMs)
                return false;
            previousEnd = interval.EndMs;
        }
        return true;
    }
}

public sealed class SileroVad(ToolLocator tools, IProcessRunner runner)
{
    public const int FrameMs = 32;
    internal const string ModelVersion = "silero-v6.3";
    private const int FrameSamples = 512, ContextSamples = 64;

    public async Task<VadResult> AnalyzeAsync(string audioPath, VadOptions options, CancellationToken ct)
    {
        var probabilities = new List<float>();
        long samples = 0;
        using var settings = new SessionOptions { InterOpNumThreads = 1, IntraOpNumThreads = 1 };
        using var session = new InferenceSession(Path.Combine(AppContext.BaseDirectory, "Assets", "silero_vad.onnx"), settings);
        var request = new ProcessRequest(tools.Require("ffmpeg"), ["-v", "error", "-nostdin", "-i", audioPath,
            "-f", "f32le", "-ac", "1", "-ar", "16000", "pipe:1"])
        {
            StdoutHandler = async (stream, token) =>
            {
                var frame = new byte[FrameSamples * sizeof(float)];
                var input = new float[ContextSamples + FrameSamples];
                var state = new float[256];
                using var x = OrtValue.CreateTensorValueFromMemory(input, [1, input.Length]);
                using var h = OrtValue.CreateTensorValueFromMemory(state, [2, 1, 128]);
                using var sr = OrtValue.CreateTensorValueFromMemory(new long[] { 16000 }, []);
                using var output = OrtValue.CreateTensorValueFromMemory(new float[1], [1, 1]);
                using var next = OrtValue.CreateTensorValueFromMemory(new float[256], [2, 1, 128]);
                using var run = new RunOptions();
                string[] inputs = ["input", "state", "sr"], outputs = ["output", "stateN"];
                OrtValue[] inputValues = [x, h, sr], outputValues = [output, next];
                while (true)
                {
                    int count = await stream.ReadAtLeastAsync(frame, frame.Length, throwOnEndOfStream: false, token);
                    if (count == 0) break;
                    if (count % sizeof(float) != 0) throw new InvalidDataException(Messages.IncompletePCMSample);
                    samples += count / sizeof(float);
                    Array.Clear(frame, count, frame.Length - count);
                    MemoryMarshal.Cast<byte, float>(frame).CopyTo(input.AsSpan(ContextSamples));
                    session.Run(run, inputs, inputValues, outputs, outputValues);
                    probabilities.Add(output.GetTensorDataAsSpan<float>()[0]);
                    next.GetTensorDataAsSpan<float>().CopyTo(state);
                    input.AsSpan(FrameSamples, ContextSamples).CopyTo(input);
                }
            }
        };
        var result = await runner.RunAsync(request, ct);
        if (result.ExitCode != 0) throw new IOException(UiCulture.Format(Messages.FfmpegDecodingFailed, result.StandardError));
        long durationMs = (samples + 15) / 16;
        return new(durationMs, FrameMs, probabilities.Select(p => (byte)MathF.Round(Math.Clamp(p, 0, 1) * 255)).ToArray(),
            SpeechTimestamps(probabilities, durationMs, options));
    }

    public static SpeechInterval[] SpeechTimestamps(IReadOnlyList<float> probabilities, long durationMs, VadOptions options)
    {
        if (!(options.NegThreshold >= 0 && options.NegThreshold <= options.Threshold && options.Threshold <= 1) ||
            options.MinSpeechMs < 0 || options.MinSilenceMs < 0 || options.SpeechPadMs < 0)
            throw new ArgumentOutOfRangeException(nameof(options));
        var speech = new List<SpeechInterval>();
        long? start = null, silence = null;
        for (int i = 0; i < probabilities.Count; i++)
        {
            long time = (long)i * FrameMs;
            if (probabilities[i] >= options.Threshold)
            {
                start ??= time;
                silence = null;
            }
            else if (start.HasValue && probabilities[i] < options.NegThreshold)
            {
                silence ??= time;
                if (time - silence.Value < options.MinSilenceMs) continue;
                if (silence.Value - start.Value > options.MinSpeechMs)
                    speech.Add(new(start.Value, silence.Value));
                start = silence = null;
            }
        }
        if (start.HasValue && durationMs - start.Value > options.MinSpeechMs)
            speech.Add(new(start.Value, durationMs));

        return speech.Select((s, i) =>
        {
            long left = i == 0 ? s.StartMs : (s.StartMs - speech[i - 1].EndMs) / 2;
            long right = i + 1 == speech.Count ? durationMs - s.EndMs : (speech[i + 1].StartMs - s.EndMs) / 2;
            return new SpeechInterval(s.StartMs - Math.Min(left, options.SpeechPadMs),
                s.EndMs + Math.Min(right, options.SpeechPadMs));
        }).ToArray();
    }
}
