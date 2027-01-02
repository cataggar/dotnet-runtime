// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WasiHttpWorld.wit.Imports.wasi.http.v0_2_8;

namespace System.Net.Http
{
    // The canonical ABI parts of the wasi:http client for WASI 0.3. The variants that are used here have the same cases as
    // those of WASI 0.2, up to the ones that WASI 0.3 adds at the end, so the generated types for 0.2 are used for the tags.
    internal static unsafe class WasiHttpClientInterop
    {
        /// <summary>The result of a stream or future operation that is still in progress.</summary>
        private const uint Blocked = uint.MaxValue;

        /// <summary>The size of a result with an error-code, the largest result of the imports. It's aligned to 8 bytes.</summary>
        internal const int ResultSize = 40;
        private const int ResultAlignment = 8;
        private const int ResultPayloadOffset = 8;

        // The writes of futures can outlive any caller, so these are never freed.
        private static readonly nint s_okResult = AllocateResult();
        private static readonly nint s_abortedResult = AllocateAbortedResult();

        /// <summary>Whether this is a WASI 0.3 component, which imports the interfaces that this class uses instead of those of WASI 0.2.</summary>
        internal static bool IsSupported { get; } = GetUsesWasiWaitables(null);

        internal static nint AllocateResult()
        {
            void* result = NativeMemory.AlignedAlloc(ResultSize, ResultAlignment);
            NativeMemory.Clear(result, ResultSize);
            return (nint)result;
        }

        internal static void FreeResult(nint result) => NativeMemory.AlignedFree((void*)result);

        private static nint AllocateAbortedResult()
        {
            nint result = AllocateResult();
            ((byte*)result)[0] = 1;
            ((byte*)result)[ResultPayloadOffset] = ITypesImports.ErrorCode.Tags.ConnectionTerminated;
            return result;
        }

        /// <summary>
        /// Waits for a stream or future operation or a subtask.
        /// </summary>
        /// <param name="waitable">The handle.</param>
        /// <param name="cancelOperation">Cancels the operation synchronously and returns its result.</param>
        /// <param name="cancellationToken">Cancels the operation. The returned task still completes with the result, not as canceled.</param>
        internal static Task<uint> WaitAsync(int waitable, Func<int, uint> cancelOperation, CancellationToken cancellationToken) =>
            RegisterWasiWaitable(null, waitable, cancelOperation, cancellationToken);

        /// <summary>Waits for the operation if <paramref name="result"/> says that it's still in progress.</summary>
        internal static ValueTask<CopyResult> WaitIfBlockedAsync(uint result, int waitable, Func<int, uint> cancelOperation, CancellationToken cancellationToken)
        {
            return result == Blocked ? new ValueTask<CopyResult>(WaitForCopyAsync()) : new ValueTask<CopyResult>(new CopyResult(result));

            async Task<CopyResult> WaitForCopyAsync() =>
                new CopyResult(await WaitAsync(waitable, cancelOperation, cancellationToken).ConfigureAwait(false));
        }

        /// <summary>Creates the request and passes the ownership of the readable ends to it.</summary>
        internal static int CreateRequest(HttpRequestMessage request, Uri requestUri, out int writableBody, out int writableTrailers)
        {
            int headers = CreateHeaders(WasiHttpInterop.GetRequestHeaders(request));

            int readableBody = 0;
            writableBody = 0;
            if (request.Content is not null)
            {
                (readableBody, writableBody) = GetEnds(WasiHttpClientImports.NewRequestBody());
            }

            (int readableTrailers, writableTrailers) = GetEnds(WasiHttpClientImports.NewRequestTrailers());

            WasiRequestAndResult result;
            WasiHttpClientImports.NewRequest(headers, request.Content is null ? 0 : 1, readableBody, readableTrailers, hasOptions: 0, options: 0, &result);

            // The response, or the failure to get one, says enough about whether the request was sent.
            WasiHttpClientImports.DropReadableRequestResult(result.Result);

            ITypesImports.Method method = WasiHttpInterop.ConvertMethod(request.Method);
            byte[] otherMethod = method.Tag == ITypesImports.Method.Tags.Other ? Encoding.UTF8.GetBytes(method.AsOther) : [];
            byte scheme = WasiHttpInterop.ConvertScheme(requestUri).Tag;
            byte[] authority = Encoding.UTF8.GetBytes(WasiHttpInterop.ConvertAuthority(requestUri));
            byte[] pathAndQuery = Encoding.UTF8.GetBytes(requestUri.PathAndQuery);

            int failed;
            fixed (byte* otherMethodPtr = otherMethod)
            fixed (byte* authorityPtr = authority)
            fixed (byte* pathAndQueryPtr = pathAndQuery)
            {
                failed =
                    WasiHttpClientImports.SetMethod(result.Request, method.Tag, otherMethodPtr, otherMethod.Length) |
                    WasiHttpClientImports.SetScheme(result.Request, hasScheme: 1, scheme, other: null, otherLength: 0) |
                    WasiHttpClientImports.SetAuthority(result.Request, hasAuthority: 1, authorityPtr, authority.Length) |
                    WasiHttpClientImports.SetPathWithQuery(result.Request, hasPathWithQuery: 1, pathAndQueryPtr, pathAndQuery.Length);
            }

            if (failed != 0)
            {
                WasiHttpClientImports.DropRequest(result.Request);
                if (request.Content is not null)
                {
                    WasiHttpClientImports.DropWritableRequestBody(writableBody);
                }

                CompleteRequestTrailers(writableTrailers, succeeded: false);
                throw new HttpRequestException(SR.net_http_client_execution_error);
            }

            return result.Request;
        }

