// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace System.Threading
{
    // This loop is for C libraries that can wait for file descriptors and component model waitables in one call, which is
    // how WASI 0.3 reports asynchronous I/O. The next timer is the timeout of that call.
    internal static partial class WasiEventLoop
    {
        private static readonly List<WaitableHolder> s_waitables = new();
        private static readonly List<DescriptorHook> s_descriptorHooks = new();
        private static bool s_waitablesCheckScheduled;

        /// <summary>Whether the event loop waits for waitables and file descriptors, rather than for WASI 0.2 pollables.</summary>
        internal static bool UsesWaitables { get; } = GetUsesWaitables();

        private static unsafe bool GetUsesWaitables()
        {
            uint triggered;
            return Interop.Sys.WasiPollWaitables(null, 0, null, 0, timeout: 0, &triggered) != Interop.Error.ENOTSUP;
        }

        private static void ThrowIfUsesWaitables()
        {
            if (UsesWaitables)
            {
                throw new PlatformNotSupportedException();
            }
        }

        /// <summary>
        /// Waits for the operation of a component model waitable, which is a subtask or an end of a stream or future.
        /// </summary>
        /// <param name="waitable">The handle of the waitable.</param>
        /// <param name="cancelOperation">Cancels the operation synchronously and returns its result.</param>
        /// <param name="cancellationToken">Calls <paramref name="cancelOperation"/>, unless the operation has completed.</param>
        /// <returns>The state of the subtask, or the result of the stream or future operation. The task is never canceled.</returns>
        internal static Task<uint> RegisterWaitable(int waitable, Func<int, uint> cancelOperation, CancellationToken cancellationToken)
        {
            if (!UsesWaitables)
            {
                throw new PlatformNotSupportedException();
            }

            var holder = new WaitableHolder(waitable, cancelOperation);
            s_waitables.Add(holder);
            ScheduleWaitablesCheck();

            // This can cancel the operation right away.
            holder.RegisterCancellation(cancellationToken);
            return holder.Task;
        }

        /// <summary>Registers a file descriptor to wait for with poll().</summary>
        /// <param name="state">The state that is passed to the callbacks.</param>
        /// <param name="beforePollHook">Gets the descriptor and the events to wait for. It is called before every poll and can return no events.</param>
        /// <param name="onReadyCallback">Called with the events that occurred.</param>
        /// <param name="cancellationToken">Unregisters the descriptor.</param>
        internal static void RegisterDescriptorHook(object? state, Func<object?, Interop.PollEvent> beforePollHook, Action<object?, Interop.PollEvents> onReadyCallback, CancellationToken cancellationToken)
        {
            if (!UsesWaitables)
            {
                throw new PlatformNotSupportedException();
            }

            s_descriptorHooks.Add(new DescriptorHook(state, beforePollHook, onReadyCallback, cancellationToken));
            ScheduleWaitablesCheck();
        }

        internal static void ScheduleWaitablesCheck()
        {
            if (!s_waitablesCheckScheduled)
            {
                s_waitablesCheckScheduled = true;
                ThreadPool.UnsafeQueueUserWorkItem(CheckWaitables, null);
            }
        }

        private static void CheckWaitables(object? _)
        {
            s_waitablesCheckScheduled = false;

            s_waitables.RemoveAll(static holder => holder.IsCompleted);
            s_descriptorHooks.RemoveAll(static hook => hook.IsDisposed);

            WaitableHolder[] holders = s_waitables.ToArray();
            var waitables = new Interop.Sys.WasiWaitable[holders.Length];
            for (int i = 0; i < holders.Length; i++)
            {
                waitables[i].Handle = holders[i].Waitable;
            }

            (List<DescriptorHook> hooks, List<Interop.PollEvent> pollEvents) = GetPollEvents();

            long nextTimerMs = TimerQueue.NextDueTimeMs;
            if (holders.Length > 0 || hooks.Count > 0 || nextTimerMs != long.MaxValue)
            {
                // if there is CPU-bound work to do, we should not block
                int timeout =
                    ThreadPool.PendingWorkItemCount > 0 || (s_mainTask != null && s_mainTask.IsCompleted) ? 0 :
                    nextTimerMs == long.MaxValue ? Timeout.Infinite :
                    (int)Math.Clamp(nextTimerMs - Environment.TickCount64, 0, int.MaxValue);

#if !NATIVEAOT
                if (s_runningExport is not null && timeout != 0)
                {
                    // RunExport then lets the host wait.
                    return;
                }

                LeaveWaitableSet();
#endif

                PollWaitables(CollectionsMarshal.AsSpan(pollEvents), waitables, timeout);

                // An event is only delivered once and ends its operation, so rule out cancellation
                // for all of them before a continuation or callback can request it.
                for (int i = 0; i < holders.Length; i++)
                {
                    if (waitables[i].Event != 0)
                    {
                        holders[i].IsCompleted = true;
                    }
                }

                TimerQueue.QueueDueTimers();

                for (int i = 0; i < holders.Length; i++)
                {
                    if (waitables[i].Event != 0)
                    {
                        holders[i].SetResult(waitables[i].Payload);
                    }
                }

                InvokeReadyCallbacks(hooks, pollEvents);
            }

            // The hooks are checked for new operations before every poll.
            if (s_waitables.Count > 0 || s_descriptorHooks.Count > 0 || TimerQueue.NextDueTimeMs != long.MaxValue)
            {
                ScheduleWaitablesCheck();
            }
        }

        // The descriptors that have something to wait for, and their events.
        private static (List<DescriptorHook> Hooks, List<Interop.PollEvent> PollEvents) GetPollEvents()
        {
            var hooks = new List<DescriptorHook>(s_descriptorHooks.Count);
            var pollEvents = new List<Interop.PollEvent>(s_descriptorHooks.Count);
            foreach (DescriptorHook hook in s_descriptorHooks)
            {
                Interop.PollEvent pollEvent = hook.BeforePollHook(hook.State);
                if (pollEvent.Events != Interop.PollEvents.POLLNONE)
                {
                    hooks.Add(hook);
                    pollEvents.Add(pollEvent);
                }
            }

            return (hooks, pollEvents);
        }

        private static void InvokeReadyCallbacks(List<DescriptorHook> hooks, List<Interop.PollEvent> pollEvents)
        {
            for (int i = 0; i < hooks.Count; i++)
            {
                if (pollEvents[i].TriggeredEvents != Interop.PollEvents.POLLNONE && !hooks[i].IsDisposed)
                {
                    hooks[i].OnReadyCallback(hooks[i].State, pollEvents[i].TriggeredEvents);
                }
            }
        }

        private static unsafe void PollWaitables(Span<Interop.PollEvent> pollEvents, Span<Interop.Sys.WasiWaitable> waitables, int timeout)
        {
            uint triggered;
            Interop.Error error;
            fixed (Interop.PollEvent* pollEventsPtr = pollEvents)
            fixed (Interop.Sys.WasiWaitable* waitablesPtr = waitables)
            {
                error = Interop.Sys.WasiPollWaitables(pollEventsPtr, (uint)pollEvents.Length, waitablesPtr, (uint)waitables.Length, timeout, &triggered);
            }

            if (error != Interop.Error.SUCCESS)
            {
                Environment.FailFast("Can't poll file descriptors and waitables: " + error);
            }
        }

        private sealed class WaitableHolder(int waitable, Func<int, uint> cancelOperation)
        {
            private readonly TaskCompletionSource<uint> _taskCompletionSource = new();
            private CancellationTokenRegistration _cancellationTokenRegistration;

            public int Waitable { get; } = waitable;

            /// <summary>Whether the operation has ended. The next check then removes this holder.</summary>
            public bool IsCompleted { get; set; }

            public Task<uint> Task => _taskCompletionSource.Task;

            public void RegisterCancellation(CancellationToken cancellationToken)
            {
                _cancellationTokenRegistration = cancellationToken.Register(static state => ((WaitableHolder)state!).Cancel(), this);
            }

            public void SetResult(uint result)
            {
                _cancellationTokenRegistration.Dispose();
                _taskCompletionSource.TrySetResult(result);
            }

            private void Cancel()
            {
                if (!IsCompleted)
                {
                    IsCompleted = true;

#if !NATIVEAOT
                    // A waitable in a set can't be used synchronously.
                    WasiAsyncInterop.JoinWaitableSet(Waitable, 0);
#endif
                    SetResult(cancelOperation(Waitable));
                }
            }
        }

        private sealed class DescriptorHook
        {
            private readonly CancellationTokenRegistration _cancellationTokenRegistration;

            public object? State { get; }
            public Func<object?, Interop.PollEvent> BeforePollHook { get; }
            public Action<object?, Interop.PollEvents> OnReadyCallback { get; }

            /// <summary>Whether the descriptor was unregistered. The next check then removes this hook.</summary>
            public bool IsDisposed { get; private set; }

            public DescriptorHook(object? state, Func<object?, Interop.PollEvent> beforePollHook, Action<object?, Interop.PollEvents> onReadyCallback, CancellationToken cancellationToken)
            {
                State = state;
                BeforePollHook = beforePollHook;
                OnReadyCallback = onReadyCallback;

                // static method is used to avoid allocating a delegate
                _cancellationTokenRegistration = cancellationToken.Register(Dispose, this);
            }

            private static void Dispose(object? state)
            {
                var self = (DescriptorHook)state!;
                self.IsDisposed = true;
                self._cancellationTokenRegistration.Dispose();
            }
        }
    }
}
