using TradersPost;
using TradersPost.Streaming;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, args) => { args.Cancel = true; cancellation.Cancel(); };

// The token is read from the TRADERSPOST_TOKEN environment variable and needs the stream:trading scope.
using var client = new TradersPostClient();

// Orders and positions arrive on the trading endpoint: a snapshot first, then each change as it happens.
await using var stream = client.OpenStream(new StreamOptions { Subscriptions = { StreamSubscription.Trading(orders: true, positions: true) } });

try
{
    await foreach (var message in stream.ReadAllAsync(cancellation.Token))
    {
        switch (message)
        {
            case SnapshotMessage snapshot:
                Console.WriteLine($"snapshot of {snapshot.Orders.Count} orders and {snapshot.Positions.Count} positions ({snapshot.Reason})");
                break;
            case OrderMessage update:
                Console.WriteLine($"{update.Event} {update.Data.Symbol} {update.Data.Status} {update.Data.FilledQuantity}");
                break;
            case PositionMessage position:
                Console.WriteLine($"position {position.Data.Symbol} {position.Data.Quantity}");
                break;
            case ClosedMessage closed:
                // The stream reconnects by itself and sends a new snapshot: replace what you hold.
                Console.WriteLine($"socket closed with {closed.Code}, reconnecting: {closed.Reconnecting}");
                break;
        }
    }
}
catch (TradersPostStreamException error)
{
    // A refusal that repeating cannot change: the token lost its scope, or the session was refused.
    Console.WriteLine($"the stream ended: {error.Reason} {error.CloseCode} {error.Message}");
    throw;
}
catch (OperationCanceledException)
{
}