        private static int CreateHeaders(List<(string Name, byte[] Value)> headers)
        {
            int fields = WasiHttpClientImports.NewFields();
            byte* result = stackalloc byte[5 * sizeof(nint)]; // result<_, header-error>
            foreach ((string name, byte[] value) in headers)
            {
                byte[] nameBytes = Encoding.UTF8.GetBytes(name);
                fixed (byte* namePtr = nameBytes)
                fixed (byte* valuePtr = value)
                {
                    WasiHttpClientImports.AppendField(fields, namePtr, nameBytes.Length, valuePtr, value.Length, result);
                }

                if (result[0] != 0)
                {
                    WasiHttpClientImports.DropFields(fields);
                    byte* headerError = result + sizeof(nint);
                    if (headerError[0] == HeaderErrorOther)
                    {
                        TakeOptionalString(headerError + sizeof(nint));
                    }

                    throw new HttpRequestException($"Header validation error: {WasiHttpInterop.HeaderErrorToString(headerError[0])}");
                }
            }

            return fields;
        }

        private const byte HeaderErrorOther = 4;

        /// <summary>Completes the future for the request trailers, which ends the request, or aborts it if it did not succeed.</summary>
        internal static void CompleteRequestTrailers(int writable, bool succeeded) =>
            _ = CompleteFutureAsync(
                writable,
                WasiHttpClientImports.WriteRequestTrailers(writable, (byte*)(succeeded ? s_okResult : s_abortedResult)),
                WasiHttpClientImports.DropWritableRequestTrailers);

        /// <summary>Completes the future that says whether the response was processed.</summary>
        internal static void CompleteResponseResult(int writable) =>
            _ = CompleteFutureAsync(
                writable,
                WasiHttpClientImports.WriteResponseResult(writable, (byte*)s_okResult),
                WasiHttpClientImports.DropWritableResponseResult);

        // The writable end of a future can't be dropped until its value was read or the readable end was dropped. Nothing
        // else depends on that, so nothing waits for this.
        private static async Task CompleteFutureAsync(int writable, uint writeResult, Action<int> dropWritable)
        {
            await WaitIfBlockedAsync(writeResult, writable, static _ => throw new UnreachableException(), CancellationToken.None).ConfigureAwait(false);
            dropWritable(writable);
        }

        internal static uint Send(int request, nint result) => WasiHttpClientImports.Send(request, (byte*)result);

        /// <summary>Gets the response that <see cref="Send"/> returned, or its error.</summary>
        internal static string? TakeResponse(nint result, out int wasiResponse)
        {
            byte* payload = (byte*)result + ResultPayloadOffset;
            if (((byte*)result)[0] != 0)
            {
                wasiResponse = 0;
                return TakeErrorCode(payload);
            }

            wasiResponse = *(int*)payload;
            return null;
        }

        /// <summary>Adds the headers to the response, and drops the handle.</summary>
        internal static void AddResponseHeaders(int headers, HttpResponseMessage response)
        {
            WasiListOfFields list;
            WasiHttpClientImports.CopyFields(headers, &list);
            WasiHttpClientImports.DropFields(headers);

            try
            {
                foreach (ref readonly WasiField field in new ReadOnlySpan<WasiField>(list.Fields, (int)list.Length))
                {
                    WasiHttpInterop.AddResponseHeader(
                        response,
                        Encoding.UTF8.GetString(field.Name, (int)field.NameLength),
                        Encoding.UTF8.GetString(field.Value, (int)field.ValueLength));
                }
            }
            finally
            {
                foreach (ref readonly WasiField field in new ReadOnlySpan<WasiField>(list.Fields, (int)list.Length))
                {
                    FreeList(field.Name, field.NameLength);
                    FreeList(field.Value, field.ValueLength);
                }

                FreeList(list.Fields, list.Length);
            }
        }

