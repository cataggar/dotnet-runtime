// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace System.Net.Http
{
    /// <summary>Writes the body of a request to wasi:http of WASI 0.3. Disposing it without finishing it aborts the request.</summary>
    internal sealed class WasiHttpClientRequestStream(int body, int trailers) : HttpBaseStream
    {
        // Canceled before the stream is dropped, because that isn't allowed while a write is in progress.
        private readonly CancellationTokenSource _closeCts = new CancellationTokenSource();
        private bool _isClosed;

        /// <summary>Whether the host stopped accepting the body.</summary>
        internal bool IsReaderDropped { get; private set; }

        public override bool CanRead => false;
        public override bool CanWrite => !_isClosed;

        ~WasiHttpClientRequestStream() => Dispose(false);

        public void Finish()
        {
            ObjectDisposedException.ThrowIf(_isClosed, this);
            Close(succeeded: true);
            GC.SuppressFinalize(this);
        }

        protected override void Dispose(bool disposing)
        {
            Close(succeeded: false);
            base.Dispose(disposing);
        }

        private void Close(bool succeeded)
        {
            if (!_isClosed)
            {
                _isClosed = true;
                _closeCts.Cancel();
                WasiHttpClientImports.DropWritableRequestBody(body);
                WasiHttpClientInterop.CompleteRequestTrailers(trailers, succeeded);
            }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_isClosed, this);
            CancellationHelper.ThrowIfCancellationRequested(cancellationToken);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closeCts.Token);
            using MemoryHandle handle = buffer.Pin();
            int written = 0;
            while (written < buffer.Length)
            {
                if (IsReaderDropped)
                {
                    throw new IOException(SR.net_http_request_aborted);
                }

                uint result;
                unsafe
                {
                    result = WasiHttpClientImports.WriteRequestBody(body, (byte*)handle.Pointer + written, buffer.Length - written);
                }

                WasiHttpClientInterop.CopyResult copyResult = await WasiHttpClientInterop.WaitIfBlockedAsync(
                    result, body, WasiHttpClientImports.CancelWriteRequestBody, cts.Token).ConfigureAwait(false);
                written += copyResult.Count;
                IsReaderDropped = copyResult.IsDropped;

                if (copyResult.IsCanceled && written < buffer.Length)
                {
                    CancellationHelper.ThrowIfCancellationRequested(cancellationToken);
                    ObjectDisposedException.ThrowIf(_isClosed, this);
                }
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);

            // WASI HTTP streams currently support only non-blocking (asynchronous) I/O. TODO https://github.com/dotnet/runtime/issues/137564
            throw new PlatformNotSupportedException();
        }

        public override int Read(Span<byte> buffer) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
            ValueTask.FromException<int>(new NotSupportedException());
    }
}
