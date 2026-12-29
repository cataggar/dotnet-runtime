using System;

namespace Visual;

/// <summary>Turns shapes into pixels, for hosts that do not draw shapes themselves.</summary>
static class Raster
{
    /// <summary>Writes 8-bit sRGB with alpha, four bytes for each pixel.</summary>
    public static void Paint(ReadOnlySpan<Shape> shapes, int width, int height, Span<byte> pixels)
    {
        // Two by two samples for each pixel.
        int wide = width * 2, high = height * 2;
        var light = new Color[wide * high];
        foreach (ref readonly Shape s in shapes)
        {
            (float left, float top, float right, float bottom) = s.Tag switch
            {
                ShapeTag.FillRect => (s.X0, s.Y0, s.X0 + s.X1, s.Y0 + s.Y1),
                ShapeTag.FillCircle => (s.X0 - s.Size, s.Y0 - s.Size, s.X0 + s.Size, s.Y0 + s.Size),
                ShapeTag.Line => (MathF.Min(s.X0, s.X1) - s.Size, MathF.Min(s.Y0, s.Y1) - s.Size, MathF.Max(s.X0, s.X1) + s.Size, MathF.Max(s.Y0, s.Y1) + s.Size),
                _ => (MathF.Min(s.X0, MathF.Min(s.X1, s.X2)), MathF.Min(s.Y0, MathF.Min(s.Y1, s.Y2)), MathF.Max(s.X0, MathF.Max(s.X1, s.X2)), MathF.Max(s.Y0, MathF.Max(s.Y1, s.Y2))),
            };
            int x0 = (int)Math.Clamp(left * 2, 0, wide), x1 = (int)Math.Clamp(right * 2 + 1, 0, wide);
            int y0 = (int)Math.Clamp(top * 2, 0, high), y1 = (int)Math.Clamp(bottom * 2 + 1, 0, high);
            Color color = new(s.R, s.G, s.B);
            for (int y = y0; y < y1; y++)
            {
                for (int x = x0; x < x1; x++)
                {
                    if (!Covers(s, (x + 0.5f) / 2, (y + 0.5f) / 2))
                        continue;
                    ref Color sample = ref light[y * wide + x];
                    sample = Color.Mix(sample, color, s.A);
                }
            }
        }

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = y * 2 * wide + x * 2, at = (y * width + x) * 4;
                Color a = light[i], b = light[i + 1], c = light[i + wide], d = light[i + wide + 1];
                pixels[at] = Srgb((a.R + b.R + c.R + d.R) / 4);
                pixels[at + 1] = Srgb((a.G + b.G + c.G + d.G) / 4);
                pixels[at + 2] = Srgb((a.B + b.B + c.B + d.B) / 4);
                pixels[at + 3] = 255;
            }
        }
    }

    static bool Covers(in Shape s, float x, float y)
    {
        switch (s.Tag)
        {
            case ShapeTag.FillRect:
                return true;
            case ShapeTag.FillCircle:
                return (x - s.X0) * (x - s.X0) + (y - s.Y0) * (y - s.Y0) <= s.Size * s.Size;
            case ShapeTag.Line:
                float dx = s.X1 - s.X0, dy = s.Y1 - s.Y0;
                float along = Math.Clamp(((x - s.X0) * dx + (y - s.Y0) * dy) / MathF.Max(1e-6f, dx * dx + dy * dy), 0, 1);
                float awayX = x - s.X0 - along * dx, awayY = y - s.Y0 - along * dy;
                return awayX * awayX + awayY * awayY <= s.Size * s.Size / 4;
            default:
                float a = Side(s.X0, s.Y0, s.X1, s.Y1), b = Side(s.X1, s.Y1, s.X2, s.Y2), c = Side(s.X2, s.Y2, s.X0, s.Y0);
                return (a >= 0 && b >= 0 && c >= 0) || (a <= 0 && b <= 0 && c <= 0);
        }

        float Side(float x0, float y0, float x1, float y1) => (x1 - x0) * (y - y0) - (y1 - y0) * (x - x0);
    }

    static byte Srgb(float c)
    {
        c = Math.Clamp(c, 0, 1);
        return (byte)(255 * (c <= 0.0031308f ? 12.92f * c : 1.055f * MathF.Pow(c, 1 / 2.4f) - 0.055f) + 0.5f);
    }
}
