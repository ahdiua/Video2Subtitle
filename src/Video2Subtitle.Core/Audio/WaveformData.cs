using Video2Subtitle.Core.Models;

namespace Video2Subtitle.Core.Audio;

public readonly record struct WaveformColumn(float Peak, float Rms);

/// <summary>10 ms 一格。查询使用视频时间，返回线性振幅。</summary>
public sealed class WaveformData
{
    public const int CellMs = 10;
    internal const int SamplesPerCell = 160;
    private readonly byte[] cells;
    private readonly long offset, duration;
    private readonly double audioEnd;
    private readonly float[] levels = new float[256];

    internal WaveformData(byte[] cells, long samples, MediaInfo media)
    {
        this.cells = cells;
        offset = media.AudioOffsetMs;
        duration = media.DurationMs;
        audioEnd = samples / 16d;

        Span<int> histogram = stackalloc int[256];
        histogram.Clear();
        for (int i = 0; i < cells.Length; i += 2) histogram[cells[i]]++;
        int count = cells.Length / 2;
        int rank = (int)Math.Ceiling(count * .995);
        // 极少有声的素材用有声格的分位数，避免除零。
        if (rank <= histogram[0]) rank = histogram[0] + (int)Math.Ceiling((count - histogram[0]) * .995);
        int reference = 0;
        while (reference < 255 && (rank -= histogram[reference]) > 0) reference++;
        float scale = 1f / Math.Max(1, reference * reference);
        for (int i = 0; i < levels.Length; i++) levels[i] = i * i * scale;
    }

    // 平方根仅用于字节编码，以保留安静素材的精度。读取时平方还原。
    internal static byte Encode(double amplitude) => (byte)Math.Round(255 * Math.Sqrt(Math.Clamp(amplitude, 0, 1)));

    public static WaveformData FromCells(IEnumerable<WaveformColumn> source, MediaInfo media)
    {
        using var bytes = new MemoryStream();
        foreach (var cell in source)
        {
            bytes.WriteByte(Encode(cell.Peak));
            bytes.WriteByte(Encode(cell.Rms));
        }
        return new(bytes.ToArray(), bytes.Length / 2 * SamplesPerCell, media);
    }

    public WaveformColumn[] Sample(long startMs, long endMs, int columns)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(columns);
        var result = new WaveformColumn[columns];
        if (columns == 0 || endMs <= startMs) return result;
        double width = ((double)endMs - startMs) / columns;
        double origin = (double)startMs - offset;
        double first = Math.Max(0, -(double)offset);
        double last = Math.Min(audioEnd, (double)duration - offset);
        for (int i = 0; i < columns; i++)
        {
            double left = Math.Max(first, origin + i * width);
            double right = Math.Min(last, origin + (i + 1) * width);
            if (right <= left) continue;
            int begin = (int)(left / CellMs), end = (int)Math.Ceiling(right / CellMs);
            byte peak = 0;
            double energy = 0;
            for (int j = begin; j < end; j++)
            {
                peak = Math.Max(peak, cells[2 * j]);
                double rms = levels[cells[2 * j + 1]];
                double overlap = Math.Min(right, (j + 1L) * CellMs) - Math.Max(left, (long)j * CellMs);
                energy += rms * rms * overlap;
            }
            result[i] = new(Math.Min(1, levels[peak]), (float)Math.Min(1, Math.Sqrt(energy / width)));
        }
        return result;
    }
}
