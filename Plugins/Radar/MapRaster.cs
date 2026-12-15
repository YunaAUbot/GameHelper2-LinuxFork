namespace Radar;

using System;

// The quad spans the original grid. Only its sampled texture is reduced.
internal readonly record struct MapRaster(int Width, int Height)
{
    public static MapRaster Fit(int width, int height, int maxWidth, int maxHeight, int availableBytes)
    {
        // Bound the working set on non-native renderers too.
        int pixels = Math.Min(availableBytes, 32 * 1024 * 1024) / sizeof(uint);
        if (width <= 0 || height <= 0 || pixels <= 0 || maxWidth <= 0 || maxHeight <= 0) return default;
        double scale = Math.Min(1, Math.Min((double)Math.Min(maxWidth, 8192) / width,
                                          (double)Math.Min(maxHeight, 8192) / height));
        scale = Math.Min(scale, Math.Sqrt((double)pixels / ((long)width * height)));
        // Very thin maps may round one side up to a single texel.
        int w = Math.Clamp((int)(width * scale), 1, pixels);
        int h = Math.Clamp((int)(height * scale), 1, pixels / w);
        return new(w, h);
    }

    public int Offset(int x, int y, int gridWidth, int gridHeight) =>
        (int)((long)y * Height / gridHeight) * Width + (int)((long)x * Width / gridWidth);
}
