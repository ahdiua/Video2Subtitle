namespace Video2Subtitle.Core.Players;

// 同一 XamlRoot 下的布局矩形按边缘换算到物理像素，相邻区域共用舍入后的边。
public readonly record struct VideoBounds(int Left, int Top, int Right, int Bottom)
{
    public bool HasArea => Right > Left && Bottom > Top;
    public bool SameSize(VideoBounds other) => Right - Left == other.Right - other.Left && Bottom - Top == other.Bottom - other.Top;
    public bool Intersects(VideoBounds other) => HasArea && other.HasArea &&
        Left < other.Right && other.Left < Right && Top < other.Bottom && other.Top < Bottom;

    public static VideoBounds FromLayout(double x, double y, double width, double height, double scale)
    {
        int Pixel(double edge) => (int)Math.Round(edge * scale, MidpointRounding.AwayFromZero);
        return new(Pixel(x), Pixel(y), Pixel(x + width), Pixel(y + height));
    }
}
