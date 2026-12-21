using TradersPost;

try
{
    // The token is read from the TRADERSPOST_TOKEN environment variable.
    using var client = new TradersPostClient();

    var strategies = await client.Strategies.ListAsync(owned: true);

    foreach (var strategy in strategies.Data)
    {
        Console.WriteLine(strategy.Name);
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
