#nullable enable

using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace TradersPost.Client;

/// <summary>Keeps one call one request, and a stream session small.</summary>
internal partial class ApiClient
{
    // .NET sends a request that has no content again by itself when a reused connection dies before the answer (a cancel, a close), and the
    // SDK never repeats a write: an empty content, which the wire reads the same, stops it.
    partial void InterceptRequest(HttpRequestMessage req)
    {
        if (req.Method != HttpMethod.Get && req.Method != HttpMethod.Head && req.Method != HttpMethod.Options)
        {
            req.Content ??= new ByteArrayContent(Array.Empty<byte>());
        }
    }

    /// <summary>
    /// Set on the client the SDK made: its handler writes a request's body only once a connection is open, so a call that ends while the body has not
    /// started was never sent. What a caller's own <c>HttpClient</c> does with a request is not known.
    /// </summary>
    internal bool OwnsConnections { get; set; }

    /// <summary>The key, on the exception of a timed out call, that says nothing of it was sent.</summary>
    internal const string NeverSentKey = "TradersPost.NeverSent";

    // A stream session is a few hundred bytes: a larger answer is not one, and would be held in memory whole.
    private const int MaxSessionBytes = 1 << 20;

    /// <summary>Sends what the generated <c>ExecAsync</c> built (the format step of the generator calls this in place of <c>HttpClient.SendAsync</c>).</summary>
    private async Task<HttpResponseMessage> SendBoundedAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            var response = await this.SendTrackedAsync(request, cancellationToken).ConfigureAwait(false);
            Readable(response);

            return response;
        }
        catch (Exception exception)
        {
            // From here on the request may be on its way, whatever was raised and by whose client.
            exception.Data[SentKey] = true;

            throw;
        }
    }

    // The generated read throws a raw error for a character set .NET does not know, after a write may have been done.
    private static void Readable(HttpResponseMessage response)
    {
        var charset = response.Content?.Headers.ContentType?.CharSet;

        if (string.IsNullOrEmpty(charset))
        {
            return;
        }

        try
        {
            System.Text.Encoding.GetEncoding(charset.Trim('"'));
        }
        catch (ArgumentException)
        {
            response.Dispose();

            throw new HttpRequestException("The answer names a character set that cannot be read.");
        }
    }

    /// <summary>The key, on an exception raised by sending a request, that says it came from there.</summary>
    internal const string SentKey = "TradersPost.Sent";

    private async Task<HttpResponseMessage> SendTrackedAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!this.OwnsConnections || request.Content == null)
        {
            return await this.SendReadAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var body = new TrackedContent(request.Content);
        request.Content = body;

        try
        {
            return await this.SendReadAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!body.Started)
        {
            exception.Data[NeverSentKey] = true;

            throw;
        }
    }

    private async Task<HttpResponseMessage> SendReadAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!request.RequestUri!.AbsolutePath.EndsWith("/v1/streaming/sessions", StringComparison.Ordinal))
        {
            return await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

        using var unread = response.Content;
        using var body = await unread.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var read = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int count;

        while (true)
        {
            try
            {
                count = await body.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            }
            catch (IOException exception)
            {
                // As HttpClient.SendAsync reports a body it could not read.
                throw new HttpRequestException("The answer was cut off.", exception);
            }

            if (count == 0)
            {
                break;
            }

            if (read.Length + count > MaxSessionBytes)
            {
                response.Dispose();

                throw new HttpRequestException("The answer is larger than " + MaxSessionBytes + " bytes.");
            }

            read.Write(buffer, 0, count);
        }

        var whole = new ByteArrayContent(read.ToArray());

        foreach (var header in unread.Headers)
        {
            whole.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        response.Content = whole;

        return response;
    }

    /// <summary>A request's body that records whether the handler began to write it.</summary>
    private sealed class TrackedContent : HttpContent
    {
        private readonly HttpContent content;

        internal TrackedContent(HttpContent content)
        {
            this.content = content;
            _ = content.Headers.ContentLength; // computed now, so it is among the headers copied

            foreach (var header in content.Headers)
            {
                this.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        internal bool Started { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => this.SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            this.Started = true;

            return this.content.CopyToAsync(stream, context, cancellationToken);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = this.content.Headers.ContentLength ?? 0;

            return this.content.Headers.ContentLength != null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                this.content.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
