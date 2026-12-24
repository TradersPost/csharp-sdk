#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace TradersPost.Streaming;

/// <summary>
/// The queue of <see cref="StreamBackpressure.DropOldest"/>: a full one makes room by dropping the oldest quote that waits, never anything else, and
/// with no quote waiting it holds the writer back. (A bounded channel of the framework can only drop whatever is oldest.)
/// </summary>
internal sealed class DropQuotesChannel : Channel<StreamMessage>
{
    private readonly object gate = new object();
    private readonly LinkedList<StreamMessage> waiting = new LinkedList<StreamMessage>();
    private readonly int capacity;
    private TaskCompletionSource changed = NewSignal();
    private bool completed;
    private Exception? failure;

    public DropQuotesChannel(int capacity)
    {
        this.capacity = capacity;
        this.Reader = new Read(this);
        this.Writer = new Write(this);
    }

    private static TaskCompletionSource NewSignal() => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Signal()
    {
        var signal = this.changed;
        this.changed = NewSignal();
        signal.TrySetResult();
    }

    private sealed class Read : ChannelReader<StreamMessage>
    {
        private readonly DropQuotesChannel channel;

        public Read(DropQuotesChannel channel) => this.channel = channel;

        public override bool TryRead(out StreamMessage item)
        {
            lock (this.channel.gate)
            {
                if (this.channel.waiting.First is not { } first)
                {
                    item = null!;

                    return false;
                }

                item = first.Value;
                this.channel.waiting.RemoveFirst();
                this.channel.Signal();

                return true;
            }
        }

        public override async ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Task signal;

                lock (this.channel.gate)
                {
                    if (this.channel.waiting.Count > 0)
                    {
                        return true;
                    }

                    if (this.channel.completed)
                    {
                        return this.channel.failure == null ? false : throw this.channel.failure;
                    }

                    signal = this.channel.changed.Task;
                }

                await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private sealed class Write : ChannelWriter<StreamMessage>
    {
        private readonly DropQuotesChannel channel;

        public Write(DropQuotesChannel channel) => this.channel = channel;

        public override bool TryWrite(StreamMessage item)
        {
            lock (this.channel.gate)
            {
                if (this.channel.completed)
                {
                    return false;
                }

                if (this.channel.waiting.Count >= this.channel.capacity)
                {
                    var quote = this.channel.waiting.First;

                    while (quote != null && quote.Value is not QuoteMessage)
                    {
                        quote = quote.Next;
                    }

                    if (quote == null)
                    {
                        return false;
                    }

                    this.channel.waiting.Remove(quote);
                }

                this.channel.waiting.AddLast(item);
                this.channel.Signal();

                return true;
            }
        }

        public override async ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Task signal;

                lock (this.channel.gate)
                {
                    if (this.channel.completed)
                    {
                        return false;
                    }

                    if (this.channel.waiting.Count < this.channel.capacity || this.channel.waiting.Any(message => message is QuoteMessage))
                    {
                        return true;
                    }

                    signal = this.channel.changed.Task;
                }

                await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public override bool TryComplete(Exception? error = null)
        {
            lock (this.channel.gate)
            {
                if (this.channel.completed)
                {
                    return false;
                }

                this.channel.completed = true;
                this.channel.failure = error;
                this.channel.Signal();

                return true;
            }
        }
    }
}
