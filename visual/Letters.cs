using System;
using System.Collections.Generic;

namespace Visual;

/// <summary>".NET" as patches of cloth that lie on the net and move with it.</summary>
static class Letters
{
    /// <summary>A small piece of a letter: its corners on the flat net.</summary>
    public readonly record struct Patch(float X0, float Y0, float X1, float Y1, float X2, float Y2, float X3, float Y3);

    // The height of the letters, and the thickness of their strokes.
    const float Height = 0.56f, Stroke = 0.17f;

    public static readonly Patch[] Patches = Cut();

    static Patch[] Cut()
    {
        // The height of a letter is 1 here, and y goes down from the top.
        List<Patch> strokes = [];
        float x = 0;

        Bar(0, 1 - 1.15f * Stroke, 1.15f * Stroke, 1);
        x += 0.33f;

        Bar(0, 0, Stroke, 1);
        Bar(0.62f, 0, 0.62f + Stroke, 1);
        strokes.Add(new(x + Stroke * 0.2f, 0, x + Stroke * 1.25f, 0, x + 0.62f + Stroke * 0.8f, 1, x + 0.62f - Stroke * 0.25f, 1));
        x += 0.62f + Stroke + 0.15f;

        Bar(0, 0, Stroke, 1);
        Bar(0, 0, 0.56f, Stroke * 0.92f);
        Bar(0, 0.5f - Stroke * 0.46f, 0.52f, 0.5f + Stroke * 0.46f);
        Bar(0, 1 - Stroke * 0.92f, 0.56f, 1);
        x += 0.56f + 0.09f;

        Bar(0, 0, 0.7f, Stroke * 0.92f);
        Bar(0.35f - Stroke / 2, 0, 0.35f + Stroke / 2, 1);
        x += 0.7f;

        void Bar(float left, float top, float right, float bottom) =>
            strokes.Add(new(x + left, top, x + right, top, x + right, bottom, x + left, bottom));

        // Small pieces bend better.
        const float size = 0.03f;
        List<Patch> patches = [];
        foreach (Patch s in strokes)
        {
            int across = Pieces(s.X1 - s.X0, s.Y1 - s.Y0), down = Pieces(s.X3 - s.X0, s.Y3 - s.Y0);
            for (int i = 0; i < across; i++)
            {
                for (int j = 0; j < down; j++)
                {
                    (float ax, float ay) = Corner(s, i, j);
                    // A little of the next piece too. The page smooths the edges of
                    // a shape, so there would be seams where two of them only touch.
                    float right = i + 1.1f, below = j + 1.1f;
                    (float bx, float by) = Corner(s, right, j);
                    (float cx, float cy) = Corner(s, right, below);
                    (float dx, float dy) = Corner(s, i, below);
                    patches.Add(new(ax, ay, bx, by, cx, cy, dx, dy));
                }
            }

            (float, float) Corner(in Patch s, float i, float j)
            {
                float u = MathF.Min(1, i / across), v = MathF.Min(1, j / down);
                float left = s.X0 + (s.X3 - s.X0) * v, right = s.X1 + (s.X2 - s.X1) * v;
                float top = s.Y0 + (s.Y1 - s.Y0) * u, bottom = s.Y3 + (s.Y2 - s.Y3) * u;
                return ((left + (right - left) * u - x / 2) * Height, (top + (bottom - top) * v - 0.5f) * Height);
            }
        }
        return [.. patches];

        static int Pieces(float dx, float dy) =>
            Math.Max(1, (int)MathF.Round(MathF.Sqrt(dx * dx + dy * dy) * Height / size));
    }
}
