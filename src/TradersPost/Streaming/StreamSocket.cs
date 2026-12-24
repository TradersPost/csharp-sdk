#nullable enable

using System;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TradersPost.Streaming;

/// <summary>What a socket delivered: a text message, or its close (<see cref="Text"/> is null; <see cref="CloseCode"/> is 1006 when it dropped without a close).</summary>
/// <param name="Text">The text of a message, null when the socket closed.</param>
/// <param name="CloseCode">The close code, meaningful when <paramref name="Text"/> is null.</param>
public readonly record struct StreamFrame(string? Text, int CloseCode);

/// <summary>
/// The WebSocket the stream talks through: <see cref="ClientWebSocketAdapter"/> in production, a fake in a test. One socket serves one connection:
/// a new session means a new socket.
/// </summary>
public interface IStreamSocket : IAsyncDisposable
{
    /// <summary>Connects with the subprotocol and the ticket as <c>Authorization: Bearer</c>; throws when the upgrade fails (an <see cref="System.Net.Http.HttpRequestException"/> with its <c>StatusCode</c> when the gateway refused it with an HTTP answer) or the subprotocol is not negotiated.</summary>
    Task ConnectAsync(Uri url, string subprotocol, string ticket, CancellationToken cancellationToken);

    /// <summary>Sends one text message. The stream never calls it twice at once.</summary>
    ValueTask SendAsync(string text, CancellationToken cancellationToken);

    /// <summary>The next message, whole (a message in several frames is joined), or the close. It does not take a token: a pending receive ends by <see cref="CloseAsync"/> or <see cref="Abort"/>, because cancelling a receive aborts a ClientWebSocket.</summary>
    ValueTask<StreamFrame> ReceiveAsync();

    /// <summary>Starts the close handshake; a pending <see cref="ReceiveAsync"/> then returns the close.</summary>
    Task CloseAsync(int code, string reason, CancellationToken cancellationToken);

    /// <summary>Drops the connection without a handshake; a pending <see cref="ReceiveAsync"/> returns a close of 1006.</summary>
    void Abort();
}

/// <summary>A refused upgrade with what the answer asked for, which <see cref="HttpRequestException"/> has no place for.</summary>
internal sealed class HandshakeRefusedException : HttpRequestException
{
    internal HandshakeRefusedException(string message, Exception inner, HttpStatusCode status, TimeSpan? retryAfter)
        : base(message, inner, status) => this.RetryAfter = retryAfter;

    internal TimeSpan? RetryAfter { get; }
}

/// <summary>An <see cref="IStreamSocket"/> over <see cref="ClientWebSocket"/>: no dependency beyond the platform. A message over 1 MiB closes the connection with 1009, which the stream reconnects from.</summary>
public sealed class ClientWebSocketAdapter : IStreamSocket
{
    private const int FrameSize = 16 * 1024;

    // A snapshot of thousands of orders arrives in many frames, a quote in one. The stream reads one message at a time, so one buffer serves every message of the socket; the
    // spill that joins the frames of a long message is kept for the next long one unless it grew large.
    private const int KeepSpill = 256 * 1024;

    // The gateway splits a snapshot into messages of about 16 KiB, so nothing it sends comes near this: without a limit one message could fill the memory.
    private const int MaxMessage = 1 << 20;

    private readonly ClientWebSocket socket = new ClientWebSocket();
    private readonly byte[] buffer = new byte[FrameSize];
    private MemoryStream? spill;

    /// <summary>A socket over <see cref="ClientWebSocket"/>.</summary>
    /// <param name="configure">Sets up the <see cref="ClientWebSocketOptions"/> (a proxy, client certificates, <c>RemoteCertificateValidationCallback</c>) before the subprotocol and the ticket are added.</param>
    public ClientWebSocketAdapter(Action<ClientWebSocketOptions>? configure = null)
    {
        Callbacks.Synchronous(configure, nameof(configure))?.Invoke(this.socket.Options);
    }

