// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Pollable = WasiPollWorld.wit.Imports.wasi.io.v0_2_8.IPollImports.Pollable;

namespace System.Threading
{
    // The threads of WASI 0.3 are cooperative: only one runs at a time, and the host only switches to another one when a
    // thread blocks. Work items and timers use the portable thread pool. One thread waits for the file descriptors and
    // component model waitables of all threads, like PollThread on Unix.
    internal static partial class WasiEventLoop
    {
        private static readonly Lock s_lock = new();
        private static readonly List<WaitableHolder> s_waitables = new();
        private static readonly List<DescriptorHook> s_descriptorHooks = new();
        private static bool s_isPollThreadStarted;

        // The writable end of the future that wakes up the poll thread, or 0 if it is already awake.
        private static int s_wakeWriter;

        /// <summary>Whether the event loop waits for waitables and file descriptors, rather than for WASI 0.2 pollables.</summary>
        internal static bool UsesWaitables => true;

        internal static Task RegisterWasiPollableHandle(int handle, bool ownsPollable, CancellationToken cancellationToken) =>
            throw new PlatformNotSupportedException();

        internal static Task RegisterWasiPollable(Pollable pollable, bool ownsPollable, CancellationToken cancellationToken) =>
            throw new PlatformNotSupportedException();

        internal static void RegisterWasiPollHook(object? state, Func<object?, IList<int>> beforePollHook, Action<object?> onResolveCallback, CancellationToken cancellationToken) =>
            throw new PlatformNotSupportedException();

        internal static T PollWasiEventLoopUntilResolved<T>(Task<T> mainTask) => mainTask.GetAwaiter().GetResult();

        internal static void PollWasiEventLoopUntilResolvedVoid(Task mainTask) => mainTask.GetAwaiter().GetResult();

        /// <summary>
        /// Waits for the operation of a component model waitable, which is a subtask or an end of a stream or future.
        /// </summary>
        /// <param name="waitable">The handle of the waitable.</param>
        /// <param name="cancelOperation">Cancels the operation synchronously and returns its result. The poll thread calls it.</param>
        /// <param name="cancellationToken">Requests to call <paramref name="cancelOperation"/>, unless the operation has completed.</param>
        /// <returns>The state of the subtask, or the result of the stream or future operation. The task is never canceled.</returns>
        internal static Task<uint> RegisterWaitable(int waitable, Func<int, uint> cancelOperation, CancellationToken cancellationToken)
        {
            var holder = new WaitableHolder(waitable, cancelOperation);
            lock (s_lock)
            {
                s_waitables.Add(holder);
                WakePollThread();
            }

            holder.RegisterCancellation(cancellationToken);
            return holder.Task;
        }

        /// <summary>Registers a file descriptor to wait for with poll().</summary>
        /// <param name="state">The state that is passed to the callbacks.</param>
        /// <param name="beforePollHook">Gets the descriptor and the events to wait for. It is called before every poll and can return no events.</param>
        /// <param name="onReadyCallback">Called on the poll thread with the events that occurred.</param>
        /// <param name="cancellationToken">Unregisters the descriptor.</param>
        internal static void RegisterDescriptorHook(object? state, Func<object?, Interop.PollEvent> beforePollHook, Action<object?, Interop.PollEvents> onReadyCallback, CancellationToken cancellationToken)
        {
            var hook = new DescriptorHook(state, beforePollHook, onReadyCallback);
            lock (s_lock)
            {
                s_descriptorHooks.Add(hook);
                WakePollThread();
            }

            cancellationToken.UnsafeRegister(static state => ((DescriptorHook)state!).Unregister(), hook);
        }

        /// <summary>Makes the poll thread ask the registered descriptors again which events they wait for.</summary>
        internal static void NotifyDescriptorEventsChanged()
        {
            lock (s_lock)
            {
                WakePollThread();
            }
        }

        private static void WakePollThread()
        {
            Debug.Assert(s_lock.IsHeldByCurrentThread);

            if (!s_isPollThreadStarted)
            {
                s_isPollThreadStarted = true;
                new Thread(static () => PollLoop())
                {
                    IsBackground = true,
                    Name = ".NET WASI Poll",
                }.UnsafeStart();
            }
            else if (s_wakeWriter != 0)
            {
                int writer = s_wakeWriter;
                s_wakeWriter = 0;
                CompleteFuture(writer);
            }
        }

        private static unsafe void CompleteFuture(int writer) => WasiAsyncInterop.WriteFuture(writer, null);

        // Creates a future and starts to read it, so that completing it is an event for its readable end.
        private static unsafe (int Reader, int Writer) NewSignal()
        {
            long ends = WasiAsyncInterop.NewFuture();
            int reader = (int)ends;
            WasiAsyncInterop.ReadFuture(reader, null);
            return (reader, (int)(ends >> 32));
        }

        private static void DropSignal(int reader, int writer)
        {
            WasiAsyncInterop.DropFutureReader(reader);
            WasiAsyncInterop.DropFutureWriter(writer);
        }

