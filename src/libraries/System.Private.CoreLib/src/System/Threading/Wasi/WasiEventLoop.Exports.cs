// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace System.Threading
{
    // An export with the callback ABI of WASI 0.3 returns to the host while it waits. The host then calls its callback for
    // the next event, and can call other exports of the same instance in the meantime. Only one of them runs at a time.
    //
    // All exports share the event loop. One of them, the waiter, waits for everything that the loop waits for. The others
    // only wait for a signal, which they get when their task has completed or when they have to become the waiter. An export
    // can run the continuations of others, but only the export itself can return its result.
    internal static partial class WasiEventLoop
    {
        // What an export returns to the host. Wait is combined with the waitable set.
        private const int CallbackCodeExit = 0;
        private const int CallbackCodeYield = 1;
        private const int CallbackCodeWait = 2;
        private const int CallbackCodeShift = 4;

        private const uint StatusReturned = 2;
        private const uint StatusMask = 0xF;
        private const int StatusShift = 4;

        // The events of operations with a result: subtasks, and reads and writes of streams and futures.
        private const int EventSubtask = 1;
        private const int EventFutureWrite = 5;

        // How long an export can run before other exports and the host get a turn.
        private const int ExportQuantumMs = 30;

        private static readonly Dictionary<int, Export> s_exports = new();
        private static int s_lastExportId;
        private static Export? s_waiter;
        private static int s_waitableSet;
        private static bool s_areWaitablesJoined;
        private static DescriptorWait? s_descriptorWait;
        private static int s_timerSubtask;
        private static long s_timerDueTimeMs;

        // The export that runs the loop, unless the app waits in it with PollWasiEventLoopUntilResolved.
        private static Export? s_runningExport;

        private static bool s_mainCanReturnToHost;
        private static Task? s_asyncMain;

        /// <summary>
        /// Runs the event loop for an asynchronous export that has just started, until it has completed or has to wait.
        /// </summary>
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
            if (!UsesWaitables)
            {
                throw new PlatformNotSupportedException();
            }

            int id = ++s_lastExportId;
            var export = new Export(id, resultTask, returnResult, completionTask);
            s_exports.Add(id, export);
            WasiAsyncInterop.SetContext(id);
            return RunExport(export);
        }

        /// <summary>Continues an asynchronous export in its callback.</summary>
        /// <returns>What the callback has to return.</returns>
        [StackTraceHidden]
        internal static int ContinueExport(int eventCode, int waitable, uint payload)
        {
            Export export = s_exports[WasiAsyncInterop.GetContext()];
            export.IsWaiting = false;

            // The C library has to see the event before anything else uses the descriptors. What it waited for can also be
            // ready without an event. Continuations only run after both, because they can cancel the other operation.
            DescriptorWait? descriptorWait = s_descriptorWait;
            if (descriptorWait is null || !descriptorWait.Finish(eventCode, waitable, payload))
            {
                HandleEvent(export, eventCode, waitable, payload);
            }
            descriptorWait?.InvokeReadyCallbacks();

            return RunExport(export);
        }

        /// <summary>Takes over an asynchronous Main, if the host of the runtime can return while it waits.</summary>
        [DynamicDependency(nameof(AllowMainToReturnToHost))]
        [DynamicDependency(nameof(StartMain))]
        [DynamicDependency(nameof(ContinueMain))]
        internal static bool TryContinueMainFromHost(Task task)
        {
            // Main can be called again by the app.
            if (!s_mainCanReturnToHost || s_asyncMain is not null)
            {
                return false;
            }

            s_asyncMain = task;
            return true;
        }

        // The host calls this before Main.
        [UnmanagedCallersOnly(EntryPoint = "WasiEventLoop_AllowMainToReturnToHost")]
        private static void AllowMainToReturnToHost()
        {
            s_mainCanReturnToHost = UsesWaitables;
        }

        // The host calls this when Main has returned. The result is 0 if Main wasn't asynchronous or its task has completed.
        [StackTraceHidden]
        [UnmanagedCallersOnly(EntryPoint = "WasiEventLoop_StartMain")]
        private static int StartMain()
        {
            s_mainCanReturnToHost = false;
            return s_asyncMain is null ? CallbackCodeExit : StartExport(s_asyncMain, ReturnMainResult, s_asyncMain);
        }

        // The result is 0 if the task of Main has completed. Environment.ExitCode is then the exit code.
        [StackTraceHidden]
        [UnmanagedCallersOnly(EntryPoint = "WasiEventLoop_ContinueMain")]
        private static int ContinueMain(int eventCode, int waitable, uint payload)
        {
            return ContinueExport(eventCode, waitable, payload);
        }

        [StackTraceHidden]
        private static void ReturnMainResult()
        {
            if (s_asyncMain is Task<int> taskWithExitCode)
            {
                Environment.ExitCode = taskWithExitCode.GetAwaiter().GetResult();
            }
            else
            {
                s_asyncMain!.GetAwaiter().GetResult();
            }
        }

        [StackTraceHidden]
        private static int RunExport(Export export)
        {
            Task? outerMainTask = s_mainTask;
            s_runningExport = export;
            try
            {
                long startTimeMs = Environment.TickCount64;
                while (true)
                {
                    if (!export.HasReturned && export.ResultTask.IsCompleted)
                    {
                        export.HasReturned = true;
                        export.ReturnResult?.Invoke();
                    }

                    if (export.NextTask.IsCompleted)
                    {
                        break;
                    }

                    s_mainTask = export.NextTask;
                    RunWorkItems();

                    if (export.NextTask.IsCompleted)
                    {
                        continue;
                    }

                    if (IsIdle)
                    {
                        if (TryWait(export))
                        {
                            return CallbackCodeWait | (export.WaitableSet << CallbackCodeShift);
                        }
                    }
                    else if (Environment.TickCount64 - startTimeMs >= ExportQuantumMs)
                    {
                        SignalCompletedExports();
                        return CallbackCodeYield;
                    }
                }
            }
            finally
            {
                s_mainTask = outerMainTask;
                s_runningExport = null;
            }

            EndExport(export);
            return CallbackCodeExit;
        }

        // Whether nothing happens until the next event.
        private static bool IsIdle => !s_waitablesCheckScheduled && ThreadPool.PendingWorkItemCount == 0;

        private static bool TryWait(Export export)
        {
            // Another export can already be waiting for the events of the loop. There can still be new ones to wait for.
            if (!TryJoinWaitables())
            {
                return false;
            }

            SignalCompletedExports();

            s_waiter ??= export;
            if (s_waiter == export)
            {
                DropWaitableSet(export);
                export.WaitableSet = s_waitableSet;
            }
            else if (export.WaitableSet == 0)
            {
                export.WaitableSet = WasiAsyncInterop.NewWaitableSet();
            }

            export.IsWaiting = true;
            return true;
        }

        [StackTraceHidden]
        private static void EndExport(Export export)
        {
            s_exports.Remove(export.Id);
            if (s_waiter == export)
            {
                s_waiter = null;
            }
            DropWaitableSet(export);

            SignalCompletedExports();
            if (s_exports.Count > 0 && (s_waiter is null || !IsIdle || !TryJoinWaitables()))
            {
                // This export stops running the loop, so another one has to.
                Export? next = s_waiter;
                if (next is null)
                {
                    foreach (Export other in s_exports.Values)
                    {
                        next = other;
                        break;
                    }
                }
                Signal(next!);
            }
        }

        // Makes the waitable set contain everything that the loop waits for. Returns false if a timer is already due, or a
        // descriptor is already ready.
        private static bool TryJoinWaitables()
        {
            if (s_waitableSet == 0)
            {
                s_waitableSet = WasiAsyncInterop.NewWaitableSet();
            }

            if (!TryJoinTimer())
            {
                return false;
            }

            s_waitables.RemoveAll(static holder => holder.IsCompleted);
            foreach (WaitableHolder holder in s_waitables)
            {
                WasiAsyncInterop.JoinWaitableSet(holder.Waitable, s_waitableSet);
            }
            s_areWaitablesJoined = true;

            return TryStartDescriptorWait();
        }

        private static bool TryStartDescriptorWait()
        {
            // An export that has just started can have used the descriptors, and there can be new operations to wait for.
            if (s_descriptorWait is DescriptorWait previous)
            {
                previous.Finish(eventCode: 0, waitable: 0, payload: 0);
                if (previous.IsAnyReady)
                {
                    previous.InvokeReadyCallbacks();
                    return false;
                }
            }

            s_descriptorHooks.RemoveAll(static hook => hook.IsDisposed);
            (List<DescriptorHook> hooks, List<Interop.PollEvent> pollEvents) = GetPollEvents();
            if (hooks.Count == 0)
            {
                return true;
            }

            var descriptorWait = new DescriptorWait(hooks, pollEvents);
            if (descriptorWait.Start(s_waitableSet))
            {
                s_descriptorWait = descriptorWait;
                return true;
            }

            descriptorWait.InvokeReadyCallbacks();
            return false;
        }

        // The C library can't poll waitables that are in a set.
        private static void LeaveWaitableSet()
        {
            if (s_areWaitablesJoined)
            {
                s_areWaitablesJoined = false;
                foreach (WaitableHolder holder in s_waitables)
                {
                    if (!holder.IsCompleted)
                    {
                        WasiAsyncInterop.JoinWaitableSet(holder.Waitable, 0);
                    }
                }
            }
        }

        private static bool TryJoinTimer()
        {
            long dueTimeMs = TimerQueue.NextDueTimeMs;
            if (s_timerSubtask != 0)
            {
                if (dueTimeMs == s_timerDueTimeMs)
                {
                    return true;
                }

                WasiAsyncInterop.JoinWaitableSet(s_timerSubtask, 0);
                WasiAsyncInterop.CancelSubtask(s_timerSubtask);
                WasiAsyncInterop.DropSubtask(s_timerSubtask);
                s_timerSubtask = 0;
            }

            if (dueTimeMs == long.MaxValue)
            {
                return true;
            }

            long durationMs = dueTimeMs - Environment.TickCount64;
            if (durationMs > 0)
            {
                uint status = WasiAsyncInterop.WaitFor((ulong)durationMs * 1_000_000);
                if ((status & StatusMask) != StatusReturned)
                {
                    s_timerSubtask = (int)(status >> StatusShift);
                    s_timerDueTimeMs = dueTimeMs;
                    WasiAsyncInterop.JoinWaitableSet(s_timerSubtask, s_waitableSet);
                    return true;
                }
            }

            TimerQueue.QueueDueTimers();
            return false;
        }

        private static void HandleEvent(Export export, int eventCode, int waitable, uint payload)
        {
            if (eventCode is < EventSubtask or > EventFutureWrite)
            {
                // There is no event after yielding. A request to cancel the export is ignored, as .NET has no token for it.
                return;
            }

            if (export.SignalReader != 0 && waitable == export.SignalReader)
            {
                export.DropSignal(isDelivered: true);
                return;
            }

            if (eventCode == EventSubtask && (payload & StatusMask) < StatusReturned)
            {
                // The subtask has only started.
                return;
            }

            if (waitable == s_timerSubtask)
            {
                WasiAsyncInterop.DropSubtask(s_timerSubtask);
                s_timerSubtask = 0;
                TimerQueue.QueueDueTimers();
                return;
            }

            foreach (WaitableHolder holder in s_waitables)
            {
                if (holder.Waitable == waitable && !holder.IsCompleted)
                {
                    WasiAsyncInterop.JoinWaitableSet(waitable, 0);
                    holder.IsCompleted = true;
                    holder.SetResult(payload);
                    return;
                }
            }
        }

        private static void SignalCompletedExports()
        {
            foreach (Export export in s_exports.Values)
            {
                if (export.NextTask.IsCompleted)
                {
                    Signal(export);
                }
            }
        }

        private static unsafe void Signal(Export export)
        {
            // An export that doesn't wait is called again anyway.
            if (!export.IsWaiting || export.SignalReader != 0)
            {
                return;
            }

            // Completing the read of a future is an event for the only export that waits for the waitable set.
            long ends = WasiAsyncInterop.NewFuture();
            export.SignalReader = (int)ends;
            export.SignalWriter = (int)(ends >> 32);
            WasiAsyncInterop.ReadFuture(export.SignalReader, null);
            WasiAsyncInterop.JoinWaitableSet(export.SignalReader, export.WaitableSet);
            WasiAsyncInterop.WriteFuture(export.SignalWriter, null);
        }

        private static void DropWaitableSet(Export export)
        {
            // Another event can come before the signal.
            if (export.SignalReader != 0)
            {
                export.DropSignal(isDelivered: false);
            }

            if (export.WaitableSet != 0 && export.WaitableSet != s_waitableSet)
            {
                WasiAsyncInterop.DropWaitableSet(export.WaitableSet);
            }
            export.WaitableSet = 0;
        }

        /// <summary>A wait for file descriptors that doesn't block. The C library adds what it waits for to a waitable set.</summary>
        private sealed unsafe class DescriptorWait(List<DescriptorHook> hooks, List<Interop.PollEvent> pollEvents)
        {
            private nint _poll;

            public bool IsAnyReady
            {
                get
                {
                    foreach (Interop.PollEvent pollEvent in pollEvents)
                    {
                        if (pollEvent.TriggeredEvents != Interop.PollEvents.POLLNONE)
                        {
                            return true;
                        }
                    }

                    return false;
                }
            }

            /// <summary>Starts to wait. Returns false if a descriptor is already ready, and the wait has ended.</summary>
            public bool Start(int waitableSet)
            {
                nint poll;
                int ready;
                fixed (Interop.PollEvent* pollEventsPtr = CollectionsMarshal.AsSpan(pollEvents))
                {
                    FailFastOnError(Interop.Sys.WasiStartPoll(pollEventsPtr, (uint)pollEvents.Count, waitableSet, &poll, &ready));
                }

                _poll = poll;
                if (ready != 0)
                {
                    Finish(eventCode: 0, waitable: 0, payload: 0);
                    return false;
                }

                return true;
            }

            /// <summary>Ends the wait, and returns whether the event belonged to it.</summary>
            public bool Finish(int eventCode, int waitable, uint payload)
            {
                Debug.Assert(_poll != 0);

                int handled;
                fixed (Interop.PollEvent* pollEventsPtr = CollectionsMarshal.AsSpan(pollEvents))
                {
                    FailFastOnError(Interop.Sys.WasiFinishPoll(_poll, eventCode, waitable, payload, pollEventsPtr, &handled));
                }

                _poll = 0;
                s_descriptorWait = null;
                return handled != 0;
            }

            public void InvokeReadyCallbacks() => WasiEventLoop.InvokeReadyCallbacks(hooks, pollEvents);

            private static void FailFastOnError(Interop.Error error)
            {
                if (error != Interop.Error.SUCCESS)
                {
                    Environment.FailFast("Can't wait for file descriptors: " + error);
                }
            }
        }

        private sealed class Export(int id, Task resultTask, Action? returnResult, Task completionTask)
        {
            public int Id { get; } = id;
            public Task ResultTask { get; } = resultTask;
            public Action? ReturnResult { get; } = returnResult;
            public bool HasReturned { get; set; }

            /// <summary>What has to complete before this export can continue.</summary>
            public Task NextTask => HasReturned ? completionTask : ResultTask;

            /// <summary>The set that this export waits for: the one of the loop for the waiter, or its own.</summary>
            public int WaitableSet { get; set; }

            /// <summary>Whether this export has returned to the host to wait for <see cref="WaitableSet"/>.</summary>
            public bool IsWaiting { get; set; }

            // The ends of the future that wakes this export up, or 0 if there is none.
            public int SignalReader { get; set; }
            public int SignalWriter { get; set; }

            public void DropSignal(bool isDelivered)
            {
                if (!isDelivered)
                {
                    // This takes the event, without which the end of the future can't be dropped.
                    WasiAsyncInterop.JoinWaitableSet(SignalReader, 0);
                    WasiAsyncInterop.CancelReadFuture(SignalReader);
                }

                WasiAsyncInterop.DropFutureReader(SignalReader);
                WasiAsyncInterop.DropFutureWriter(SignalWriter);
                SignalReader = 0;
                SignalWriter = 0;
            }
        }
    }
}
