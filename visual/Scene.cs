using System;
using System.Runtime.InteropServices;

namespace Visual;

/// <summary>What a shape is. The numbers are those of `shape-tag` in wit/visual.wit.</summary>
enum ShapeTag : uint { FillRect, StrokeRect, FillCircle, StrokeCircle, Line, FillTriangle }

/// <summary>A `draw-shape` of wit/visual.wit, as it lies in memory.</summary>
[StructLayout(LayoutKind.Sequential)]
struct Shape
{
    public ShapeTag Tag;
    public float X0, Y0, X1, Y1, X2, Y2;
    /// <summary>The radius of a circle, or the width of a line.</summary>
    public float Size;
    public float R, G, B, A;
}

/// <summary>A color in linear light, which is what the page wants.</summary>
readonly record struct Color(float R, float G, float B)
{
    public static Color Hex(int rgb) => new(Linear(rgb >> 16), Linear(rgb >> 8), Linear(rgb));

    public static Color operator *(Color c, float f) => new(c.R * f, c.G * f, c.B * f);

    public static Color Mix(Color a, Color b, float t) =>
        new(a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t);

    static float Linear(int channel)
    {
        float c = (channel & 0xff) / 255f;
        return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }
}

/// <summary>The shapes of one frame, in an array that never moves.</summary>
sealed class Scene
{
    /// <summary>The page draws no more than this.</summary>
    public const int Limit = 8192;

    readonly Shape[] _shapes = GC.AllocateArray<Shape>(Limit, pinned: true);

    public int Count { get; private set; }

    public ReadOnlySpan<Shape> Shapes => _shapes.AsSpan(0, Count);

    public nint Address => Marshal.UnsafeAddrOfPinnedArrayElement(_shapes, 0);

    public void Clear() => Count = 0;

    public void Rect(float x, float y, float width, float height, Color color) =>
        Add(ShapeTag.FillRect, x, y, width, height, 0, 0, 0, color, 1);

    public void Circle(float x, float y, float radius, Color color, float alpha = 1) =>
        Add(ShapeTag.FillCircle, x, y, 0, 0, 0, 0, radius, color, alpha);

    public void Line(float x0, float y0, float x1, float y1, float width, Color color, float alpha = 1) =>
        Add(ShapeTag.Line, x0, y0, x1, y1, 0, 0, width, color, alpha);

    public void Triangle(in Spot a, in Spot b, in Spot c, Color color) =>
        Add(ShapeTag.FillTriangle, a.X, a.Y, b.X, b.Y, c.X, c.Y, 0, color, 1);

    void Add(ShapeTag tag, float x0, float y0, float x1, float y1, float x2, float y2, float size, Color color, float alpha)
    {
        if (Count == Limit)
            return;
        ref Shape shape = ref _shapes[Count++];
        shape.Tag = tag;
        shape.X0 = x0;
        shape.Y0 = y0;
        shape.X1 = x1;
        shape.Y1 = y1;
        shape.X2 = x2;
        shape.Y2 = y2;
        shape.Size = size;
        shape.R = color.R;
        shape.G = color.G;
        shape.B = color.B;
        shape.A = alpha;
    }
}
