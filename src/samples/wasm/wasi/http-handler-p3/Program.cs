// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// An HTTP server that exports wasi:http/handler@0.3.0. All requests run in one instance of the runtime, and while one of
// them waits, others continue. Publish it, and then run it in AppBundle/managed:
//
//     wasmtime serve -W exceptions=y -S p3,cli,http --dir . corerun
//
// With ReadyToRun, it also needs -O pooling-allocator=n.
// Try /delay/1000, /stream and /fetch/http://example.com.
public static class Program
{
    private static readonly HttpClient s_client = new();
    private static int s_active;
    private static int s_maxActive;

    public static void Main() => Console.WriteLine("This component is an HTTP handler. Run it with 'wasmtime serve'.");

    internal static async Task HandleAsync(string path, Func<Task<ResponseBody>> respondAsync)
    {
        s_maxActive = Math.Max(s_maxActive, ++s_active);
        try
        {
            if (path.StartsWith("/delay/", StringComparison.Ordinal))
            {
                await Task.Delay(int.Parse(path.AsSpan("/delay/".Length)));
                await WriteAndDisposeAsync($"up to {s_maxActive} requests at once\n");
            }
            else if (path == "/stream")
            {
                // The response has been returned before its body is complete.
                await using ResponseBody body = await respondAsync();
                for (int i = 1; i <= 5; i++)
                {
                    await body.WriteAsync($"part {i}\n");
                    await Task.Delay(200);
                }
            }
            else if (path.StartsWith("/fetch/", StringComparison.Ordinal))
            {
                string content = await s_client.GetStringAsync(path["/fetch/".Length..]);
                await WriteAndDisposeAsync(content);
            }
            else
            {
                await WriteAndDisposeAsync($"You asked for {path}\n");
            }
        }
        finally
        {
            s_active--;
        }

        async Task WriteAndDisposeAsync(string text)
        {
            await using ResponseBody body = await respondAsync();
            await body.WriteAsync(text);
        }
    }
}

