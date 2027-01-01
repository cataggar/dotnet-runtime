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
        /// <returns>
        /// An error or Error.SUCCESS. Error.ENOTSUP if the C library can't wait for waitables, or can't wait for file
        /// descriptors without blocking.
        /// </returns>
        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_WasiPollWaitables")]
        internal static unsafe partial Error WasiPollWaitables(PollEvent* pollEvents, uint eventCount, WasiWaitable* waitables, uint waitableCount, int timeout, uint* triggered);

        /// <summary>
        /// Starts to wait like <see cref="Poll(PollEvent*, uint, int, uint*)"/>, but does not block. Adds what has to be waited
        /// for to a waitable set. If this succeeds, <see cref="WasiFinishPoll"/> has to be called exactly once.
        /// </summary>
        /// <param name="pollEvents">The file descriptors, and the events to wait for.</param>
        /// <param name="eventCount">The number of file descriptors.</param>
        /// <param name="waitableSet">The waitable set, which has to exist until <see cref="WasiFinishPoll"/>.</param>
        /// <param name="poll">Identifies the wait.</param>
        /// <param name="ready">1 if a file descriptor is ready already, and otherwise 0.</param>
        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_WasiStartPoll")]
        internal static unsafe partial Error WasiStartPoll(PollEvent* pollEvents, uint eventCount, int waitableSet, nint* poll, int* ready);

        /// <summary>Ends a wait that <see cref="WasiStartPoll"/> has started.</summary>
        /// <param name="poll">Identifies the wait.</param>
        /// <param name="eventCode">The code of an event of the waitable set, or 0 to end the wait without one.</param>
        /// <param name="waitable">The waitable of the event.</param>
        /// <param name="payload">The payload of the event.</param>
        /// <param name="pollEvents">The same file descriptors and events as for <see cref="WasiStartPoll"/>.</param>
        /// <param name="handled">1 if the event belonged to the wait, and otherwise 0.</param>
        [LibraryImport(Libraries.SystemNative, EntryPoint = "SystemNative_WasiFinishPoll")]
        internal static unsafe partial Error WasiFinishPoll(nint poll, int eventCode, int waitable, uint payload, PollEvent* pollEvents, int* handled);
    }
}
