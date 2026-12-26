// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.InteropServices;

internal static partial class Interop
{
    internal static partial class Sys
    {
        /// <summary>
        /// A component model waitable: a subtask, or an end of a stream or future with an operation in progress.
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        internal struct WasiWaitable
        {
            /// <summary>The handle of the waitable.</summary>
            internal int Handle;

            /// <summary>The code of the event that was delivered, or 0. An event is only delivered once.</summary>
            internal int Event;

            /// <summary>The state of the subtask, or the result of the stream or future operation.</summary>
            internal uint Payload;
        }

        /// <summary>
        /// Like <see cref="Poll(PollEvent*, uint, int, uint*)"/>, but also waits for component model waitables.
        /// </summary>
        /// <returns>An error or Error.SUCCESS. Error.ENOTSUP if the C library can't wait for waitables.</returns>
        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_WasiPollWaitables")]
        internal static unsafe partial Error WasiPollWaitables(PollEvent* pollEvents, uint eventCount, WasiWaitable* waitables, uint waitableCount, int timeout, uint* triggered);
    }
}
