// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.InteropServices;

namespace System.Threading
{
    /// <summary>
    /// Built-in functions of the component model for asynchronous exports, and the clock of WASI 0.3. WasiApp.CoreCLR.targets
    /// excludes these imports from WASI 0.2 components.
    /// </summary>
    internal static unsafe class WasiAsyncInterop
    {
        private const string Root = "$root";
        private const string MonotonicClock = "wasi:clocks/monotonic-clock@0.3.0";

        // The storage of the current export, which its callback can read.
        [DllImport(Root, EntryPoint = "[context-get-0]"), WasmImportLinkage]
        internal static extern int GetContext();

        [DllImport(Root, EntryPoint = "[context-set-0]"), WasmImportLinkage]
        internal static extern void SetContext(int value);

        [DllImport(Root, EntryPoint = "[waitable-set-new]"), WasmImportLinkage]
        internal static extern int NewWaitableSet();

        [DllImport(Root, EntryPoint = "[waitable-set-drop]"), WasmImportLinkage]
        internal static extern void DropWaitableSet(int waitableSet);

        // Moves a waitable to a set, or out of any set if it is 0.
        [DllImport(Root, EntryPoint = "[waitable-join]"), WasmImportLinkage]
        internal static extern void JoinWaitableSet(int waitable, int waitableSet);

        [DllImport(Root, EntryPoint = "[subtask-cancel]"), WasmImportLinkage]
        internal static extern uint CancelSubtask(int subtask);

        [DllImport(Root, EntryPoint = "[subtask-drop]"), WasmImportLinkage]
        internal static extern void DropSubtask(int subtask);

        // The readable end is in the lower half of the result, the writable end in the upper half.
        [DllImport(Root, EntryPoint = "[future-new-unit]"), WasmImportLinkage]
        internal static extern long NewFuture();

        [DllImport(Root, EntryPoint = "[async-lower][future-read-unit]"), WasmImportLinkage]
        internal static extern uint ReadFuture(int reader, void* buffer);

        [DllImport(Root, EntryPoint = "[async-lower][future-write-unit]"), WasmImportLinkage]
        internal static extern uint WriteFuture(int writer, void* buffer);

        // Also succeeds if the read has completed, but its event was not delivered yet.
        [DllImport(Root, EntryPoint = "[future-cancel-read-unit]"), WasmImportLinkage]
        internal static extern uint CancelReadFuture(int reader);

        [DllImport(Root, EntryPoint = "[future-drop-readable-unit]"), WasmImportLinkage]
        internal static extern void DropFutureReader(int reader);

        [DllImport(Root, EntryPoint = "[future-drop-writable-unit]"), WasmImportLinkage]
        internal static extern void DropFutureWriter(int writer);

        // Returns the status of the subtask, and its handle in the bits above.
        [DllImport(MonotonicClock, EntryPoint = "[async-lower]wait-for"), WasmImportLinkage]
        internal static extern uint WaitFor(ulong nanoseconds);
    }
}
