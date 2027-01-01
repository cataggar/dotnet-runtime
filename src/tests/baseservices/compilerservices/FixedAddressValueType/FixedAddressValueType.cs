// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
//

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Xunit;

public struct Age
{
    public int years;
    public int months;
}

public class FixedClass
{
    [FixedAddressValueType]
    public static Age FixedAge;

    public static unsafe IntPtr AddressOfFixedAge()
    {
        fixed (Age* pointer = &FixedAge)
        {
            return (IntPtr)pointer;
        }
    }
}

// A long needs 8-byte alignment on all platforms but x86.
public struct Distance
{
    public int id;
    public long meters;
}

public class FixedDistanceClass
{
    [FixedAddressValueType]
    public static Distance FixedDistance;

    public static unsafe IntPtr AddressOfMeters() => (IntPtr)Unsafe.AsPointer(ref FixedDistance.meters);
}

public class ThreadDistanceClass
{
    [ThreadStatic]
    [FixedAddressValueType]
    public static Distance FixedDistance;

    public static unsafe IntPtr AddressOfMeters() => (IntPtr)Unsafe.AsPointer(ref FixedDistance.meters);
}

public class FixedDateClass
{
    // A DateTime contains a 64-bit integer.
    [FixedAddressValueType]
    public static DateTime FixedDate;

    public static unsafe IntPtr AddressOfDate() => (IntPtr)Unsafe.AsPointer(ref FixedDate);
}

public class Example
{
    [SkipOnCoreClr("This test is not compatible with GC stress.", RuntimeTestModes.AnyGCStress)]
    [Fact]
    public static int TestEntryPoint()
    {
        for (int i = 0; i < 1000; i++)
        {
            IntPtr fixedPtr1 = FixedClass.AddressOfFixedAge();

            // Garbage collection.
            GC.Collect(3, GCCollectionMode.Forced, true, true);
            GC.WaitForPendingFinalizers();

            // Get addresses of static Age fields after garbage collection.
            IntPtr fixedPtr2 = FixedClass.AddressOfFixedAge();

            if (fixedPtr1 != fixedPtr2)
            {
                return -1;
            }
        }
        return 100;
    }

    [SkipOnCoreClr("This test is not compatible with GC stress.", RuntimeTestModes.AnyGCStress)]
    [Fact]
    public static void AlignedValue()
    {
        IntPtr address = FixedDistanceClass.AddressOfMeters();
        FixedDistanceClass.FixedDistance.meters = long.MaxValue;
        CollectGarbage();

        Assert.Equal(address, FixedDistanceClass.AddressOfMeters());
        Assert.Equal(long.MaxValue, Marshal.ReadInt64(address));
        if (RuntimeInformation.ProcessArchitecture != Architecture.X86)
        {
            Assert.Equal(0, address % sizeof(long));
        }
    }

    [SkipOnCoreClr("This test is not compatible with GC stress.", RuntimeTestModes.AnyGCStress)]
    [Fact]
    public static void AlignedValueInThreadStatic()
    {
        IntPtr address = ThreadDistanceClass.AddressOfMeters();
        ThreadDistanceClass.FixedDistance.meters = long.MaxValue;
        CollectGarbage();

        Assert.Equal(address, ThreadDistanceClass.AddressOfMeters());
        Assert.Equal(long.MaxValue, ThreadDistanceClass.FixedDistance.meters);
    }

    [SkipOnCoreClr("This test is not compatible with GC stress.", RuntimeTestModes.AnyGCStress)]
    [Fact]
    public static void AlignedValueInCollectibleAssembly()
    {
        string path = typeof(Example).Assembly.Location;
        if (path.Length == 0)
        {
            return;
        }

        WeakReference context = UseCollectibleAssembly(path);
        for (int i = 0; i < 10 && context.IsAlive; i++)
        {
            CollectGarbage();
        }

        Assert.False(context.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference UseCollectibleAssembly(string path)
    {
        var context = new AssemblyLoadContext("collectible", isCollectible: true);
        MethodInfo addressOfDate = context.LoadFromAssemblyPath(path)
            .GetType(nameof(FixedDateClass))
            .GetMethod(nameof(FixedDateClass.AddressOfDate));

        IntPtr address = (IntPtr)addressOfDate.Invoke(null, null);
        Assert.NotEqual(FixedDateClass.AddressOfDate(), address);
        CollectGarbage();
        Assert.Equal(address, (IntPtr)addressOfDate.Invoke(null, null));

        context.Unload();
        return new WeakReference(context);
    }

    private static void CollectGarbage()
    {
        // Objects that move if they aren't pinned.
        for (int i = 0; i < 100; i++)
        {
            _ = new byte[1000];
        }

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
    }
}