        /// <summary>Passes the ownership of the response to its body.</summary>
        internal static WasiBodyAndTrailers ConsumeBody(int wasiResponse, out int writableResult)
        {
            (int readableResult, writableResult) = GetEnds(WasiHttpClientImports.NewResponseResult());
            WasiBodyAndTrailers body;
            WasiHttpClientImports.ConsumeBody(wasiResponse, readableResult, &body);
            return body;
        }

        /// <summary>Gets the error from the result of the future for the response trailers, which is null if the body is complete.</summary>
        internal static string? TakeResponseTrailers(nint result)
        {
            byte* payload = (byte*)result + ResultPayloadOffset;
            if (((byte*)result)[0] != 0)
            {
                return TakeErrorCode(payload);
            }

            // WASI-TODO: Set HttpResponseMessage.TrailingHeaders.
            if (payload[0] != 0)
            {
                WasiHttpClientImports.DropFields(*(int*)(payload + sizeof(int)));
            }

            return null;
        }

        private static string TakeErrorCode(byte* errorCode)
        {
            const int PayloadOffset = 8;

            string name = WasiHttpInterop.ErrorCodeToString(errorCode[0]);
            byte* payload = errorCode + PayloadOffset;
            string? detail;
            switch (errorCode[0])
            {
                case ITypesImports.ErrorCode.Tags.DnsError:
                case ITypesImports.ErrorCode.Tags.HttpRequestTrailerSize:
                case ITypesImports.ErrorCode.Tags.HttpResponseHeaderSize:
                case ITypesImports.ErrorCode.Tags.HttpResponseTrailerSize:
                case ITypesImports.ErrorCode.Tags.HttpResponseTransferCoding:
                case ITypesImports.ErrorCode.Tags.HttpResponseContentCoding:
                case ITypesImports.ErrorCode.Tags.InternalError:
                    detail = TakeOptionalString(payload);
                    break;

                // The string follows an option<u8>.
                case ITypesImports.ErrorCode.Tags.TlsAlertReceived:
                    detail = TakeOptionalString(payload + sizeof(int));
                    break;

                // The record with the string is optional.
                case ITypesImports.ErrorCode.Tags.HttpRequestHeaderSize when payload[0] != 0:
                    detail = TakeOptionalString(payload + sizeof(int));
                    break;

                default:
                    detail = null;
                    break;
            }

            return detail is null ? name : $"{name}: {detail}";
        }

        private static string? TakeOptionalString(byte* option)
        {
            if (option[0] == 0)
            {
                return null;
            }

            byte* value = *(byte**)(option + sizeof(nint));
            nint length = *(nint*)(option + 2 * sizeof(nint));
            string result = Encoding.UTF8.GetString(value, (int)length);
            FreeList(value, length);
            return result;
        }

        // The host allocates lists with cabi_realloc, which uses malloc. Empty ones have no allocation.
        private static void FreeList(void* list, nint length)
        {
            if (length > 0)
            {
                NativeMemory.Free(list);
            }
        }

        private static (int Readable, int Writable) GetEnds(long ends) => ((int)ends, (int)(ends >> 32));

        // These are temporarily accessed via UnsafeAccessor until there is public API for them.
        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GetUsesWasiWaitables")]
        private static extern bool GetUsesWasiWaitables(Thread? thread);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "RegisterWasiWaitable")]
        private static extern Task<uint> RegisterWasiWaitable(Thread? thread, int waitable, Func<int, uint> cancelOperation, CancellationToken cancellationToken);

        /// <summary>The result of reading or writing a stream or future.</summary>
        internal readonly struct CopyResult(uint value)
        {
            /// <summary>The number of elements that were copied.</summary>
            internal int Count => (int)(value >> 4);

            /// <summary>Whether the other end was dropped, so nothing more can be copied.</summary>
            internal bool IsDropped => (value & 0xF) == 1;

            /// <summary>Whether the operation was canceled. It can still have copied something.</summary>
            internal bool IsCanceled => (value & 0xF) == 2;
        }
    }
}