        private static void PollLoop()
        {
            try
            {
                (int wakeReader, int wakeWriter) = NewSignal();
                s_wakeWriter = wakeWriter;

                while (true)
                {
                    WaitableHolder[] holders;
                    List<DescriptorHook> hooks;
                    List<Interop.PollEvent> pollEvents;
                    List<WaitableHolder>? canceled = null;
                    lock (s_lock)
                    {
                        foreach (WaitableHolder holder in s_waitables)
                        {
                            if (holder.IsCancellationRequested && !holder.IsCompleted)
                            {
                                holder.IsCompleted = true;
                                (canceled ??= new()).Add(holder);
                            }
                        }

                        s_waitables.RemoveAll(static holder => holder.IsCompleted);
                        s_descriptorHooks.RemoveAll(static hook => hook.IsUnregistered);
                        holders = s_waitables.ToArray();
                        (hooks, pollEvents) = GetPollEvents();
                    }

                    // This thread is not polling, so the waitables are not in a set and can be used synchronously.
                    if (canceled is not null)
                    {
                        foreach (WaitableHolder holder in canceled)
                        {
                            holder.Cancel();
                        }
                    }

                    var waitables = new Interop.Sys.WasiWaitable[holders.Length + 1];
                    for (int i = 0; i < holders.Length; i++)
                    {
                        waitables[i].Handle = holders[i].Waitable;
                    }
                    waitables[^1].Handle = wakeReader;

                    PollWaitables(CollectionsMarshal.AsSpan(pollEvents), waitables);

                    if (waitables[^1].Event != 0)
                    {
                        DropSignal(wakeReader, wakeWriter);
                        (wakeReader, wakeWriter) = NewSignal();
                        s_wakeWriter = wakeWriter;
                    }

                    // An event is only delivered once and ends its operation.
                    for (int i = 0; i < holders.Length; i++)
                    {
                        if (waitables[i].Event != 0)
                        {
                            holders[i].IsCompleted = true;
                            holders[i].SetResult(waitables[i].Payload);
                        }
                    }

                    for (int i = 0; i < hooks.Count; i++)
                    {
                        if (pollEvents[i].TriggeredEvents != Interop.PollEvents.POLLNONE && !hooks[i].IsUnregistered)
                        {
                            hooks[i].OnReadyCallback(hooks[i].State, pollEvents[i].TriggeredEvents);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Environment.FailFast("Exception thrown from the WASI poll thread: " + e.ToString(), e);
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

        private static unsafe void PollWaitables(Span<Interop.PollEvent> pollEvents, Span<Interop.Sys.WasiWaitable> waitables)
        {
            uint triggered;
            Interop.Error error;
            fixed (Interop.PollEvent* pollEventsPtr = pollEvents)
            fixed (Interop.Sys.WasiWaitable* waitablesPtr = waitables)
            {
                error = Interop.Sys.WasiPollWaitables(pollEventsPtr, (uint)pollEvents.Length, waitablesPtr, (uint)waitables.Length, Timeout.Infinite, &triggered);
            }

            if (error != Interop.Error.SUCCESS)
            {
                Environment.FailFast("Can't poll file descriptors and waitables: " + error);
            }
        }

        private sealed class WaitableHolder(int waitable, Func<int, uint> cancelOperation)
        {
            // The poll thread must not run continuations.
            private readonly TaskCompletionSource<uint> _taskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private CancellationTokenRegistration _cancellationTokenRegistration;

            public int Waitable { get; } = waitable;
            public bool IsCancellationRequested { get; private set; }

            /// <summary>Whether the operation has ended, or is about to be canceled. Only the poll thread sets this.</summary>
            public bool IsCompleted { get; set; }

            public Task<uint> Task => _taskCompletionSource.Task;

            public void RegisterCancellation(CancellationToken cancellationToken)
            {
                _cancellationTokenRegistration = cancellationToken.UnsafeRegister(static state =>
                {
                    lock (s_lock)
                    {
                        ((WaitableHolder)state!).IsCancellationRequested = true;
                        WakePollThread();
                    }
                }, this);
            }

            public void Cancel() => SetResult(cancelOperation(Waitable));

            public void SetResult(uint result)
            {
                // The callback can be waiting for s_lock in another thread, so don't wait for it.
                _cancellationTokenRegistration.Unregister();
                _taskCompletionSource.TrySetResult(result);
            }
        }

        private sealed class DescriptorHook(object? state, Func<object?, Interop.PollEvent> beforePollHook, Action<object?, Interop.PollEvents> onReadyCallback)
        {
            public object? State { get; } = state;
            public Func<object?, Interop.PollEvent> BeforePollHook { get; } = beforePollHook;
            public Action<object?, Interop.PollEvents> OnReadyCallback { get; } = onReadyCallback;
            public bool IsUnregistered { get; private set; }

            public void Unregister()
            {
                lock (s_lock)
                {
                    IsUnregistered = true;
                    WakePollThread();
                }
            }
        }

        // An export of a component runs on a thread of the host, which needs its own stack and thread-local storage before it
        // can run any code. The C library doesn't provide them yet, so Main keeps its thread while it waits, and a component
        // can't have other asynchronous exports.
        internal static bool TryContinueMainFromHost(Task task) => false;

        internal static int StartExport(Task resultTask, Action? returnResult, Task completionTask) => throw new PlatformNotSupportedException();

        internal static int ContinueExport(int eventCode, int waitable, uint payload) => throw new PlatformNotSupportedException();
    }
}