    /// <inheritdoc/>
    public async Task ConnectAsync(Uri url, string subprotocol, string ticket, CancellationToken cancellationToken)
    {
        this.socket.Options.AddSubProtocol(subprotocol);
        this.socket.Options.SetRequestHeader("Authorization", "Bearer " + ticket);
        // Without this a refused upgrade reports no status and no headers, and looks like a network failure.
        this.socket.Options.CollectHttpResponseDetails = true;

        try
        {
            await this.socket.ConnectAsync(url, cancellationToken).ConfigureAwait(false);
        }
        catch (WebSocketException exception) when ((int)this.socket.HttpStatusCode >= 400)
        {
            // The gateway refused the upgrade with an HTTP answer: the stream decides from its status whether a retry can help.
            var retryAfter = this.socket.HttpResponseHeaders?.FirstOrDefault(header => string.Equals(header.Key, "Retry-After", StringComparison.OrdinalIgnoreCase)).Value?.FirstOrDefault();

            throw new HandshakeRefusedException("The gateway refused the connection with HTTP " + (int)this.socket.HttpStatusCode + ".", exception, this.socket.HttpStatusCode, TradersPostApiException.ParseRetryAfter(retryAfter));
        }

        if (!string.Equals(this.socket.SubProtocol, subprotocol, StringComparison.Ordinal))
        {
            this.socket.Abort();

            throw new WebSocketException("The server did not accept the " + subprotocol + " subprotocol.");
        }
    }

    /// <inheritdoc/>
    public async ValueTask SendAsync(string text, CancellationToken cancellationToken)
    {
        await this.socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<StreamFrame> ReceiveAsync()
    {
        var buffer = this.buffer;

        try
        {
            while (true)
            {
                // No token: cancelling a receive aborts the socket with no close handshake.
                var result = await this.socket.ReceiveAsync(buffer.AsMemory(), CancellationToken.None).ConfigureAwait(false);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    // The code of a close, 4xxx included, is the close status as a number.
                    var code = (int)(this.socket.CloseStatus ?? (WebSocketCloseStatus)1005);

                    try
                    {
                        if (this.socket.State == WebSocketState.CloseReceived)
                        {
                            await this.socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                    catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or OperationCanceledException)
                    {
                    }

                    return new StreamFrame(null, code);
                }

                if ((this.spill?.Length ?? 0) + result.Count > MaxMessage)
                {
                    this.spill = null;
                    await this.CloseTooBigAsync().ConfigureAwait(false);

                    return new StreamFrame(null, (int)WebSocketCloseStatus.MessageTooBig);
                }

                if (result.EndOfMessage && this.spill is not { Length: > 0 })
                {
                    // The usual case: the whole message came in one frame, so it is read from the buffer the socket reuses, without a copy.
                    return new StreamFrame(Encoding.UTF8.GetString(buffer, 0, result.Count), 0);
                }

                var message = this.spill ??= new MemoryStream();
                message.Write(buffer, 0, result.Count);

                if (result.EndOfMessage)
                {
                    var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                    this.ReleaseSpill();

                    return new StreamFrame(text, 0);
                }
            }
        }
        catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or OperationCanceledException or IOException or InvalidOperationException)
        {
            this.spill = null;

            return new StreamFrame(null, 1006);
        }
    }

    private async ValueTask CloseTooBigAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        try
        {
            await this.socket.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "message too big", timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
        }
    }

    private void ReleaseSpill()
    {
        if (this.spill is { Capacity: > KeepSpill })
        {
            this.spill = null;
        }
        else
        {
            this.spill?.SetLength(0);
        }
    }

    /// <inheritdoc/>
    public async Task CloseAsync(int code, string reason, CancellationToken cancellationToken)
    {
        if (this.socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            await this.socket.CloseOutputAsync((WebSocketCloseStatus)code, reason, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public void Abort() => this.socket.Abort();

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        this.socket.Dispose();

        return default;
    }
}
