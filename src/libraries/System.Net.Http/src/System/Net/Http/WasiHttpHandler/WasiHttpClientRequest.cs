// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Threading;
using System.Threading.Tasks;

namespace System.Net.Http
{
    /// <summary>
    /// A request to wasi:http/client of WASI 0.3. The request body can still be streaming while the response is read, so the
    /// response stream owns this.
    /// </summary>
    internal sealed class WasiHttpClientRequest : IDisposable
    {
        // States of a subtask.
        private const uint SubtaskStateMask = 0xF;
        private const int SubtaskHandleShift = 4;
        private const uint SubtaskReturned = 2;

        private WasiHttpClientRequestStream? _requestStream;

        internal static async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri requestUri = WasiHttpInterop.GetRequestUri(request);
            CancellationHelper.ThrowIfCancellationRequested(cancellationToken);

            var wasiRequest = new WasiHttpClientRequest();
            try
            {
                return await wasiRequest.SendAsync(request, requestUri, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Otherwise the response stream disposes it.
                wasiRequest.Dispose();
                throw;
            }
        }

        private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, Uri requestUri, CancellationToken cancellationToken)
        {
            int handle = WasiHttpClientInterop.CreateRequest(request, requestUri, out int writableBody, out int writableTrailers);
            nint result = WasiHttpClientInterop.AllocateResult();
            int wasiResponse = 0;
            try
            {
                uint state = WasiHttpClientInterop.Send(handle, result); // passes the ownership of the request

                // The request body is streamed concurrently with waiting for the response, which can arrive before the
                // body has been fully sent.
                Task sendContentTask;
                if (request.Content is null)
                {
                    WasiHttpClientInterop.CompleteRequestTrailers(writableTrailers, succeeded: true);
                    sendContentTask = Task.CompletedTask;
                }
                else
                {
                    _requestStream = new WasiHttpClientRequestStream(writableBody, writableTrailers);
                    sendContentTask = SendContentAsync(request.Content, _requestStream, cancellationToken);

                    // Observe failures that nothing waits for, such as those after the response has started arriving.
                    _ = sendContentTask.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }

                if ((state & SubtaskStateMask) != SubtaskReturned)
                {
                    int subtask = (int)(state >> SubtaskHandleShift);
                    state = await WaitForResponseAsync(subtask, sendContentTask, cancellationToken).ConfigureAwait(false);
                    WasiHttpClientImports.DropSubtask(subtask);
                }

                string? error = (state & SubtaskStateMask) == SubtaskReturned
                    ? WasiHttpClientInterop.TakeResponse(result, out wasiResponse)
                    : SR.net_http_request_aborted;
                if (error is not null)
                {
                    // Canceling the request or failing to send its content aborts it, so those come before the host's error.
                    CancellationHelper.ThrowIfCancellationRequested(cancellationToken);
                    if (sendContentTask.IsCompleted)
                    {
                        await sendContentTask.ConfigureAwait(false);
                    }

                    throw new HttpRequestException(error);
                }
            }
            finally
            {
                WasiHttpClientInterop.FreeResult(result);
            }

            return CreateResponse(request, wasiResponse);
        }

        /// <returns>The state of the subtask, which has always ended.</returns>
        private static async Task<uint> WaitForResponseAsync(int subtask, Task sendContentTask, CancellationToken cancellationToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task<uint> responseTask = WasiHttpClientInterop.WaitAsync(subtask, WasiHttpClientImports.CancelSubtask, cts.Token);
            if (!sendContentTask.IsCompleted)
            {
                await Task.WhenAny(responseTask, sendContentTask).ConfigureAwait(false);
            }

            if (sendContentTask.IsCompleted && !sendContentTask.IsCompletedSuccessfully)
            {
                // No response will arrive.
                cts.Cancel();
            }

            return await responseTask.ConfigureAwait(false);
        }

        private static async Task SendContentAsync(HttpContent content, WasiHttpClientRequestStream stream, CancellationToken cancellationToken)
        {
            try
            {
                await content.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
                stream.Finish();
            }
            catch (Exception) when (stream.IsReaderDropped)
            {
                // The host stopped accepting the request body, for example because the server already responded. Waiting for
                // the response tells the outcome of the request.
            }
            finally
            {
                // This aborts the request if it isn't finished.
                stream.Dispose();
            }
        }

        private HttpResponseMessage CreateResponse(HttpRequestMessage request, int wasiResponse)
        {
            var response = new HttpResponseMessage((HttpStatusCode)WasiHttpClientImports.GetStatusCode(wasiResponse)) { RequestMessage = request };
            int headers = WasiHttpClientImports.GetHeaders(wasiResponse);
            response.Content = new StreamContent(new WasiHttpClientResponseStream(this, wasiResponse));
            try
            {
                WasiHttpClientInterop.AddResponseHeaders(headers, response);
                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }

        public void Dispose() => _requestStream?.Dispose();
    }
}
