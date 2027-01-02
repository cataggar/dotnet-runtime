// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.InteropServices;

namespace System.Net.Http
{
    // The imports of wasi:http for WASI 0.3, with the canonical ABI for wasm32. WasiHttpClientWorld_component_type.wit
    // declares them to the linker.
    //
    // The number in the names of the stream and future intrinsics is the index of that stream or future in the signature of
    // the function. A new stream or future returns its readable end in the low half and its writable end in the high half.
    internal static unsafe class WasiHttpClientImports
    {
        private const string Client = "wasi:http/client@0.3.0";
        private const string Types = "wasi:http/types@0.3.0";
        private const string Root = "$root";

        [DllImport(Client, EntryPoint = "[async-lower]send"), WasmImportLinkage]
        internal static extern uint Send(int request, byte* result);

        [DllImport(Root, EntryPoint = "[subtask-cancel]"), WasmImportLinkage]
        internal static extern uint CancelSubtask(int subtask);

        [DllImport(Root, EntryPoint = "[subtask-drop]"), WasmImportLinkage]
        internal static extern void DropSubtask(int subtask);

        [DllImport(Types, EntryPoint = "[constructor]fields"), WasmImportLinkage]
        internal static extern int NewFields();

        [DllImport(Types, EntryPoint = "[method]fields.append"), WasmImportLinkage]
        internal static extern void AppendField(int fields, byte* name, nint nameLength, byte* value, nint valueLength, byte* result);

        [DllImport(Types, EntryPoint = "[method]fields.copy-all"), WasmImportLinkage]
        internal static extern void CopyFields(int fields, WasiListOfFields* result);

        [DllImport(Types, EntryPoint = "[resource-drop]fields"), WasmImportLinkage]
        internal static extern void DropFields(int fields);

        [DllImport(Types, EntryPoint = "[static]request.new"), WasmImportLinkage]
        internal static extern void NewRequest(int headers, int hasContents, int contents, int trailers, int hasOptions, int options, WasiRequestAndResult* result);

        [DllImport(Types, EntryPoint = "[method]request.set-method"), WasmImportLinkage]
        internal static extern int SetMethod(int request, int method, byte* other, nint otherLength);

        [DllImport(Types, EntryPoint = "[method]request.set-scheme"), WasmImportLinkage]
        internal static extern int SetScheme(int request, int hasScheme, int scheme, byte* other, nint otherLength);

        [DllImport(Types, EntryPoint = "[method]request.set-authority"), WasmImportLinkage]
        internal static extern int SetAuthority(int request, int hasAuthority, byte* authority, nint authorityLength);

        [DllImport(Types, EntryPoint = "[method]request.set-path-with-query"), WasmImportLinkage]
        internal static extern int SetPathWithQuery(int request, int hasPathWithQuery, byte* pathWithQuery, nint pathWithQueryLength);

        [DllImport(Types, EntryPoint = "[resource-drop]request"), WasmImportLinkage]
        internal static extern void DropRequest(int request);

        [DllImport(Types, EntryPoint = "[method]response.get-status-code"), WasmImportLinkage]
        internal static extern int GetStatusCode(int response);

        [DllImport(Types, EntryPoint = "[method]response.get-headers"), WasmImportLinkage]
        internal static extern int GetHeaders(int response);

        [DllImport(Types, EntryPoint = "[static]response.consume-body"), WasmImportLinkage]
        internal static extern void ConsumeBody(int response, int result, WasiBodyAndTrailers* body);

        [DllImport(Types, EntryPoint = "[resource-drop]response"), WasmImportLinkage]
        internal static extern void DropResponse(int response);

        // The body of a request: a stream<u8>.
        [DllImport(Types, EntryPoint = "[stream-new-0][static]request.new"), WasmImportLinkage]
        internal static extern long NewRequestBody();

        [DllImport(Types, EntryPoint = "[async-lower][stream-write-0][static]request.new"), WasmImportLinkage]
        internal static extern uint WriteRequestBody(int writable, byte* buffer, nint length);

        [DllImport(Types, EntryPoint = "[stream-cancel-write-0][static]request.new"), WasmImportLinkage]
        internal static extern uint CancelWriteRequestBody(int writable);

        [DllImport(Types, EntryPoint = "[stream-drop-writable-0][static]request.new"), WasmImportLinkage]
        internal static extern void DropWritableRequestBody(int writable);

        // The trailers of a request: a future<result<option<trailers>, error-code>>.
        [DllImport(Types, EntryPoint = "[future-new-1][static]request.new"), WasmImportLinkage]
        internal static extern long NewRequestTrailers();

        [DllImport(Types, EntryPoint = "[async-lower][future-write-1][static]request.new"), WasmImportLinkage]
        internal static extern uint WriteRequestTrailers(int writable, byte* trailers);

        [DllImport(Types, EntryPoint = "[future-drop-writable-1][static]request.new"), WasmImportLinkage]
        internal static extern void DropWritableRequestTrailers(int writable);

        // Whether a request was sent: a future<result<_, error-code>>.
        [DllImport(Types, EntryPoint = "[future-drop-readable-2][static]request.new"), WasmImportLinkage]
        internal static extern void DropReadableRequestResult(int readable);

        // Whether this component processed the body of a response: a future<result<_, error-code>>.
        [DllImport(Types, EntryPoint = "[future-new-0][static]response.consume-body"), WasmImportLinkage]
        internal static extern long NewResponseResult();

        [DllImport(Types, EntryPoint = "[async-lower][future-write-0][static]response.consume-body"), WasmImportLinkage]
        internal static extern uint WriteResponseResult(int writable, byte* result);

        [DllImport(Types, EntryPoint = "[future-drop-writable-0][static]response.consume-body"), WasmImportLinkage]
        internal static extern void DropWritableResponseResult(int writable);

        // The body of a response: a stream<u8>.
        [DllImport(Types, EntryPoint = "[async-lower][stream-read-1][static]response.consume-body"), WasmImportLinkage]
        internal static extern uint ReadResponseBody(int readable, byte* buffer, nint length);

        [DllImport(Types, EntryPoint = "[stream-cancel-read-1][static]response.consume-body"), WasmImportLinkage]
        internal static extern uint CancelReadResponseBody(int readable);

        [DllImport(Types, EntryPoint = "[stream-drop-readable-1][static]response.consume-body"), WasmImportLinkage]
        internal static extern void DropReadableResponseBody(int readable);

        // The trailers of a response: a future<result<option<trailers>, error-code>>.
        [DllImport(Types, EntryPoint = "[async-lower][future-read-2][static]response.consume-body"), WasmImportLinkage]
        internal static extern uint ReadResponseTrailers(int readable, byte* trailers);

        [DllImport(Types, EntryPoint = "[future-cancel-read-2][static]response.consume-body"), WasmImportLinkage]
        internal static extern uint CancelReadResponseTrailers(int readable);

        [DllImport(Types, EntryPoint = "[future-drop-readable-2][static]response.consume-body"), WasmImportLinkage]
        internal static extern void DropReadableResponseTrailers(int readable);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WasiRequestAndResult
    {
        internal int Request;
        internal int Result; // future<result<_, error-code>>
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WasiBodyAndTrailers
    {
        internal int Body; // stream<u8>
        internal int Trailers; // future<result<option<trailers>, error-code>>
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct WasiListOfFields
    {
        internal WasiField* Fields;
        internal nint Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct WasiField
    {
        internal byte* Name;
        internal nint NameLength;
        internal byte* Value;
        internal nint ValueLength;
    }
}
