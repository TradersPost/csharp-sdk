using TradersPost;

// 1. Options: the addresses are only ever what you pass, and the authority in the PEM file is trusted for the REST calls and the stream sockets.
using var staging = new TradersPostClient(new TradersPostClientOptions
{
    Token = "tp_pat_dev",
    BaseUrl = "https://api.dev.example.test",
    GatewayUrl = "wss://stream.dev.example.test",
    CaCertificateFile = "/path/to/dev-ca.pem",
});

// 2. For development, tests and the CI of your own app: TRADERSPOST_TOKEN, TRADERSPOST_BASE_URL and TRADERSPOST_GATEWAY_URL, read only
//    when you call this (an option you pass still wins; an empty variable is not set).
using var fromEnvironment = TradersPostClient.FromEnvironment(new TradersPostClientOptions { CaCertificateFile = "/path/to/dev-ca.pem" });

Console.WriteLine((await staging.Account.GetAsync()).Name);
Console.WriteLine((await fromEnvironment.Account.GetAsync()).Name);
