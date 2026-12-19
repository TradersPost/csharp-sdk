using TradersPost;

using var client = new TradersPostClient(Environment.GetEnvironmentVariable("TRADERSPOST_TOKEN")!);

var strategies = client.Strategies.List(owned: true);

foreach (var strategy in strategies.Data)
{
    Console.WriteLine(strategy.Name);
}
