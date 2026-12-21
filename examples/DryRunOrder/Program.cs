using TradersPost;
using TradersPost.Model;

try
{
    // The token is read from the TRADERSPOST_TOKEN environment variable.
    using var client = new TradersPostClient();

    var strategies = await client.Strategies.ListAsync(owned: true);

    foreach (var strategy in strategies.Data)
    {
        Console.WriteLine(strategy.Name);
    }

    // The connection account the order would go to.
    var account = Environment.GetEnvironmentVariable("TRADERSPOST_CONNECTION_ACCOUNT_ID");

    if (!string.IsNullOrEmpty(account))
    {
        var order = new CreateOrderInput(symbol: "AAPL", side: OrderSide.Buy, orderType: OrderType.Market) { Quantity = "1" };

        // A dry run: nothing is sent to the broker, and a preview takes no idempotency key.
        var plan = await client.Orders.PreviewCreateAsync(account, order);

        Console.WriteLine($"warnings: {string.Join(", ", plan.Warnings)}; blocked by: {string.Join(", ", plan.BlockedBy)}");
    }
}
catch (TradersPostApiException error)
{
    // The API answered with a problem: its status and code, and the request id to give to support.
    Console.WriteLine($"{error.Status} {error.Code} {error.Message} (request {error.RequestId})");
    throw;
}
catch (TradersPostException error)
{
    // No answer (a connection that failed, a timeout), or a mistake in the configuration or in the call.
    Console.WriteLine(error.Message);
    throw;
}
