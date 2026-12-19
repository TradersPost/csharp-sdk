using TradersPost.Generated.Api;
using TradersPost.Generated.Client;

var configuration = new Configuration
{
    BasePath = "https://api.traderspost.io",
    AccessToken = Environment.GetEnvironmentVariable("TRADERSPOST_TOKEN"),
};

var strategies = new StrategiesApi(configuration).StrategiesList(owned: true);

foreach (var strategy in strategies.Data)
{
    Console.WriteLine(strategy.Name);
}
