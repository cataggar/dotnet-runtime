using System;

namespace Visual;

/// <summary>Draws the net, the letters on it, and the sparks that run along its threads.</summary>
sealed class Picture
{
    struct Spark
    {
        // The knot that it left, and how far it is on the way to the next one.
        public int Column, Row, Right, Down;
        public float Way, Speed;
        public Color Color;
    }

    static readonly Color s_background = Color.Hex(0x0d0820);
    static readonly Color s_shade = Color.Hex(0x2a1773), s_purple = Color.Hex(0x512bd4), s_light = Color.Hex(0xc4b2ff);
    static readonly Color s_white = Color.Hex(0xffffff), s_lilac = Color.Hex(0xa793f0);
    static readonly Color[] s_sparks = [Color.Hex(0xd9ccff), Color.Hex(0x7fd0ff), Color.Hex(0xff8ad8)];

    readonly Random _random = new(4);
    readonly Spark[] _sparks = new Spark[MaxSparks];
    Net _net = new(DefaultThreads);

    public const int MinThreads = 16, MaxThreads = 46, DefaultThreads = 34, MaxSparks = 160;

    public Picture() => Scatter();

    public Scene Scene { get; } = new();

    public void Draw(float time, float delta, float width, float height, float pointerX, float pointerY, bool pointerDown, Settings settings)
    {
        width = MathF.Max(1, width);
        height = MathF.Max(1, height);
        int threads = Math.Clamp(settings.Threads, MinThreads, MaxThreads);
        if (threads != _net.Threads)
        {
            Net old = _net;
            _net = new(threads);
            _net.Continue(old);
            Scatter();
        }

        // Above the middle, because the page has its sliders below.
        float scale = MathF.Min(width / Net.Width, height / Net.Height) * 0.68f * settings.Size;
        float middleX = width / 2, middleY = height * 0.41f;
        Pointer? pointer = pointerX > 0 && pointerX < width && pointerY > 0 && pointerY < height
            ? new((pointerX - middleX) / scale, (pointerY - middleY) / scale, pointerDown)
            : null;
        delta = Math.Clamp(delta, 0, 0.25f);
        _net.Update(time, delta, pointer, settings);

        Scene.Clear();
        Scene.Rect(0, 0, width, height, s_background);
        float thread = MathF.Max(0.8f, 0.085f * scale * Net.Width / threads);
        Ropes();
        Threads();
        Word();
        Sparks();

        Spot OnScreen(Spot spot) => spot with { X = middleX + spot.X * scale, Y = middleY + spot.Y * scale };

        void Ropes()
        {
            foreach (int column in (ReadOnlySpan<int>)[0, _net.Columns - 1])
            {
                foreach (int row in (ReadOnlySpan<int>)[0, _net.Rows - 1])
                {
                    Spot knot = OnScreen(_net[column, row]);
                    float side = column == 0 ? -1 : 1, up = row == 0 ? -1 : 1;
                    Scene.Line(knot.X, knot.Y, knot.X + side * width, knot.Y + up * width * 0.62f, 1.6f * thread, s_shade);
                    Scene.Circle(knot.X, knot.Y, 2.6f * thread, s_light);
                }
            }
        }

        void Threads()
        {
            for (int row = 0; row < _net.Rows; row++)
            {
                for (int column = 0; column < _net.Columns; column++)
                {
                    Spot knot = OnScreen(_net[column, row]);
                    if (column + 1 < _net.Columns)
                        Thread(knot, OnScreen(_net[column + 1, row]), row == 0 || row == _net.Rows - 1);
                    if (row + 1 < _net.Rows)
                        Thread(knot, OnScreen(_net[column, row + 1]), column == 0 || column == _net.Columns - 1);
                    Scene.Circle(knot.X, knot.Y, 0.95f * thread * knot.Near, Lit(knot.Light + 0.08f));
                }
            }
        }

        void Thread(in Spot a, in Spot b, bool hem)
        {
            float near = (a.Near + b.Near) / 2;
            Scene.Line(a.X, a.Y, b.X, b.Y, thread * near * (hem ? 2 : 1), Lit((a.Light + b.Light) / 2));
        }

        void Word()
        {
            if (settings.Glow > 0)
            {
                foreach (ref readonly Letters.Patch patch in Letters.Patches.AsSpan())
                {
                    Spot spot = OnScreen(_net.Find((patch.X0 + patch.X2) / 2, (patch.Y0 + patch.Y2) / 2));
                    Scene.Circle(spot.X, spot.Y, 0.1f * scale * spot.Near, s_lilac, 0.011f * settings.Glow);
                }
            }
            foreach (ref readonly Letters.Patch patch in Letters.Patches.AsSpan())
            {
                Spot a = OnScreen(_net.Find(patch.X0, patch.Y0)), b = OnScreen(_net.Find(patch.X1, patch.Y1));
                Spot c = OnScreen(_net.Find(patch.X2, patch.Y2)), d = OnScreen(_net.Find(patch.X3, patch.Y3));
                Color color = Color.Mix(s_lilac, s_white, Math.Clamp((a.Light + b.Light + c.Light + d.Light) * 0.6f - 0.75f, 0, 1));
                // Twice, so that each pair covers the seam in the other one.
                Scene.Triangle(a, b, d, color);
                Scene.Triangle(b, c, d, color);
                Scene.Triangle(a, b, c, color);
                Scene.Triangle(a, c, d, color);
            }
        }

        void Sparks()
        {
            foreach (ref Spark spark in _sparks.AsSpan(0, Math.Clamp(settings.Sparks, 0, MaxSparks)))
            {
                spark.Way += spark.Speed * delta * threads;
                while (spark.Way >= 1)
                {
                    spark.Way -= 1;
                    spark.Column += spark.Right;
                    spark.Row += spark.Down;
                    Turn(ref spark);
                }
                Spot spot = OnScreen(Net.Between(_net[spark.Column, spark.Row], _net[spark.Column + spark.Right, spark.Row + spark.Down], spark.Way));
                Scene.Circle(spot.X, spot.Y, 6 * thread * spot.Near, spark.Color, 0.08f * settings.Glow);
                Scene.Circle(spot.X, spot.Y, 3.6f * thread * spot.Near, spark.Color, 0.14f * settings.Glow);
                Scene.Circle(spot.X, spot.Y, 1.5f * thread * spot.Near, spark.Color);
            }
        }
    }

