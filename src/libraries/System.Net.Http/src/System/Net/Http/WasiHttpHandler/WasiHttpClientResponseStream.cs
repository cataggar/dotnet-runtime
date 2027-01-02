// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace System.Net.Http
{
    /// <summary>Reads the body of a response from wasi:http of WASI 0.3.</summary>
    internal sealed class WasiHttpClientResponseStream : HttpBaseStream
    {
        private readonly WasiHttpClientRequest _request; // owned by this instance
        private readonly WasiBodyAndTrailers _response;
        private readonly int _writableResult;

        // Canceled before the stream is dropped, because that isn't allowed while a read is in progress.
        private readonly CancellationTokenSource _closeCts = new CancellationTokenSource();
        private bool _isClosed;

        private bool _isBodyEnded;
        private bool _areTrailersRead;
        private string? _error;

        public override bool CanRead => !_isClosed;
        public override bool CanWrite => false;

        /// <summary>Takes the ownership of the request and of the handle of the response.</summary>
        public WasiHttpClientResponseStream(WasiHttpClientRequest request, int wasiResponse)
        {
            _request = request;
            _response = WasiHttpClientInterop.ConsumeBody(wasiResponse, out _writableResult);
        }

        ~WasiHttpClientResponseStream() => Dispose(false);

        protected override void Dispose(bool disposing)
        {
            if (!_isClosed)
            {
                _isClosed = true;
                _closeCts.Cancel();
                WasiHttpClientImports.DropReadableResponseBody(_response.Body);
                WasiHttpClientImports.DropReadableResponseTrailers(_response.Trailers);
                WasiHttpClientInterop.CompleteResponseResult(_writableResult);
            }

            if (disposing)
            {
                // This stops sending the request body, if that isn't finished.
                _request.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_isClosed, this);
            CancellationHelper.ThrowIfCancellationRequested(cancellationToken);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closeCts.Token);
            if (!_isBodyEnded)
            {
                using MemoryHandle handle = buffer.Pin();
                uint result;
                unsafe
                {
                    result = WasiHttpClientImports.ReadResponseBody(_response.Body, (byte*)handle.Pointer, buffer.Length);
                }

                WasiHttpClientInterop.CopyResult copyResult = await WasiHttpClientInterop.WaitIfBlockedAsync(
                    result, _response.Body, WasiHttpClientImports.CancelReadResponseBody, cts.Token).ConfigureAwait(false);
                _isBodyEnded = copyResult.IsDropped;
                if (copyResult.Count > 0)
                {
                    return copyResult.Count;
                }

                ThrowIfCanceled(copyResult, cancellationToken);
                if (!_isBodyEnded)
                {
                    return 0; // The buffer is empty.
                }
            }

            // This tells whether the response is complete.
            if (!_areTrailersRead)
            {
                await ReadTrailersAsync(cancellationToken, cts.Token).ConfigureAwait(false);
            }

            if (_error is not null)
            {
                throw new HttpIOException(HttpRequestError.ResponseEnded, SR.net_http_invalid_response_premature_eof, new IOException(_error));
            }

            return 0;
        }

        private async Task ReadTrailersAsync(CancellationToken cancellationToken, CancellationToken linkedToken)
        {
            nint trailers = WasiHttpClientInterop.AllocateResult();
            try
            {
                uint result;
                unsafe
                {
                    result = WasiHttpClientImports.ReadResponseTrailers(_response.Trailers, (byte*)trailers);
                }

                WasiHttpClientInterop.CopyResult copyResult = await WasiHttpClientInterop.WaitIfBlockedAsync(
                    result, _response.Trailers, WasiHttpClientImports.CancelReadResponseTrailers, linkedToken).ConfigureAwait(false);
                ThrowIfCanceled(copyResult, cancellationToken);
                _error = WasiHttpClientInterop.TakeResponseTrailers(trailers);
                _areTrailersRead = true;
            }
            finally
            {
                WasiHttpClientInterop.FreeResult(trailers);
            }
        }

        private void ThrowIfCanceled(WasiHttpClientInterop.CopyResult copyResult, CancellationToken cancellationToken)
        {
            if (copyResult.IsCanceled)
            {
                CancellationHelper.ThrowIfCancellationRequested(cancellationToken);
                ObjectDisposedException.ThrowIf(_isClosed, this);
            }
        }

        // WASI HTTP streams currently support only non-blocking (asynchronous) I/O. TODO https://github.com/dotnet/runtime/issues/137564
        public override int Read(Span<byte> buffer) => throw new PlatformNotSupportedException();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken) =>
            ValueTask.FromException(new NotSupportedException());
    }
}
