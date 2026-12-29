using System;

namespace Visual;

/// <summary>What the page's sliders say.</summary>
readonly record struct Settings(int Threads, float Size, float Wind, float Tension, int Sparks, float Glow);

/// <summary>The pointer, in the units of the net. It is null when it is away.</summary>
readonly record struct Pointer(float X, float Y, bool Down);

/// <summary>A place on the net as it appears on the screen.</summary>
readonly record struct Spot(float X, float Y, float Near, float Light);

/// <summary>
/// A net of threads that hangs between its corners. Every knot is pulled by
/// its neighbors, so that a push or a gust of wind runs through the net.
/// </summary>
sealed class Net
{
    // The net is as wide as this, and its middle is at (0, 0).
    public const float Width = 2f, Height = 1.2f;
    const float Camera = 3.4f;
    const float TimeStep = 1 / 120f;

    struct Knot
    {
        // Where it belongs, how far it is from there, and how fast it moves.
        public float HomeX, HomeY, X, Y, Z, SpeedX, SpeedY, SpeedZ;
        // How firmly something else holds it there.
        public float Hold;
        // How much of it is between the fingers, and where it was then.
        public float Grip, GripX, GripY;
        // In front of the camera.
        public float FrontX, FrontY, FrontZ;
        public Spot Spot;
    }

    readonly Knot[] _knots;
    readonly float _cell;
    float _rest, _yaw, _pitch, _gripX, _gripY;
    bool _wasDown, _gripped;

    public Net(int threads)
    {
        Columns = threads + 1;
        _cell = Width / threads;
        Rows = (int)MathF.Round(Height / _cell) + 1;
        _knots = new Knot[Columns * Rows];
        for (int row = 0; row < Rows; row++)
        {
            for (int column = 0; column < Columns; column++)
            {
                ref Knot knot = ref At(column, row);
                knot.HomeX = (column - (Columns - 1) / 2f) * _cell;
                knot.HomeY = (row - (Rows - 1) / 2f) * _cell;
                knot.Hold = IsHeld(column, row) ? 900 : 5;
                // It drops into place at the start.
                knot.Z = -1.1f + 0.5f * MathF.Sin(knot.HomeX * 3 + knot.HomeY * 2);
                knot.Y = -0.35f;
            }
        }
    }

    public int Columns { get; }

    public int Rows { get; }

    public int Threads => Columns - 1;

    public Spot this[int column, int row] => At(column, row).Spot;

    ref Knot At(int column, int row) => ref _knots[row * Columns + column];

    /// <summary>Whether a rope is tied to this knot.</summary>
    public bool IsHeld(int column, int row) =>
        (row == 0 || row == Rows - 1) && (column == 0 || column == Columns - 1);

    /// <summary>Takes over the movement of a net with another number of threads.</summary>
    public void Continue(Net old)
    {
        foreach (ref Knot knot in _knots.AsSpan())
        {
            int column = (int)Math.Clamp(knot.HomeX / old._cell + old.Columns / 2f, 0, old.Columns - 1);
            int row = (int)Math.Clamp(knot.HomeY / old._cell + old.Rows / 2f, 0, old.Rows - 1);
            ref Knot from = ref old.At(column, row);
            (knot.X, knot.Y, knot.Z) = (from.X, from.Y, from.Z);
            (knot.SpeedX, knot.SpeedY, knot.SpeedZ) = (from.SpeedX, from.SpeedY, from.SpeedZ);
        }
    }

    /// <summary>Moves the net, then works out how it looks.</summary>
    public void Update(float time, float delta, Pointer? pointer, in Settings settings)
    {
        Grab(pointer);
        _rest += delta;
        while (_rest >= TimeStep)
        {
            _rest -= TimeStep;
            Step(time - _rest, pointer, settings);
        }
        _yaw = 0.24f * MathF.Sin(time * 0.37f);
        _pitch = 0.12f * MathF.Sin(time * 0.29f + 1);
        Look();
    }