    /// <summary>The color of a thread in this light.</summary>
    static Color Lit(float light) => light < 0.62f
        ? Color.Mix(s_shade, s_purple, Math.Clamp((light - 0.25f) / 0.37f, 0, 1))
        : Color.Mix(s_purple, s_light, Math.Clamp((light - 0.62f) / 0.34f, 0, 1));

    void Scatter()
    {
        foreach (ref Spark spark in _sparks.AsSpan())
        {
            spark = new()
            {
                Column = _random.Next(_net.Columns),
                Row = _random.Next(_net.Rows),
                Way = _random.NextSingle(),
                Speed = 0.12f + 0.3f * _random.NextSingle(),
                Color = s_sparks[_random.Next(s_sparks.Length)],
            };
            (spark.Right, spark.Down) = _random.Next(4) switch { 0 => (1, 0), 1 => (-1, 0), 2 => (0, 1), _ => (0, -1) };
            Turn(ref spark);
        }
    }

    /// <summary>Lets a spark change to another thread sometimes, and always at the end of one.</summary>
    void Turn(ref Spark spark)
    {
        while (_random.Next(8) == 0
            || (uint)(spark.Column + spark.Right) >= (uint)_net.Columns
            || (uint)(spark.Row + spark.Down) >= (uint)_net.Rows)
        {
            int side = _random.Next(2) * 2 - 1;
            (spark.Right, spark.Down) = spark.Right != 0 ? (0, side) : (side, 0);
        }
    }
}
