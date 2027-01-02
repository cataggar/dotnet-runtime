// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace System.Threading
{
    // wasi:cli/run with the callback ABI of WASI 0.3: the host of the runtime can return while an asynchronous Main waits.
    internal static partial class WasiEventLoop
    {
        // What an export returns to the host. Wait is combined with the waitable set.
        private const int CallbackCodeExit = 0;
        private const int CallbackCodeYield = 1;
        private const int CallbackCodeWait = 2;
        private const int CallbackCodeShift = 4;

        private static bool s_mainCanReturnToHost;
        private static Task? s_asyncMain;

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
    }
}
