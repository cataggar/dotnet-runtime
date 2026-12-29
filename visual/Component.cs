using System;
using System.Runtime.InteropServices;

namespace Visual;

/// <summary>
/// The functions of `wazig:visual/source`, in the form that WebAssembly
/// components use: records and lists are in memory, and a function returns
/// their address. host.cpp calls these.
/// </summary>
static unsafe class Component
{
    struct Utf8
    {
        public byte* Address;
        public int Length;

        // A literal lies in the assembly, which never moves.
        public static implicit operator Utf8(ReadOnlySpan<byte> literal) =>
            new() { Address = (byte*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref MemoryMarshal.GetReference(literal)), Length = literal.Length };
    }

    readonly struct ParamSpec(ReadOnlySpan<byte> name, float min, float max, float value, float step)
    {
        public readonly Utf8 Name = name;
        public readonly float Min = min, Max = max, Default = value, Step = step;
    }

    enum Role : byte { Generator, Effect }

    enum OutputKind : byte { VectorScene, PixelBuffer }

    struct ComponentInfo
    {
        public Utf8 Id, Title, Summary;
        public Role Role;
        public OutputKind PreferredOutput;
        public ParamSpec* Params;
        public int ParamCount;
    }

    struct ShapeList
    {
        public nint Address;
        public int Count;
    }

    struct PixelFrame
    {
        public int Width, Height;
        public byte* Address;
        public int Length;
    }

    static readonly ParamSpec[] s_params = Pinned<ParamSpec>(
    [
        new("Threads"u8, Picture.MinThreads, Picture.MaxThreads, Picture.DefaultThreads, 1),
        new("Size"u8, 0.3f, 1.2f, 1, 0.01f),
        new("Wind"u8, 0, 1, 0.55f, 0.01f),
        new("Tension"u8, 0, 1, 0.45f, 0.01f),
        new("Sparks"u8, 0, Picture.MaxSparks, 60, 1),
        new("Glow"u8, 0, 1, 0.5f, 0.01f),
    ]);

    // What the functions return. The caller is done with it before the next call.
    static readonly ComponentInfo[] s_info = Pinned<ComponentInfo>(1);
    static readonly ShapeList[] s_shapes = Pinned<ShapeList>(1);
    static readonly PixelFrame[] s_frame = Pinned<PixelFrame>(1);
    static byte[] s_pixels = [];

    static readonly Picture s_picture = new();

    /// <summary>The build wants a program. This one only has functions to call.</summary>
    static void Main()
    {
    }

    [UnmanagedCallersOnly(EntryPoint = "visual_describe")]
    static ComponentInfo* Describe()
    {
        s_info[0] = new()
        {
            Id = "dotnet"u8,
            Title = ".NET"u8,
            Summary = "A net with .NET on it, in C#. Push it with the pointer, or press to pull it."u8,
            Role = Role.Generator,
            PreferredOutput = OutputKind.VectorScene,
            Params = Address(s_params),
            ParamCount = s_params.Length,
        };
        return Address(s_info);
    }

    [UnmanagedCallersOnly(EntryPoint = "visual_render_vector")]
    static ShapeList* RenderVector(float time, float delta, uint width, uint height, float pointerX, float pointerY, int pointerDown, float* values, int count)
    {
        s_picture.Draw(time, delta, width, height, pointerX, pointerY, pointerDown != 0, Read(values, count));
        s_shapes[0] = new() { Address = s_picture.Scene.Address, Count = s_picture.Scene.Count };
        return Address(s_shapes);
    }

    /// <summary>The same picture, but small, for hosts that only take pixels.</summary>
    [UnmanagedCallersOnly(EntryPoint = "visual_render_pixels")]
    static PixelFrame* RenderPixels(float time, float delta, uint width, uint height, float pointerX, float pointerY, int pointerDown, float* values, int count)
    {
        float shrink = MathF.Min(1, 360f / Math.Max(1, Math.Max(width, height)));
        int wide = Math.Max(1, (int)(width * shrink)), high = Math.Max(1, (int)(height * shrink));
        s_picture.Draw(time, delta, wide, high, pointerX * shrink, pointerY * shrink, pointerDown != 0, Read(values, count));
        if (s_pixels.Length != wide * high * 4)
            s_pixels = Pinned<byte>(wide * high * 4);
        Raster.Paint(s_picture.Scene.Shapes, wide, high, s_pixels);
        s_frame[0] = new() { Width = wide, Height = high, Address = Address(s_pixels), Length = s_pixels.Length };
        return Address(s_frame);
    }

    static Settings Read(float* values, int count)
    {
        return new((int)MathF.Round(Value(0)), Value(1), Value(2), Value(3), (int)MathF.Round(Value(4)), Value(5));

        float Value(int i)
        {
            ref ParamSpec param = ref s_params[i];
            return i < count && float.IsFinite(values[i]) ? Math.Clamp(values[i], param.Min, param.Max) : param.Default;
        }
    }

    static T[] Pinned<T>(int length) where T : unmanaged => GC.AllocateArray<T>(length, pinned: true);

    static T[] Pinned<T>(ReadOnlySpan<T> values) where T : unmanaged
    {
        T[] array = Pinned<T>(values.Length);
        values.CopyTo(array);
        return array;
    }

    static T* Address<T>(T[] pinned) where T : unmanaged => (T*)Marshal.UnsafeAddrOfPinnedArrayElement(pinned, 0);
}