    void Grab(Pointer? pointer)
    {
        Pointer finger = pointer.GetValueOrDefault();
        if (finger.Down && !_wasDown)
        {
            (_gripX, _gripY) = (finger.X, finger.Y);
            float reach = 0.075f, nearest = float.MaxValue;
            foreach (ref Knot knot in _knots.AsSpan())
            {
                float distance = Square(knot.Spot.X - _gripX) + Square(knot.Spot.Y - _gripY);
                nearest = MathF.Min(nearest, distance);
                knot.Grip = MathF.Exp(-distance / (2 * reach * reach));
                (knot.GripX, knot.GripY) = (knot.X, knot.Y);
            }
            _gripped = nearest < reach * reach;
        }
        // It slips out of the fingers when it is pulled too far.
        if (!finger.Down || Square(finger.X - _gripX) + Square(finger.Y - _gripY) > 0.55f)
            _gripped = false;
        _wasDown = finger.Down;
    }

    void Step(float time, Pointer? pointer, in Settings settings)
    {
        float speed = 1.1f + 2.6f * settings.Tension;
        // More than this is too much for the time step, and the net would explode.
        float tension = MathF.Min(Square(speed / _cell), 5000);
        float smooth = 0.004f / Square(_cell);
        float drag = MathF.Exp(-(1.1f + 1.2f * settings.Tension) * TimeStep);
        float wind = 5.5f * settings.Wind;

        for (int row = 0, i = 0; row < Rows; row++)
        {
            for (int column = 0; column < Columns; column++, i++)
            {
                ref Knot knot = ref _knots[i];
                float pullX = 0, pullY = 0, pullZ = 0, dragX = 0, dragY = 0, dragZ = 0;
                if (column > 0) Pull(knot, _knots[i - 1]);
                if (column < Columns - 1) Pull(knot, _knots[i + 1]);
                if (row > 0) Pull(knot, _knots[i - Columns]);
                if (row < Rows - 1) Pull(knot, _knots[i + Columns]);

                void Pull(in Knot knot, in Knot other)
                {
                    pullX += other.X - knot.X;
                    pullY += other.Y - knot.Y;
                    pullZ += other.Z - knot.Z;
                    dragX += other.SpeedX - knot.SpeedX;
                    dragY += other.SpeedY - knot.SpeedY;
                    dragZ += other.SpeedZ - knot.SpeedZ;
                }

                float gust = wind * (MathF.Sin(1.9f * knot.HomeX - 1.7f * time) * MathF.Cos(1.3f * knot.HomeY + 0.8f * time)
                    + 0.6f * MathF.Sin(4.1f * knot.HomeX + 2.3f * knot.HomeY - 3.1f * time));
                float forceX = tension * pullX + smooth * dragX - knot.Hold * knot.X + 0.12f * gust;
                float forceY = tension * pullY + smooth * dragY - knot.Hold * knot.Y;
                float forceZ = tension * pullZ + smooth * dragZ - knot.Hold * knot.Z + gust;

                if (pointer is { } finger)
                {
                    if (_gripped)
                    {
                        // Follow the fingers, and come a little closer.
                        float grip = 1400 * knot.Grip, hand = 45 * knot.Grip;
                        forceX += grip * (knot.GripX + finger.X - _gripX - knot.X) - hand * knot.SpeedX;
                        forceY += grip * (knot.GripY + finger.Y - _gripY - knot.Y) - hand * knot.SpeedY;
                        forceZ += grip * (0.25f - knot.Z) - hand * knot.SpeedZ;
                    }
                    else
                    {
                        // Push it back, like a ball in the net.
                        float dx = knot.Spot.X - finger.X, dy = knot.Spot.Y - finger.Y;
                        float inside = 1 - (dx * dx + dy * dy) / 0.09f;
                        if (inside > 0)
                        {
                            forceZ -= 85 * inside * inside;
                            forceX += 60 * inside * dx;
                            forceY += 60 * inside * dy;
                        }
                    }
                }

                knot.SpeedX = (knot.SpeedX + forceX * TimeStep) * drag;
                knot.SpeedY = (knot.SpeedY + forceY * TimeStep) * drag;
                knot.SpeedZ = (knot.SpeedZ + forceZ * TimeStep) * drag;
            }
        }
        foreach (ref Knot knot in _knots.AsSpan())
        {
            // However wild the pointer is, the net stays in front of the camera.
            knot.X = Math.Clamp(knot.X + knot.SpeedX * TimeStep, -1.2f, 1.2f);
            knot.Y = Math.Clamp(knot.Y + knot.SpeedY * TimeStep, -1.2f, 1.2f);
            knot.Z = Math.Clamp(knot.Z + knot.SpeedZ * TimeStep, -2.5f, 1);
        }
    }

