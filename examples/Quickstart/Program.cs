using TradersPost;

// The token is read from the TRADERSPOST_TOKEN environment variable.
using var client = new TradersPostClient();

var strategies = await client.Strategies.ListAsync(owned: true);

foreach (var strategy in strategies.Data)
{
    Console.WriteLine(strategy.Name);
}