internal sealed class ResponseBody(int stream, int trailers) : IAsyncDisposable
{
    public async Task WriteAsync(string text)
    {
        ReadOnlyMemory<byte> data = Encoding.UTF8.GetBytes(text);
        while (data.Length > 0)
        {
            using System.Buffers.MemoryHandle pinned = data.Pin();
            uint result = await HttpHandler.WaitIfBlockedAsync(HttpHandler.WriteBody(stream, pinned, data.Length), stream);
            data = data.Slice((int)(result >> 4));
            if ((result & 0xF) != 0)
            {
                throw new OperationCanceledException("The client has stopped reading.");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        HttpHandler.DropWritableBody(stream);
        await HttpHandler.WaitIfBlockedAsync(HttpHandler.WriteNoTrailers(trailers), trailers);
        HttpHandler.DropWritableTrailers(trailers);
    }
}

// What bindings that are generated from the WIT of wasi:http would contain.
internal static unsafe class HttpHandler
{
    private const string Types = "wasi:http/types@0.3.0";
    private const uint Blocked = uint.MaxValue;

    // ok(none) as result<option<trailers>, error-code>
    private static readonly nint s_noTrailers = (nint)NativeMemory.AlignedAlloc(64, 8);

    static HttpHandler() => NativeMemory.Clear((void*)s_noTrailers, 64);

    [UnmanagedCallersOnly(EntryPoint = "[async-lift]wasi:http/handler@0.3.0#handle")]
    private static int Handle(int request)
    {
        string path = TakePath(request);
        var response = new TaskCompletionSource<int>();
        Task completion = HandleAsync(path, response);

        // The result has to be returned by this export, not by whatever runs when the response is available.
        return StartWasiExport(null, response.Task, () => ReturnResponse(response.Task.Result), completion);
    }

    [UnmanagedCallersOnly(EntryPoint = "[callback][async-lift]wasi:http/handler@0.3.0#handle")]
    private static int Continue(int eventCode, int waitable, uint payload) =>
        ContinueWasiExport(null, eventCode, waitable, payload);

    private static async Task HandleAsync(string path, TaskCompletionSource<int> response)
    {
        try
        {
            await Program.HandleAsync(path, () => Task.FromResult(Respond(200, response)));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.ToString());
            if (!response.Task.IsCompleted)
            {
                await using ResponseBody body = Respond(500, response);
            }
        }
    }

    private static ResponseBody Respond(ushort status, TaskCompletionSource<int> response)
    {
        long body = NewBody();
        long trailers = NewTrailers();
        int* result = stackalloc int[2]; // the response, and a future for whether it was sent
        NewResponse(NewFields(), hasBody: 1, (int)body, (int)trailers, result);
        DropReadableResult(result[1]);
        SetStatusCode(result[0], status);
        response.SetResult(result[0]);
        return new ResponseBody((int)(body >> 32), (int)(trailers >> 32));
    }

    private static string TakePath(int request)
    {
        nint* option = stackalloc nint[3]; // option<string>
        GetPathWithQuery(request, option);
        DropRequest(request);
        if ((byte)option[0] == 0)
        {
            return "/";
        }

        string path = Encoding.UTF8.GetString((byte*)option[1], (int)option[2]);
        NativeMemory.Free((void*)option[1]);
        return path;
    }

    internal static uint WriteBody(int stream, System.Buffers.MemoryHandle data, int length) => WriteBody(stream, data.Pointer, length);

    internal static uint WriteNoTrailers(int future) => WriteTrailers(future, (void*)s_noTrailers);

    internal static ValueTask<uint> WaitIfBlockedAsync(uint result, int waitable) =>
        result == Blocked
            ? new(RegisterWasiWaitable(null, waitable, static _ => throw new NotSupportedException(), CancellationToken.None))
            : new(result);

    private static void ReturnResponse(int response) => ReturnResult(isError: 0, response, 0, 0, 0, 0, 0, 0);

    [DllImport("[export]wasi:http/handler@0.3.0", EntryPoint = "[task-return]handle"), WasmImportLinkage]
    private static extern void ReturnResult(int isError, int responseOrErrorCode, int e1, long e2, int e3, int e4, int e5, int e6);

    [DllImport(Types, EntryPoint = "[method]request.get-path-with-query"), WasmImportLinkage]
    private static extern void GetPathWithQuery(int request, void* result);

    [DllImport(Types, EntryPoint = "[resource-drop]request"), WasmImportLinkage]
    private static extern void DropRequest(int request);

    [DllImport(Types, EntryPoint = "[constructor]fields"), WasmImportLinkage]
    private static extern int NewFields();

    [DllImport(Types, EntryPoint = "[static]response.new"), WasmImportLinkage]
    private static extern void NewResponse(int headers, int hasBody, int body, int trailers, void* result);

    [DllImport(Types, EntryPoint = "[method]response.set-status-code"), WasmImportLinkage]
    private static extern int SetStatusCode(int response, int statusCode);

    // stream<u8>, parameter 0 of response.new. The upper half of the result is the writable end.
    [DllImport(Types, EntryPoint = "[stream-new-0][static]response.new"), WasmImportLinkage]
    private static extern long NewBody();

    [DllImport(Types, EntryPoint = "[async-lower][stream-write-0][static]response.new"), WasmImportLinkage]
    private static extern uint WriteBody(int stream, void* data, int length);

    [DllImport(Types, EntryPoint = "[stream-drop-writable-0][static]response.new"), WasmImportLinkage]
    internal static extern void DropWritableBody(int stream);

    // future<result<option<trailers>, error-code>>
    [DllImport(Types, EntryPoint = "[future-new-1][static]response.new"), WasmImportLinkage]
    private static extern long NewTrailers();

    [DllImport(Types, EntryPoint = "[async-lower][future-write-1][static]response.new"), WasmImportLinkage]
    private static extern uint WriteTrailers(int future, void* value);

    [DllImport(Types, EntryPoint = "[future-drop-writable-1][static]response.new"), WasmImportLinkage]
    internal static extern void DropWritableTrailers(int future);

    // future<result<_, error-code>>, in the result of response.new
    [DllImport(Types, EntryPoint = "[future-drop-readable-2][static]response.new"), WasmImportLinkage]
    private static extern void DropReadableResult(int future);

    // These are temporarily accessed via UnsafeAccessor until there is public API for them.
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "StartWasiExport")]
    private static extern int StartWasiExport(Thread? thread, Task resultTask, Action? returnResult, Task completionTask);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ContinueWasiExport")]
    private static extern int ContinueWasiExport(Thread? thread, int eventCode, int waitable, uint payload);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "RegisterWasiWaitable")]
    private static extern Task<uint> RegisterWasiWaitable(Thread? thread, int waitable, Func<int, uint> cancelOperation, CancellationToken cancellationToken);
}
