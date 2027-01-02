// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;

namespace System.Threading
{
    // An export with the callback ABI of WASI 0.3 returns to the host while it waits, so that the host can call other exports
    // of the same instance in the meantime. It waits for a signal, which it gets when its task has completed. The thread pool
    // and the poll thread do everything else.
    //
    // The host only calls one of these exports or callbacks at a time, and all of them on the main thread, even if they block.
    internal static partial class WasiEventLoop
    {
        // The read of a future has completed.
        private const int EventFutureRead = 4;

        private static readonly Dictionary<int, Export> s_exports = new();
        private static int s_lastExportId;

        /// <summary>Runs an asynchronous export that has just started, until it has completed or has to wait.</summary>
        /// <param name="resultTask">The task that completes when the result is available.</param>
        /// <param name="returnResult">Returns the result to the caller with task.return. It is called when <paramref name="resultTask"/> has completed.</param>
        /// <param name="completionTask">
        /// The task that completes when the export has nothing left to do, such as writing to a stream that is a part of the
        /// result. It can be the same as <paramref name="resultTask"/>.
        /// </param>
        /// <returns>What the export has to return.</returns>
        [StackTraceHidden]
        internal static int StartExport(Task resultTask, Action? returnResult, Task completionTask)
        {
            int id = ++s_lastExportId;
            var export = new Export(resultTask, returnResult, completionTask);
            s_exports.Add(id, export);
            WasiAsyncInterop.SetContext(id);
            return RunExport(id, export);
        }

        /// <summary>Continues an asynchronous export in its callback.</summary>
        /// <returns>What the callback has to return.</returns>
        [StackTraceHidden]
        internal static int ContinueExport(int eventCode, int waitable, uint payload)
        {
            int id = WasiAsyncInterop.GetContext();
            Export export = s_exports[id];
            if (eventCode != EventFutureRead)
            {
                // A request to cancel the export is ignored, as .NET has no token for it. The signal is still to come.
                return export.WaitCode;
            }

            Debug.Assert(waitable == export.SignalReader);
            WasiAsyncInterop.JoinWaitableSet(export.SignalReader, 0);
            DropSignal(export.SignalReader, export.SignalWriter);
            return RunExport(id, export);
        }

        [StackTraceHidden]
        private static int RunExport(int id, Export export)
        {
            if (!export.HasReturned)
            {
                if (!export.ResultTask.IsCompleted)
                {
                    return StartWait(export, export.ResultTask);
                }

                // Only the export itself can return its result.
                export.HasReturned = true;
                export.ReturnResult?.Invoke();
            }

            if (!export.CompletionTask.IsCompleted)
            {
                return StartWait(export, export.CompletionTask);
            }

            s_exports.Remove(id);
            if (export.WaitableSet != 0)
            {
                WasiAsyncInterop.DropWaitableSet(export.WaitableSet);
            }
            return CallbackCodeExit;
        }

        private static int StartWait(Export export, Task task)
        {
            if (export.WaitableSet == 0)
            {
                export.WaitableSet = WasiAsyncInterop.NewWaitableSet();
            }

            (export.SignalReader, export.SignalWriter) = NewSignal();
            WasiAsyncInterop.JoinWaitableSet(export.SignalReader, export.WaitableSet);
            task.ContinueWith(
                static (_, writer) => CompleteFuture((int)writer!),
                export.SignalWriter,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return export.WaitCode;
        }

        private sealed class Export(Task resultTask, Action? returnResult, Task completionTask)
        {
            public Task ResultTask { get; } = resultTask;
            public Action? ReturnResult { get; } = returnResult;
            public Task CompletionTask { get; } = completionTask;
            public bool HasReturned { get; set; }

            public int WaitableSet { get; set; }
            public int WaitCode => CallbackCodeWait | (WaitableSet << CallbackCodeShift);

            // The ends of the future that wakes this export up.
            public int SignalReader { get; set; }
            public int SignalWriter { get; set; }
        }
    }
}
