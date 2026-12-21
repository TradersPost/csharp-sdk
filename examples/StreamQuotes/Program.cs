using TradersPost;
using TradersPost.Streaming;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, args) => { args.Cancel = true; cancellation.Cancel(); };

// The token is read from the TRADERSPOST_TOKEN environment variable and needs the stream:market scope.
using var client = new TradersPostClient();

var quotes = StreamSubscription.Quotes(new[] { "AAPL", "BTC-USD" }, minInterval: TimeSpan.FromMilliseconds(250));

await using var stream = client.OpenStream(new StreamOptions { Subscriptions = { quotes } });

try
{
    await foreach (var message in stream.ReadAllAsync(cancellation.Token))
    {
        switch (message)
        {
            case QuoteMessage quote:
                Console.WriteLine($"{quote.Data.Symbol} {quote.Data.Bid} / {quote.Data.Ask}");
                break;
            case ClosedMessage closed when closed.Reconnecting:
                Console.WriteLine($"reconnecting in {closed.Delay.TotalSeconds:0.0} seconds");
                break;
        }
    }
}
catch (TradersPostStreamException error)
{
    Console.WriteLine($"the stream ended: {error.Reason} {error.Message}");
    throw;
}
catch (OperationCanceledException)
{
}
