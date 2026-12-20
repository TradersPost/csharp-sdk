using TradersPost;
using TradersPost.Streaming;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, args) => { args.Cancel = true; cancellation.Cancel(); };

var client = new TradersPostClient(Environment.GetEnvironmentVariable("TRADERSPOST_API_KEY")!);

var quotes = StreamSubscription.Quotes(new[] { "AAPL", "BTC-USD" }, minInterval: TimeSpan.FromMilliseconds(250));
var trading = StreamSubscription.Trading(orders: true, positions: true);

await using var stream = client.OpenStream(new StreamOptions { Subscriptions = { quotes, trading } });

try
{
    await foreach (var message in stream.ReadAllAsync(cancellation.Token))
    {
        switch (message)
        {
            case QuoteMessage quote:
                Console.WriteLine($"{quote.Data.Symbol} {quote.Data.Bid} / {quote.Data.Ask}");
                break;
            case OrderMessage order:
                Console.WriteLine($"order {order.Data.Id} {order.Event}");
                break;
            case SnapshotMessage snapshot:
                Console.WriteLine($"{snapshot.Stream}: {snapshot.Orders.Count + snapshot.Positions.Count} items ({snapshot.Reason})");
                break;
            case ClosedMessage closed:
                Console.WriteLine($"socket closed with {closed.Code}, reconnecting: {closed.Reconnecting}");
                break;
        }
    }
}
catch (OperationCanceledException)
{
}