    /// <summary>Turns the net in front of the camera, and lights it from the top left.</summary>
    void Look()
    {
        float sinYaw = MathF.Sin(_yaw), cosYaw = MathF.Cos(_yaw), sinPitch = MathF.Sin(_pitch), cosPitch = MathF.Cos(_pitch);
        foreach (ref Knot knot in _knots.AsSpan())
        {
            float x = knot.HomeX + knot.X, y = knot.HomeY + knot.Y, z = knot.Z;
            (x, z) = (x * cosYaw + z * sinYaw, z * cosYaw - x * sinYaw);
            (y, z) = (y * cosPitch - z * sinPitch, y * sinPitch + z * cosPitch);
            (knot.FrontX, knot.FrontY, knot.FrontZ) = (x, y, z);
        }
        for (int row = 0; row < Rows; row++)
        {
            for (int column = 0; column < Columns; column++)
            {
                ref Knot left = ref At(Math.Max(column - 1, 0), row), right = ref At(Math.Min(column + 1, Columns - 1), row);
                ref Knot above = ref At(column, Math.Max(row - 1, 0)), below = ref At(column, Math.Min(row + 1, Rows - 1));
                float ax = right.FrontX - left.FrontX, ay = right.FrontY - left.FrontY, az = right.FrontZ - left.FrontZ;
                float bx = below.FrontX - above.FrontX, by = below.FrontY - above.FrontY, bz = below.FrontZ - above.FrontZ;
                float nx = ay * bz - az * by, ny = az * bx - ax * bz, nz = ax * by - ay * bx;
                float length = MathF.Sqrt(nx * nx + ny * ny + nz * nz) + 1e-9f;
                float light = (-0.46f * nx - 0.6f * ny + 0.655f * nz) / length;
                ref Knot knot = ref At(column, row);
                float near = Camera / MathF.Max(0.6f, Camera - knot.FrontZ);
                knot.Spot = new(knot.FrontX * near, knot.FrontY * near, near, Math.Clamp(light, 0, 1));
            }
        }
    }

    /// <summary>Where a point between the knots is, from its place on the flat net.</summary>
    public Spot Find(float x, float y)
    {
        float column = Math.Clamp(x / _cell + (Columns - 1) / 2f, 0, Columns - 1.001f);
        float row = Math.Clamp(y / _cell + (Rows - 1) / 2f, 0, Rows - 1.001f);
        int i = (int)column, j = (int)row;
        float s = column - i, t = row - j;
        return Between(Between(At(i, j).Spot, At(i + 1, j).Spot, s), Between(At(i, j + 1).Spot, At(i + 1, j + 1).Spot, s), t);
    }

    public static Spot Between(in Spot a, in Spot b, float t) => new(
        a.X + (b.X - a.X) * t,
        a.Y + (b.Y - a.Y) * t,
        a.Near + (b.Near - a.Near) * t,
        a.Light + (b.Light - a.Light) * t);

    static float Square(float x) => x * x;
}
