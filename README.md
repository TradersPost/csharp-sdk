# TradersPost C# SDK

The C# client for the [TradersPost API](https://docs.traderspost.io). Use it to
read and change your account, strategies, subscriptions, orders and positions from C# code.

| Property | Value |
|---|---|
| Package | NuGet package `TradersPost` (assembly and root namespace `TradersPost`) |
| Requires | .NET 8 or newer; built and tested on .NET 8, 9 and 10 |
| API | `https://api.traderspost.io`, version 1 (`/v1`) |
| Status | **Preview.** Version 0.5.0 is published to NuGet. |

## Install

```bash
dotnet add package TradersPost
```

Requires .NET 8 or later. The models are in the `TradersPost.Model` namespace (`using TradersPost.Model;`); the client and its exceptions are in `TradersPost`, and the stream is in `TradersPost.Streaming`.

## Authentication

Every call sends `Authorization: Bearer <token>`. A token is one of:

- a **personal API token**, made in your account settings, for your own account;
- an **OAuth access token**, which a trader's approval gives your app, for the accounts that approved it.

A token acts for one account and carries the scopes it was given. Live trading needs `write:trading:live`; the default scopes
cover reading, configuration and paper trading. Keep tokens out of source control: read them from the environment. When you
pass no token, `new TradersPostClient()` reads `TRADERSPOST_TOKEN`; with neither, building the client throws a `TradersPostConfigurationException`,
and no call ever sends an empty bearer.

**The default API is production.** Unless you point it elsewhere with `BaseUrl`, the client talks to `https://api.traderspost.io`, and a token for a live account trades with real money: set it before you run an example against a
development or staging host, or the token goes to production. The only environment variable the client reads for its
settings is `TRADERSPOST_TOKEN`: no variable changes the address, so a stray one cannot send your token to another server.
A token without `write:trading:live` cannot place a live order whatever the address.

## Sign in with OAuth

An app that acts for other people asks each person to approve it instead of asking for their tokens: the OAuth 2.1 authorization code
flow with PKCE (`S256`), which the API supports with refresh tokens and apps that register themselves. The result is an OAuth access
token for [Authentication](#authentication): the account of the person who approved, and the scopes they approved.
`TradersPost.OAuth` has one call for each step and needs neither a token nor a client. It sends nothing for the steps that need no server.

1. **Make the helpers** with your app: `new OAuthClient(new OAuthOptions { ClientId = clientId })`. An app is a client id you registered (`oauth.RegisterAsync(name, redirectUris)`), or the
   `https` address of a file it hosts (`ClientMetadataDocument` writes it). A server other than production says where its sign-in
   page is: read it with `oauth.DiscoverAsync()` and give it to the helpers with `new OAuthClient(options.WithMetadata(metadata))`. Reading it checks that
   the server's `issuer` is exactly the address you asked, character for character. The helpers use `https` for every address; plain
   `http` is accepted only for `localhost`, `127.0.0.1` and `[::1]`.
2. **Build the authorization request** with `oauth.NewAuthorizationRequest(redirectUri, scopes)`: the address to send the person to, the redirect address you
   registered, and the scopes you ask for (`Scope` and `Scope.Defaults`; leave them out and the request names none, which the API reads as the
   two read scopes only; the helpers' default set, which you pass yourself, is read, configuration, paper trading and the two streams,
   never live trading). It returns `Url`, `State` and `CodeVerifier`. Keep the state and the
   code verifier on your server, in the person's session, **never in the address or the browser**.
3. **Send the person to the address.** They sign in to TradersPost and approve or refuse.
4. **Read the redirect** with `OAuthClient.ParseCallback(callbackUrl, state, issuer)`: it gives the code only when the state is the one you kept and the answer
   comes from the authorization server you asked (the `iss` of RFC 9207). A redirect that repeats `state`, `iss` or `code` is refused.
   When the person said no, or anything is wrong, it raises `OAuthException`, and the code is not used.
5. **Trade the code for tokens** with `oauth.ExchangeAsync(code, redirectUri, codeVerifier)` and the code verifier. A code works once: using it twice is an
   `invalid_grant` that also revokes the tokens it gave. If the call ends without an answer (a connection or timeout error, or a call
   you cancelled or aborted), or with an answer that cannot be used (a proxy's 5xx, not JSON, too large), the server may already have
   spent the code: start the sign-in again rather than send it twice.
6. **Use the access token** as the token of the client, where you would pass a personal API token ([Authentication](#authentication)).
7. **Renew it** with `oauth.RefreshAsync(refreshToken)` before it ends (`tokens.Expired(margin)` says when). The refresh token changes at each renewal:
   **store the new one**, and keep the tokens like passwords. A renewal may ask for fewer scopes than the approval gave, never more.
   A renewal that ends without an answer (a connection or timeout error, or a call you cancelled or aborted), or with an answer that
   cannot be used (a proxy's 5xx, not JSON, too large), may already have spent the old refresh token, and sending a spent one again
   revokes the whole grant: sign the person in again instead of retrying with it.
   A program that renews by itself (a token provider) therefore forgets the refresh token before it sends it, and keeps the new tokens in
   memory before it stores them, so a failure of either step never sends a spent token. It lets a renewal that has started finish and
   keeps its tokens, also when the caller that needed them gives up or the program is about to end.
   Programs that share one stored token need a lock that all of them take. Under it, each reads the stored tokens again and renews only
   if those have expired. It stores them **without** the refresh token before it sends it, so none is there to be sent twice, and stores
   the new tokens before it lets the lock go. If the renewal fails, it puts the old token back and never sends it again itself: another
   program, or a restart, may try it once. A program that finds no refresh token signs the person in again.

The tokens come back as `TokenSet`. The SDK does not store them, does not renew them by itself and does not listen for the
redirect: your app does, in the way its kind of app does it (a web page, a command line tool on a loopback address, a private-use
address scheme on a phone). Printing a `TokenSet` or turning it into JSON leaves the
tokens out on purpose, so store the access token, the refresh token, the expiry and the scopes yourself
(in an encrypted store, like a password) and rebuild the `TokenSet` from them with `new TokenSet(accessToken, "Bearer", refreshToken, scopes, expiresAt)`.

**A server-side app with a secret** (a confidential app) passes it to the helpers (`new OAuthOptions { ClientId = clientId, ClientSecret = secret }`, with `ClientAuth = ClientAuthMethod.ClientSecretBasic` for HTTP Basic), which send it in the body of the
token request, or as HTTP Basic when you choose that: never both. Keep the secret out of source control, as for a token. A public app (a program people
install, a single-page app) has no secret and relies on PKCE.

**Errors.** Every refusal of an OAuth endpoint is `OAuthException`, and it is not an error of a call of the API. It carries
`Code`, `Description`, `Status`, `RetryAfter` and `Challenge`: `invalid_grant` (a code or refresh token that is used, expired or revoked: sign the person in again),
`invalid_client` (a wrong secret), `invalid_scope`, `invalid_target`, and `temporarily_unavailable` with the wait it asks for when the
token endpoint's limit of 30 requests a minute for each app and address is passed. A server that cannot be reached is the connection or
timeout error of the SDK, as for any call. The helpers never follow a redirect, because a token request carries a secret: an answer that is
a redirect is a `bad_response`. If you give the helpers your own HTTP client, it must not follow redirects either.

```csharp
using System.Net;
using System.Text;
using TradersPost;
using TradersPost.OAuth;

// 1. Make the helpers. They need an app (a client id you registered) and no token; a confidential app adds ClientSecret. The stand-in below answers the token
//    endpoint, so this program sends nothing to a real server: leave HttpClient out in your app.
using var oauth = new OAuthClient(new OAuthOptions { ClientId = "example-app", HttpClient = new HttpClient(new FakeServer()) });
const string redirectUri = "https://app.example/callback";

try
{
    // 2. Build the authorization request: send the person to Url, and keep State and CodeVerifier in their session on your server.
    var request = oauth.NewAuthorizationRequest(redirectUri, Scope.Defaults);

    Console.WriteLine("send the person to " + request.Url);

    // 3. The person approves and the server sends them back to your redirect address. Here is what that address looks like (made up for this example).
    const string issuer = "https://api.traderspost.io";
    var callback = redirectUri + "?code=example-code&state=" + Uri.EscapeDataString(request.State) + "&iss=" + Uri.EscapeDataString(issuer);

    // 4. Read the redirect: the state and the issuer must match, or the code is not used.
    var code = OAuthClient.ParseCallback(callback, request.State, issuer);

    // 5. Trade the code for tokens. The code works once.
    var tokens = await oauth.ExchangeAsync(code, redirectUri, request.CodeVerifier);

    // 6. Use the access token as the token of the client. Keep the tokens like passwords: print the scopes, never a token.
    using var client = new TradersPostClient(tokens.AccessToken);

    Console.WriteLine("signed in for " + string.Join(" ", tokens.Scopes));

    // 7. Renew it when it is, or is nearly, expired. The margin here is two hours so that the fake token of one hour takes the refresh path;
    //    use a minute or so in your app. The refresh token changes at each renewal, so store the new one.
    if (tokens.Expired(TimeSpan.FromHours(2)))
    {
        tokens = await oauth.RefreshAsync(tokens.RefreshToken);

        Console.WriteLine("renewed for " + string.Join(" ", tokens.Scopes));
    }
}
catch (OAuthException exception)
{
    // The server refused a step (invalid_grant, access_denied, state_mismatch...).
    Console.Error.WriteLine(exception.Code + " " + exception.Description);
    Environment.Exit(1);
}
catch (TradersPostConnectionException exception)
{
    // The server could not be reached, or took too long (a TradersPostTimeoutException).
    Console.Error.WriteLine(exception.Message);
    Environment.Exit(1);
}

// A stand-in for the token endpoint.
internal sealed class FakeServer : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"access_token\":\"example-access-token\",\"token_type\":\"Bearer\",\"expires_in\":3600,\"refresh_token\":\"example-refresh-token\",\"scope\":\"read:account read:trading\"}",
                Encoding.UTF8,
                "application/json"),
        });
}
```

[`examples/OAuthSignIn/Program.cs`](examples/OAuthSignIn/Program.cs) is compiled by CI.

### Keeping the access token fresh

An access token lasts about an hour. Set `TradersPostClientOptions.TokenProvider` instead of `Token`, and a program or a stream that runs longer
keeps working. The client calls it before every request and before every streaming session is opened (the first connection, a renewal, a
reconnect), caches nothing and refreshes nothing itself. Keep the `TokenSet`, renew it when it has expired, and answer its access token.
A refresh token works once, so forget it before you send it, and keep the new tokens in memory before you store them:

```csharp
using TradersPost;
using TradersPost.OAuth;

var oauth = new OAuthClient(new OAuthOptions { ClientId = "..." });
var sync = new object();
var tokens = await LoadTokens();
string? unsent = tokens.RefreshToken; // the refresh token that was never sent
Task<string>? current = null; // shared by every call that needs a token

try
{
    using var client = new TradersPostClient(new TradersPostClientOptions
    {
        TokenProvider = cancellationToken =>
        {
            lock (sync)
            {
                if (current == null || current.IsCompleted)
                {
                    current = AccessToken();
                }

                // A call that times out stops waiting; the refresh it started goes on.
                return current.WaitAsync(cancellationToken);
            }
        },
    });

    await client.Account.GetAsync(); // your calls
}
finally
{
    // Before the program ends, however it ends: a refresh that is still running holds the only copy of the new tokens.
    Task<string>? running;

    lock (sync)
    {
        running = current;
    }

    if (running != null)
    {
        try
        {
            await running;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("The access token was not renewed: " + error.Message);
        }
    }
}

async Task<string> AccessToken()
{
    if (tokens.Expired(TimeSpan.FromSeconds(60)))
    {
        var spent = unsent ?? throw new InvalidOperationException("Sign in again: there is no refresh token that is safe to send.");
        unsent = null; // never sent twice
        tokens = await oauth.RefreshAsync(spent); // no call's token; in memory first
        unsent = tokens.RefreshToken;

        try
        {
            await SaveTokens(tokens);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("The new tokens are not stored: " + error.Message);
        }
    }

    return tokens.AccessToken;
}

Task<TokenSet> LoadTokens() => throw new NotImplementedException("read them from your store");
Task SaveTokens(TokenSet set) => throw new NotImplementedException("write them to your store");
```

**Never send a refresh token twice.** The shared task covers one process: programs that share a store take a lock of their own, as the
renewal step above describes.

Cancelling `RefreshAsync` stops it only before it is sent: once sent, it is read within the timeout and returns the new tokens.

Behind a private certificate authority, the helpers take `OAuthOptions.CaCertificateFile`, the same option as the client, or your own
`OAuthOptions.HttpClient`.

## Quick start

```csharp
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
```

[`examples/Quickstart/Program.cs`](examples/Quickstart/Program.cs) is this snippet, and CI compiles it.
[`examples/DryRunOrder/Program.cs`](examples/DryRunOrder/Program.cs) lists strategies, then previews an order.

## The client

`TradersPostClient` is the entry point. It has one property per group of the API (`Account`, `Brokers`, `ConnectionAccounts`, `Connections`, `Options`, `Orders`, `Positions`, `Quotes`, `Signals`, `Strategies`, `Streaming`, `Subscriptions`, `Tickers` and `Trades`) with one method per operation, named for what it does: the name the `tp` command line gives the operation plus `Async`.

Every method is asynchronous and takes a `CancellationToken`, which only the [per-call options](#per-call-options) follow. Optional parameters are named and default to nothing:

```csharp
var account = await client.Account.GetAsync();                           // the account of the token
var strategies = await client.Strategies.ListAsync(owned: true);
var enabled = await client.Strategies.EnableAsync(strategyId);           // what was written
var order = await client.Orders.CreateAsync(accountId, new CreateOrderInput(symbol: "AAPL", side: OrderSide.Buy, orderType: OrderType.Market) { Quantity = "10" }, idempotencyKey: "signal-4711");
```

The order above passes a stable `idempotencyKey`: read [Retries and idempotency](#retries-and-idempotency) before you place orders from code that may run a call twice.

Every property is typed as an interface (`ITradersPostClient`, `IStrategiesResource`, ...), so code that depends on the interface can be tested with a double (see [Testing your code](#testing-your-code)). Decimal amounts (quantities, prices) are strings, so nothing is rounded on the way (see [Decimals](#decimals)).

### Models

- **Ids are checked.** A method refuses a value that is not an id with a `TradersPostInvalidArgumentException` that names the parameter (`ParameterName`).
- **Optional means omitted.** A property you do not set is not sent: `new UpdateStrategyInput { Name = "x" }` sends `{"name":"x"}` and changes
  nothing else. Optional booleans and numbers are nullable (`bool?`), so `false` (send false) differs from `null` (leave it).
- **Required means required.** A value the API needs is a constructor parameter (`new CreateStrategyInput(name: "Momentum")`), so a missing
  one does not compile; every optional value is a property. The models you read are never strict: a property the API left out (`fields=id,name`) is `null`.
- **Enums are open.** `OrderSide.Buy` is a value like an enum member, and a value the API adds later is
  kept (see Versioning): `value.Value` is the text sent and `value.IsKnown` says whether it is a known one. Compare with `==`. A value the API writes in capitals (an exchange
  or a currency code: `Exchange.NASDAQ`) is a code and keeps its capitals; every other value is `PascalCase` of the wire value.
- **Clearing a field.** A nullable optional property is sent when you assign it, `null` included: `new UpdateStrategyInput { StrikeCount = null }`
  sends `"strike_count": null` and clears it, while a property you never assign is left out.
- **Lists and times.** `symbols` and `assetClasses` take a sequence (`symbols: new[] { "AAPL", "MSFT" }`, sent as `AAPL,MSFT`), except that `Quotes.ListAsync` takes its symbols as one string, `"AAPL,MSFT"`; `start` and `end`
  take a `DateTimeOffset` (a `DateTime` converts implicitly), sent as RFC 3339.
- **Orders and the other inputs are built by name.** A constructor takes only the values the API requires, and every optional value is a
  property, set with an object initializer: `new CreateOrderInput(symbol: "AAPL", side: OrderSide.Buy, orderType: OrderType.Limit) { Quantity = "10", LimitPrice = "189.50" }`.
  A quantity cannot land in the price, because nothing is positional beyond the required values.
- **The order status is an open enum too.** `order.Status` is an `OrderStatus`: `OrderStatus.Filled`, `PartiallyFilled`, `Canceled`, `Rejected`,
  `Expired`, `New`, `PendingNew`, `PendingCancel`, `PendingReplace`, `Replaced`, `Failed`, `Draft` (an order a preview planned) and the other
  statuses brokers report (`OrderStatus.Open`, `Accepted`, `Submitted`, `Stopped`, `DoneForDay`...). A broker may report one that is not listed: treat it as still working. `order.Status == OrderStatus.Filled` compares.
- **System.Text.Json and Newtonsoft.Json write the same JSON.** Every model carries a `System.Text.Json` converter that uses the code the SDK itself
  uses on the wire, so returning a model from an ASP.NET Core minimal API or controller (`return Results.Ok(order)`) writes the same names
  (`connection_account_id`), the same omitted and null fields and the same enum text as `order.ToJson()`, whatever `JsonSerializerOptions`, naming
  policy or source-generated context the application sets. Reading a model with either serializer gives the same values. A test in the package
  serializes models with both and compares the JSON. The package depends on `Newtonsoft.Json` (the models and the wire format are built on it) and
  on `Microsoft.Extensions.DependencyInjection.Abstractions` (for `AddTradersPost`); it has no other dependency.
- `model.ToString()` is the compact JSON of the model, with the address of a webhook and the ticket of a streaming session masked (`***`), and `model.ToJson()` the indented one with both in full.
  That masking is `ToString()` only: JSON of a `WebhookUrl`, `StreamingEndpoint` or `StreamingSession` (`Streaming.OpenAsync`) from either serializer holds the URL and the tickets in full.

### Ids

An id in a model is a string (broker order ids are not UUIDs), and a method that takes the id of a record takes a `string` or a `Guid` (written lowercase, hyphenated):
pass `strategy.Id` back as it is, or a `Guid` of your own.

```csharp
var strategy = await client.Strategies.GetAsync(strategyId);                     // a string
var again = await client.Strategies.GetAsync(Guid.Parse(strategyId));         // a Guid
```

## Configuration

`new TradersPostClient()` reads the token from `TRADERSPOST_TOKEN`; `new TradersPostClient(token)` takes it; a
`TradersPostClientOptions` sets everything.

```csharp
using var client = new TradersPostClient(new TradersPostClientOptions
{
    Token = "...",                               // default: the TRADERSPOST_TOKEN environment variable
    BaseUrl = "https://api.traderspost.io",      // default: this; never read from the environment
    GatewayUrl = "wss://relay.internal:8443",    // streams only: another gateway than the one a session names
    Timeout = TimeSpan.FromSeconds(30),          // per attempt, headers and body; default 30 seconds
    HttpClient = httpClient,                     // your own HttpClient (proxy, handler, logging, tests); default: the client makes one
    UserAgentSuffix = "my-bot/1.0",              // appended to traderspost-dotnet/<version>
    // CaCertificateFile = "/etc/ssl/dev-ca.pem", // instead of HttpClient: a private certificate authority, for the REST calls and the stream sockets
    RequireIdempotencyKey = false,               // true: a write without an idempotencyKey is refused (see Retries and idempotency)
});
```

`TokenProvider` takes the place of `Token` for a token that changes while the client lives (see [keeping the access token
fresh](#keeping-the-access-token-fresh)). Set one of the two: both, or neither and no `TRADERSPOST_TOKEN`, is a `TradersPostConfigurationException`. When
the provider throws or answers nothing, the call throws that exception (what the provider threw is inside) before anything is sent.

With dependency injection, `AddTradersPost` registers one `ITradersPostClient` for the application (the token is read from
`TRADERSPOST_TOKEN` unless you set it), and a client made from `IHttpClientFactory` goes in through `HttpClient`:

```csharp
using Microsoft.Extensions.DependencyInjection;

// The API never redirects: a followed redirect would send an order and its key again, possibly to another host.
services.AddHttpClient("traderspost")
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
services.AddTradersPost((provider, options) =>
{
    options.HttpClient = provider.GetRequiredService<IHttpClientFactory>().CreateClient("traderspost");
});
```

The same in every SDK:

- **Token.** Pass it as `Token`, or set `TRADERSPOST_TOKEN`; [Authentication](#authentication) says what happens with neither.
- **Production by default.** The client calls `https://api.traderspost.io` unless you set `BaseUrl`; [Another environment](#another-environment-development-and-testing) shows the options and the opt-in helper that read an address.
- **Gateway.** `GatewayUrl` moves the streams only (a path on it, such as a proxy at `/tp`, is kept in front of the stream path); left out, a stream connects to the address its streaming session names. The ticket is sent to that host: name only one you trust.
- **Timeout.** 30 seconds by default, for the headers and the body of one request.
- **Sharing.** The client is safe to share between threads and tasks: make one and keep it. It is `IDisposable`: disposing it ends the streams it opened, and disposes the `HttpClient` it made, never one you gave it.

## Another environment (development and testing)

A client talks to production unless you say otherwise ([Authentication](#authentication)). Pointing it elsewhere is always explicit, in one of
three ways, and the SDK never reads an address from the environment on its own.

1. **Options**: `BaseUrl` for the API and `GatewayUrl` for the stream gateway (see [Configuration](#configuration)).
2. **The opt-in helper** `TradersPostClient.FromEnvironment()` reads `TRADERSPOST_TOKEN`, `TRADERSPOST_BASE_URL` and `TRADERSPOST_GATEWAY_URL`, and nothing else, when you call it. An option you pass to it wins over the variable. An empty variable counts as unset. It is for development, tests and the CI of your own app; a customer-facing app uses the plain constructor, which reads only the token.
3. **A private certificate authority** (a development stack with its own CA): `CaCertificateFile` is the path of a PEM file, trusted by the REST calls **and** the stream sockets of that client (a certificate it signed is accepted; a wrong host name, an expired certificate or another authority is still refused). It cannot be combined with an `HttpClient` of your own: then set `TradersPostTls.TrustCertificateAuthority(path)` on the handler yourself (see Streaming).

Trust the CA rather than turning certificate verification off: the token travels in every request.

```csharp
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
```

## Pagination

A list call answers one page: `Data` holds the items and `Pagination.NextCursor` the cursor of the next page. To walk every item without handling cursors, use the `ListAllAsync` form of a list method, which returns an `IAsyncEnumerable<T>` over every item. It requests a page only when the loop needs one, so you can stop early and the requests stop with you: nothing is read ahead, and no helper collects everything (each page is one request, so you decide how many to make). It keeps the filters you set, `limit` sets the size of a page, and the walk ends when the API says there is no next page or a page repeats its cursor. An error from the API throws from the loop. Quotes and the expirations and strikes of options are not paged, so there is no next page to ask for: a call quotes at most 25 symbols, and strikes are the 12 rows nearest the current price unless you ask for more (200 at most).

```csharp
await foreach (var strategy in client.Strategies.ListAllAsync(owned: true, limit: 100))
{
    Console.WriteLine(strategy.Name);
}
```

## Per-call options

The options of a call apply to that call only; the client is untouched.

The last argument of every method, after the `CancellationToken`, is a `TradersPostRequestOptions` that overrides one call:

| Option | Meaning |
|---|---|
| `Timeout` | This call's deadline, for the headers **and** the body, instead of the client's. A `TimeSpan`. |
| `IdempotencyKey` | A write only: the key this call is sent with, instead of the random one. A read or a preview given one is an invalid-argument error, since a key means nothing there. The same as the `idempotencyKey` argument. A key on a read or on a preview, or one that differs from that argument, is a `TradersPostInvalidArgumentException`. |
| `Headers` | Extra request headers for this call (a trace id). `Authorization`, `Content-Type`, `Accept`, `User-Agent` and `Idempotency-Key` are the SDK's (add to the User-Agent with the client's own option): naming one is an invalid-argument error, and nothing is sent. `Host` is refused as well, and `User-Agent` is the SDK's too (add to it with `TradersPostClientOptions.UserAgentSuffix`). A header with one of those names, in any case, is a `TradersPostInvalidArgumentException`. |
| `OnResponse` | A callback that receives the status, the headers and the request id of the final answer, an error answer included. What it throws after a write ends the call in a `TradersPostConnectionException` with it as the inner exception (an answer did come), with the key and the request id. |
| Cancelling: the `CancellationToken` | Every method takes one, last before the options. |

```csharp
var created = await client.Orders.CreateAsync(accountId, order, options: new TradersPostRequestOptions
{
    Timeout = TimeSpan.FromSeconds(5),                                       // this call only, headers and body
    IdempotencyKey = "signal-4711",                                          // the same as the idempotencyKey argument
    Headers = { ["X-Trace"] = "abc" },                                       // extra request headers
    OnResponse = info => Console.WriteLine($"{info.Status} {info.RequestId}"), // the final response, success or failure
});
```

`ListAllAsync` passes the options to every page request. There is no per-call retry option: the SDK never retries.

## Dry runs

An operation that changes something and can be previewed comes as two methods: `EnableAsync` does it and answers what
it came to, and `PreviewEnableAsync` sends the same request as a dry run (`dry_run=true`), changes **nothing** and answers
what the call would do. The API wraps a dry run as `{dry_run, result, preview}`; the SDK takes the member out for you, so a preview
is a model of its own (such as `StrategyTogglePreview`), never an envelope you have to take apart. A preview needs the same scopes
as the write. It changes nothing, so it takes no idempotency key.

```csharp
var preview = await client.Strategies.PreviewEnableAsync(strategyId);   // nothing changes
var result = await client.Strategies.EnableAsync(strategyId);           // the write
```

An order previews the same way, and nothing is sent to the broker:

```csharp
var preview = await client.Orders.PreviewCreateAsync(accountId, order);   // what the order would do
var created = await client.Orders.CreateAsync(accountId, order, idempotencyKey: "signal-4711");   // the order
```

A preview has no `idempotencyKey` parameter, and a key given in its per-call options is a `TradersPostInvalidArgumentException`: nothing is sent.

[`examples/DryRunOrder/Program.cs`](examples/DryRunOrder/Program.cs) lists the strategies, then previews an order the way a program would, with the errors handled; CI compiles it.

## Errors

Every error of the SDK is a `TradersPostException`, the root of all of them. `TradersPostApiException` is an answer of the API, `TradersPostConnectionException` (with its `TradersPostTimeoutException`) is a call that got no answer (or one that could not be unpacked, or a write whose `OnResponse` callback threw), and `TradersPostConfigurationException` and `TradersPostInvalidArgumentException` are mistakes of the caller that are refused before anything is sent.

API errors share the branch `TradersPostApiException`, with a subclass for each status in the table below; any other status is `TradersPostApiException` itself, so no refusal is lost. Connection, timeout, configuration and invalid-argument errors are outside that branch: no whole answer arrived, or nothing was sent.

| Status | Exception | When |
|---|---|---|
| 400 | `TradersPostBadRequestException` | the request is malformed (a cursor that is not one, a body that is not JSON) |
| 401 | `TradersPostAuthenticationException` | the token is missing, wrong, expired or revoked |
| 402 | `TradersPostPaymentRequiredException` | the plan does not include it |
| 403 | `TradersPostPermissionException` | the token lacks a scope (`RequiredScopes` names them), or the account may not do this |
| 404 | `TradersPostNotFoundException` | there is no such thing on this account |
| 409 | `TradersPostConflictException` | the call conflicts with the state, or its `Idempotency-Key` is in use by a call still running (`idempotency_in_progress`) |
| 422 | `TradersPostValidationException` | a value is refused: `Errors` lists each field and why; the list is empty when the whole request is refused (`order_refused`, `idempotency_key_reused`), so switch on the code |
| 429 | `TradersPostRateLimitException` | too many requests; `RetryAfter` says how long the API asks to wait |
| 5xx | `TradersPostServerException` | the API or a broker behind it failed |
| any other (405, 410, 413, ...) | `TradersPostApiException` itself | a refusal without a kind of its own |
| none | `TradersPostConnectionException` | no whole answer arrived: refused, reset, cut off, DNS, TLS |
| none | `TradersPostTimeoutException` (a `TradersPostConnectionException`) | the deadline passed, before the headers or while the body was read |
| none | `TradersPostConfigurationException` | the client was built without a token, or with an option that cannot work: nothing was sent |
| none | `TradersPostInvalidArgumentException` | an argument the client refuses before sending it: nothing was sent |

```csharp
try
{
    await client.Orders.CreateAsync(accountId, order);
}
catch (TradersPostValidationException error)
{
    foreach (var field in error.Errors)
    {
        Console.WriteLine($"{field.Field}: {field.Message}");
    }
}
catch (TradersPostRateLimitException error)
{
    await Task.Delay(error.RetryAfter ?? TimeSpan.FromSeconds(1));
}
catch (TradersPostAuthenticationException)
{
    // the token is wrong or expired
}
catch (TradersPostApiException error)
{
    Console.WriteLine($"{error.Status} {error.Code} {error.Message} (request {error.RequestId})");
}
catch (TradersPostInvalidArgumentException error)
{
    // a mistake in the call, refused before anything was sent
    Console.WriteLine($"{error.ParameterName}: {error.Message}");
}
catch (TradersPostException error)
{
    // no answer (a connection that failed or a timeout), or a configuration error
    Console.WriteLine(error.Message);
}
```

What an error holds (the status, the headers, the body and the problem only when the API answered):

| Member | Holds |
|---|---|
| `Status` | the HTTP status |
| `Code` | the API's stable problem code (`not_found`, `validation_failed`, `rate_limited`, ...): switch on it, not on the message |
| `Message` | what happened in a sentence: the problem's `detail`, else its `title`. It never holds the body or the headers. |
| `Problem` | the parsed `application/problem+json` body |
| `RequestId` | the id to quote to TradersPost support (the problem's, else the `X-Request-Id` header) |
| `RetryAfter` | how long the API asked to wait, from `Retry-After` as seconds or as an HTTP date (a `TimeSpan?`, null when the API sent no `Retry-After`) |
| `Headers` | all the headers of the answer |
| `Body` | the body of the answer, not parsed |
| `IdempotencyKey` | for a write, the `Idempotency-Key` it was sent with (yours, or the one the SDK made), also when no whole answer came; empty for a read |
| `Retryable` | advice: whether sending the same call again is safe (below) |
| `OutcomeUnknown` | whether a write may have been applied (below) |

`Status`, `Code`, `Problem`, `RequestId`, `RetryAfter`, `Headers` and `Body` are on `TradersPostApiException`; `Retryable`, `OutcomeUnknown` and `IdempotencyKey` are on every `TradersPostException`. A `TradersPostConnectionException` has no `Status`, and the cause is in `InnerException`; a `TradersPostTimeoutException` is a call that took longer than `Timeout`. A success answer that cannot be read as what the call documents is a `TradersPostApiException` with the code `invalid_response`, and for a write its `OutcomeUnknown` is true. The SDK follows no redirect: a `3xx` is a `TradersPostApiException`. With an `HttpClient` of your own, turn `AllowAutoRedirect` off on its handler, so an order and its key are never sent to another address.

A mistake of the caller is an SDK error too, and is raised before anything is sent: a `TradersPostConfigurationException` for a client or a stream that cannot be made as configured (no token, a timeout that is not positive, `CaCertificateFile` together with an `HttpClient`, a gateway address that is not one, a `BaseBackoff` under a second), and a `TradersPostInvalidArgumentException` for an argument or per-call option the SDK refuses (an id that is not a UUID, a required argument that is null, a header the SDK owns, an idempotency key on a read or on a preview, a timeout that is not positive); `ParameterName` names the argument. Neither is a `TradersPostApiException`, and `Retryable` and `OutcomeUnknown` are false for both. Cancelling a call through its `CancellationToken` throws an `OperationCanceledException`, as usual. For a write that may have been sent it is a `TradersPostCanceledException`, which is one, with the `IdempotencyKey` of the call and `OutcomeUnknown` true: catch it before `OperationCanceledException`.

An answer that cannot be read keeps its text on `Body`, and neither the message nor `ToString()` repeats it. An answer that could not be unpacked, or whose character set is unknown, is a `TradersPostConnectionException` and has no `Body`; a compressed body that nobody unpacked is on `Body` as unreadable text. The exception is an operation whose successful answer holds a secret (the webhook address, the stream ticket, an OAuth token): the body of its 2xx answer is never kept, whatever went wrong with it.

`retryable` is advice only: the SDK never retries a call, you decide. **`outcome_unknown`** is true only for a write that may have been applied and for which there is no definitive answer: a problem body that says `outcome_unknown: true` marks a write so on any status, a `4xx` included, as is a write answered `409` `idempotency_in_progress` (or a `409` whose body names no code), and a read and a preview never are; [Retries and idempotency](#retries-and-idempotency) says when, and what to do then.

## Retries and idempotency

**The SDK never retries a call: handle a failure yourself.** One call is one request: no repeat, no backoff, no sleeping on `Retry-After`, and no
option to turn retries on. Whether to repeat a call, when and how many times is yours to decide. A timeout, a `429`, a `5xx` or a lost connection
fails the call at once with an error (`TradersPostException`), and it holds what you need to decide (see [Errors](#errors)). A call you cancel through its `CancellationToken` throws an `OperationCanceledException` (a write that may have been sent: a `TradersPostCanceledException`). The timeout covers
the whole answer, headers and body.

Every write (`POST`, `PUT`, `PATCH`, `DELETE`) carries an `Idempotency-Key`: a random UUID for each call, or yours (`idempotencyKey:` on the call). The error of a
failed write names the key it was sent with (`error.IdempotencyKey`). To repeat a write, send it again with the **same** key: the API answers the first
result if the call was applied and applies it once if not, so nothing is done twice. A new key is a new call. The API keeps a key for 24 hours and answers a
repeated key with the first result and the header `Idempotent-Replayed: true`. One answer is not repeated in full: the new URL of a rotated
strategy webhook is a secret, so a repeated key of that call says the rotation was applied and leaves the URL out, and the SDK reports it as an
error with the code `secret_not_replayed`. Read the URL with the get-webhook call (`GET /v1/strategies/{id}/webhook`); do not
rotate again with a new key, which replaces the URL again. A call that failed before anything was applied does not use its key up. When
the answer says the key is kept (`Idempotency-Key-Kept: true`) the call may have been applied: the same key is refused with a `409`
`idempotency_in_progress` until the first call is settled, so read the state first. A missed order is better than a duplicate one.

```csharp
var key = "signal-4711";   // the same on every attempt of this order

try
{
    await client.Orders.CreateAsync(accountId, order, idempotencyKey: key);
}
catch (TradersPostRateLimitException ex)
{
    // 429: nothing was done. Wait what the API asks, then repeat with the same key.
    await Task.Delay(ex.RetryAfter ?? TimeSpan.FromSeconds(1));
    await client.Orders.CreateAsync(accountId, order, idempotencyKey: ex.IdempotencyKey);
}
catch (TradersPostConnectionException ex)
{
    // No answer: the order may exist. The same key makes the repeat safe.
    await client.Orders.CreateAsync(accountId, order, idempotencyKey: ex.IdempotencyKey);
}
```

`Retryable` is **advice only**, and the SDK never acts on it. It is true only where repeating the same call (a write: with the same idempotency key)
is safe:

- A read: after a `429`, `502`, `503` or `504`, and when no whole answer came (a timeout included).
- A write: only after a `429`, after a `503` that carries `Retry-After` and does not say `outcome_unknown` or `Idempotency-Key-Kept: true`, and after a
  connection that failed before the request was sent (host not found, connection refused).
- A write that reaches a broker (placing, modifying or cancelling an order, cancelling all orders, closing a position, closing all positions, and the
  previews of them): only after a `429` (the API's own rate limit, nothing reached the broker) or a connection that failed before the request was sent,
  never after a `503`.
- It is false for a write after a bare `502`, `503` or `504`, a timeout, a lost connection or a body that stalled (it may have been applied: read the
  state, then decide), and for every other `4xx`.

`OutcomeUnknown` is true only for a **write** that may have been applied, with no definitive answer. A problem body that says
`outcome_unknown: true`, or an answer with `Idempotency-Key-Kept: true`, marks a write unknown on **any** status, a `422` or a `500` included. It is also true for a write after a timeout, a lost connection or a
stalled body once the request was sent, a success answer that cannot be read, a `408`, or a bare `502`, `503` or `504` (a `503` without `Retry-After`); a `500` or any other `5xx` never counts on its own for a write that does not reach a broker. For a write
that reaches a broker (the list above) any `5xx` (`500`, `502`, `503` with or without `Retry-After`, `504`) and a `408` leave the outcome unknown,
whatever `Retry-After` or the body say: the API cannot tell whether the order reached the broker. A `5xx` whose
compressed body cannot be read leaves any write of unknown outcome, also with `Retry-After`: the unread body may have said so. It is never true for a read or a preview (a dry run
changes nothing), whatever the answer says, nor for a failure before the request was sent, nor for a `429` or another `4xx` whose body and headers do not say it
(one exception, below), and never together with the advice to retry. **When the
outcome is unknown the call may have been applied: read the state, or repeat it with the same idempotency key; never repeat it with a new key.**

The exception is a write answered `409` `idempotency_in_progress`, or a `409` whose body names no code: its outcome is unknown too, because the answer does not say whether the first
call was applied. That code comes when a key is used again while the first call is still running (also when the HTTP library underneath sent the same request
a second time over a connection that had died), or when the key was kept by a call that may have been applied. With `Retry-After` the first call is
still running: wait that long and send the same request with the same key. Without `Retry-After` the same key is not run again: read the state, and
only if the change did not happen send it with a new key.

> **Orders: pass a stable `idempotencyKey`.** A write without one gets a random key **per call**. If *your* code calls `CreateAsync` again after a
> timeout, a crash, a restart or a redelivered message, that is a new call with a new key, and the order is placed twice. For an order create, modify or
> close, pass a key you choose from what the call is for (a signal id, an id of your own), the same on every attempt: the API answers the repeat with the
> first answer. Set `TradersPostClientOptions.RequireIdempotencyKey = true` and a write without a key of yours is refused with a `TradersPostInvalidArgumentException` before
> anything is sent (a preview is exempt).

`OutcomeUnknown` is also true for a write whenever the API's problem says `outcome_unknown: true`, whatever the status, and it is never true for a
preview (a dry run), which changes nothing.
>
> One answer is not repeated: a rotated webhook address is a secret, so `RotateWebhookAsync` with a key the API has already answered throws a
> `TradersPostApiException` with the code `secret_not_replayed`. The rotation was applied: read the address with `GetWebhookAsync`, and do not rotate
> again with a new key, which replaces it again.
> The same error is thrown for any rotation answered without a usable address, whether or not it was a repeat.

A write that your own `HttpClient` or handler fails with any exception, a runtime one included, is a `TradersPostConnectionException` that is
`OutcomeUnknown` and carries the key of the call, without that exception as its inner one. A cancellation goes on as before.
For a call that answers a secret (a webhook address, a stream ticket), what your `OnResponse` callback throws after a write is named, not kept.
A `TokenProvider` that does not answer within the call's `Timeout` ends the call with a `TradersPostTimeoutException`: nothing was sent, so it is
safe to repeat. Callbacks that return nothing (`OnResponse`, `ConfigureWebSocket`, `AddTradersPost`) are synchronous: an `async` one is refused with
an `ArgumentException`.
After `access.changed` a stream subscription that names accounts goes on with those that are left (your own object is not changed), an account that
comes back must be subscribed again, and one with no account or source left is ended.
An `HttpClient` of your own must not retry by itself (a retry handler such as Polly, or the standard resilience handler of
`IHttpClientFactory`): what the SDK reports of a write is the last attempt. A write that client fails is of unknown outcome, also a refused connection: only
the SDK's own client calls a refused connection retryable.

## The HTTP answer

A call answers the model, not the HTTP response. To read how the API answered (the status, the headers such as the rate limit, the request id to quote when you ask for help, and whether a repeated write was answered from its saved result by its `Idempotency-Key`), call the `...WithResponseAsync` twin every method has:

```csharp
var created = await client.Orders.CreateWithResponseAsync(accountId, order);
Console.WriteLine($"{created.Status} {created.RequestId} {created.IdempotentReplayed}");
```

It answers `Data` (what the plain method answers), `Status`, `RequestId`, `IdempotentReplayed` (the write was answered from an earlier call with the same `Idempotency-Key`), `RateLimitRemaining` and `Header("name")`.

A call that fails gives you an error that carries the status, the headers and the request id (see Errors).

## Decimals

Money, quantities and prices are decimal strings on the wire and stay strings in every answer, so no digit is rounded or lost (`"190.45"`). The API takes a plain decimal in a request: digits, an optional minus sign and a fraction, no exponent. On an input you may set the string, or the `decimal` beside it: every amount (`Quantity`, `LimitPrice`, ...) of an input has a `QuantityDecimal`, `LimitPriceDecimal`, ... that writes the exact plain decimal string (never scientific notation, a negative zero as `0`) and, read, parses it.

Do not build an amount from a binary float: `0.1 + 0.2` is not `0.3`.

```csharp
var limitOrder = new CreateOrderInput(symbol: "AAPL", side: OrderSide.Buy, orderType: OrderType.Limit)
{
    QuantityDecimal = 10.5m,       // sent as "10.5"
    LimitPriceDecimal = 190.45m,   // sent as "190.45"
};
```

## Streaming

Streaming gives you real-time **quotes, orders and positions** over WebSockets, as typed messages. It speaks the protocol of the
[streaming guide](https://docs.traderspost.io/docs/developer-resources/public-api-streaming), and a stream only reads: it never places,
changes or cancels an order. Decimals are strings, as everywhere in the SDK.

The API has two endpoints, one for market data and one for trading, and the token needs the scope of each one you use:

| Endpoint | Carries | Scope |
|---|---|---|
| market | `quotes` | `stream:market` |
| trading | `orders` and `positions` | `stream:trading` |

A **session** (`POST /v1/streaming/sessions`) lists the endpoints your token may use with one single-use **ticket** for each, the
`accounts` it can carry (with the `channels` each may receive) and the `limits` of your plan. The SDK opens a session for every connection,
connects each socket with its ticket, subscribes, and opens only the sockets your subscriptions need: quotes use the market endpoint,
orders and positions the trading endpoint. A plan allows a few connections for each endpoint (the `limits` of the session say how many), and
a newer connection beyond that closes the oldest with `4409`.

`client.OpenStream(options)` streams over the platform `ClientWebSocket`: no extra package. It opens one socket per endpoint your subscriptions need: quotes use the market endpoint, and the loop just reads typed messages.

```csharp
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
```

Orders and positions arrive on the trading endpoint, a snapshot first and then each change as it happens (the token needs `stream:trading`):

```csharp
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
```

`ReadAllAsync` is an `IAsyncEnumerable<StreamMessage>`: the messages arrive in order and the sequence ends when the stream is disposed, when every endpoint has ended, or with a `TradersPostStreamException` (see the close codes below). Cancelling the token you pass ends your loop; dispose the stream to close the sockets. A message type or a field this version does not know is an `UnknownMessage` (or ignored), never an error; `Raw` on any message is the whole JSON. Types such as `OrderEvent` and `StreamState` are open: a value this version does not know is kept in `.Value` and `IsKnown` is false.

A message of a known type that cannot be read (an `order`, `position`, `snapshot` or `account.status` with no valid account: `connection_account_id`, `mode` and `broker_slug` are all required, or a frame that is not JSON) is delivered as an `UnknownMessage` whose `Problem` says why, never as a message with empty ids.

### Subscriptions

A subscription names what to watch:

- `quotes` take `symbols`, and optionally `minInterval`: at most one quote of a symbol in that many milliseconds (the latest one).
- `orders` and `positions` take the `accounts` to follow, and can be narrowed by asset class and, for orders, by event.
- `accounts` is `"all"` (the default, accounts added later included) or a list of connection account ids.
- `sources` are TradersPost's own market data feeds (`massive`, `traderspost`: the `hello` lists them) for `quotes`. They are not accounts,
  they need no account at all, and naming only `sources` leaves `accounts` out.

Every subscription is sent again after each reconnect, so you subscribe once. A subscription over the limits of your plan is refused.

The gateway limits how fast commands may arrive, so the SDK paces what it sends: more than 15 subscriptions take a moment to start (100
take about 11 seconds), and so they do again after a reconnect. Those already accepted deliver meanwhile.

`StreamSubscription.Quotes(symbols, minInterval: ...)` and `StreamSubscription.Trading(orders: true, positions: true)` build one, and `StreamOptions.Subscriptions` holds them. Change what you receive while it runs with `stream.ModifyAsync(quotes, addSymbols: new[] { "MSFT" })`, `stream.SubscribeAsync`, `stream.UnsubscribeAsync` and `stream.ResyncAsync` (after a gap in `Seq`).

### TradersPost Paper accounts

A TradersPost Paper account is an account like any other, and it **streams quotes only**: its `channels` are `["quotes"]`, there is no
orders or positions stream for it, and naming it for them is refused by the gateway with `insufficient_scope`. A token whose only streamable
account is a Paper account (with `stream:market`) therefore gets a **market-only session**: the market endpoint, no trading endpoint. Its
quotes arrive tagged with the Paper account's id, for `accounts` `"all"` or for its id. `sources` stay available to name TradersPost's own
feeds. For orders and positions, stream a broker account that carries them (a broker's own paper account works), or poll the REST API
for the Paper account.

A subscription to orders or positions on a session with no trading endpoint (the token lacks `stream:trading`, or none of its accounts
carries orders and positions) is never retried: the stream ends at once, without connecting, with an error that says the session has no
trading endpoint. A token with only `stream:trading` and no account that streams orders or positions has no session at all: the API
answers `422` `no_streamable_accounts`.

`StreamSubscription.Quotes(new[] { "AAPL" })` (accounts `all`) delivers quotes tagged with the Paper account, and `HelloMessage.Accounts` lists it with the `quotes` channel. `sources` name TradersPost's own feeds (the ids `HelloMessage.Sources` lists, such as `massive`); naming only `sources` leaves the accounts out:

```csharp
var paperQuotes = StreamSubscription.Quotes(new[] { "AAPL" });
var feedQuotes = StreamSubscription.Quotes(new[] { "AAPL" }, sources: new[] { "massive" });
```

A quote from an account carries `QuoteMessage.Source.Account`, a quote from a source carries `QuoteMessage.Source.SourceId` (and a null `Account`), and the state of a source is a `SourceStatusMessage`. A token with no connection at all also gets a market-only session. If you subscribe to orders or positions (`StreamSubscription.Trading`) and the session has no trading endpoint, the stream ends with a `TradersPostStreamException` whose `Reason` is `MissingScope` (when only `SubscribeAsync` on the open stream asked for that endpoint and something else is subscribed, it ends alone: a `ClosedMessage` whose `Error` is that exception, its subscriptions are dropped, and the rest of the stream goes on); a token with only `stream:trading` and nothing that streams orders or positions is refused with `Code` `no_streamable_accounts` (the API answered 422). Poll over REST for a Paper account's orders and positions.

### Staying connected

You read messages; the stream does the rest, for each socket on its own:

- **A new session for every connection**, because a ticket works once. It connects with the subprotocol `traderspost.v1` and the ticket,
  waits for `hello`, and subscribes. The market and the trading socket that connect together share one session request (it holds a ticket
  for each endpoint); a reconnect always opens a session of its own.
- **It notices a dead connection**: a `ping` every 20 seconds, and 60 seconds with nothing received end the socket and reconnect.
- **It renews the session** (about 15 minutes long) with `reauthorize` three minutes before it ends, using a new session's ticket, without
  dropping the socket. A renewal that fails is not asked again at once: the socket ends with its session and the reconnect opens the next.
- **It reconnects with a back-off**: before attempt `n` it waits `min(30 s, 1 s * 2^n)` plus up to a second of jitter, and starts again
  from the first wait only after a connection stayed up for 30 seconds. It never waits less than one second, even after a clean
  close, a `goodbye` of 0 ms or a `Retry-After` of 0, so a server that closes at once cannot make a tight loop. `goodbye.reconnect_after_ms`
  (with jitter) and the `Retry-After` of a refused session or handshake (seconds or a date, honored in full up to an hour) can only make the
  wait longer. Closing the stream ends a wait at once.
- **It tells you what it does**: every SDK reports a reconnect in its own messages, so a stream that cannot connect is never silent.

Delivery is at most once and there is no replay. After every reconnect the trading stream begins with new **snapshots** of orders and
positions: replace what you hold with a snapshot, do not merge it (a large state arrives in chunks that share a `seq`). Quotes have no
snapshots: the next quote replaces the last. Each order and position event carries a `seq` that rises by one for each account and stream,
so a `seq` that skips means you missed something: ask for new snapshots.

Each close is reported as a `ClosedMessage` (`Code`, `Reconnecting`, and `Error` when the session or the socket could not be opened: an untrusted certificate, a refused connection). The back-off is `BaseBackoff` (1 s, the least wait: a shorter one is a `TradersPostConfigurationException`), doubling up to `MaxBackoff`, starting over after a connection stayed up for `StableAfter`. One session request opens the tickets of both endpoints, so a connect (or a renewal) of the market and trading sockets together costs one request; a failed renewal waits before it is tried again, and a session whose end is missing or already past is not renewed. Pings, the silence check (`SilenceTimeout`) and the renewal each keep their own time, so an infinite `PingInterval` stops only the pings. After a gap in `Seq`, `ResyncAsync` asks for new snapshots.

### Close codes and refusals

| Close | Means | The stream |
|---|---|---|
| `4403` | access removed (a revoked token, a lost scope) | stops with an error, no retry |
| `4400` | protocol error | stops with an error, no retry |
| `4410` | idle: nothing subscribed, or no ping answered | reconnects while you have a subscription there; otherwise ends that endpoint (a new subscribe opens it again, unless it was the last one and the stream has ended) |
| `4409` | a newer connection of yours replaced this one | stops with an error (both endpoints, when one stream carries both), unless you ask to reconnect: two programs that share a token would otherwise replace each other for ever |
| any other (`1006`, `4401`, `4408`, `4429`, `4500`, `4503`, `4509`...) | the connection ended | reconnects with the back-off, new session |

A session the API refuses with any 4xx but 408 and 429 (a revoked token, a missing scope, streaming not enabled, no streamable account),
and a WebSocket handshake refused with such a 4xx, end the stream with that error: asking again gets the same answer. A 429, a 5xx, a
refused connection and a lost one are waited out and tried again. The one exception is a handshake refused with `401` (an expired or used
ticket): it gets one more try with a fresh session, a second `401` in a row ends the stream, and a connection that reached `hello` gives the
retry back.

A subscription the server refuses (an `error` in answer to a subscribe) ends the stream with that error when it leaves nothing to watch: no
accepted and no pending subscription. While another subscription is live, the refusal arrives as a message and the stream goes on. Either way the
error says which subscription was refused.

A stream ends with a `TradersPostStreamException` only when retrying cannot help. Branch on `Reason` or on `Code`, not on the message:

| `Reason` | `Code` | When | What to do |
|---|---|---|---|
| `SessionRefused` | the `code` of the API's problem: `no_streamable_accounts`, `streaming_not_available`, `insufficient_scope`... | the API refused the session (400, 401, 402, 403, 404, 422); `Status` and `RequestId` tell which | Fix the token, the plan or the account |
| `MissingScope` | `missing_scope` | the session has no endpoint for what you subscribed to (no market endpoint: the token lacks `stream:market`; no trading endpoint: it lacks `stream:trading` or none of its accounts carries orders and positions, as with TradersPost Paper) | Give the token the scope, connect a broker account that streams orders (a broker's own paper account works), or poll over REST. An endpoint only `SubscribeAsync` added ends alone while something else is subscribed |
| `AccessRemoved` | `access_removed` | the socket closed with 4403: the token was revoked or lost its scope | Make a new token |
| `ProtocolError` | `protocol_error` | the socket closed with 4400 | A bug in the client: report it |
| `Replaced` | `replaced` | the socket closed with 4409: a newer connection replaced this one, and `ReconnectWhenReplaced` is not set | Stop the other program, or leave the stream to it |
| `SubscriptionRefused` | the `code` of the gateway's error: `insufficient_scope`... | the server refused a subscription and no other one was accepted or waiting for its answer (`Subscription` says which). While another is live, it is only a `StreamErrorMessage`, whose `Subscription` names it | Change what you subscribe to |
| `HandshakeRefused` | `handshake_refused` | the gateway refused the WebSocket upgrade with an HTTP 4xx (`Status`) | Fix the cause (token, scope, address), then open a new stream |

`CloseCode` has the 4400, 4403 or 4409. A `TradersPostStreamException` is a `TradersPostException`, and its `Retryable` is `false` for all of them: everything that can pass is already retried by the stream, with a
back-off and jitter, for as long as it is open: a 429 or a 5xx when a session is opened (waiting its `Retry-After`; any other 4xx except 408 and 429 ends the stream at once, and so does a handshake the gateway refuses with an HTTP 4xx, except that a 401 gets one more try with a fresh session: a second 401 in a row ends it, and a connection that reached `hello` gives the next 401 its retry again), a connection that fails, and every close code
except 4403, 4400, 4410 (idle: the endpoint reconnects while it has a subscription, otherwise it ends, and a later `SubscribeAsync` opens it again unless the whole stream has ended, which `SubscribeAsync` refuses with a `TradersPostInvalidArgumentException`) and 4409 (replaced by a newer connection of the same credential: the stream ends
unless `ReconnectWhenReplaced` is set). So the exception is terminal for that stream, and an unattended program must **open a new stream**
after it (unless it was `Replaced`; for a `SessionRefused`, after the cause is fixed), for instance from a loop that waits between attempts:

```csharp
while (!cancellation.IsCancellationRequested)
{
    await using var stream = client.OpenStream(new StreamOptions { Subscriptions = { StreamSubscription.Trading() } });

    try
    {
        await foreach (var message in stream.ReadAllAsync(cancellation.Token))
        {
            Console.WriteLine(message.Type);
        }
    }
    catch (TradersPostStreamException error)
    {
        Console.WriteLine($"{error.Code}: {error.Message}");   // log it, page someone, fix the cause

        if (error.Reason == StreamEndReason.Replaced)
        {
            break;                                                // another program has the stream: do not take it back
        }
    }
    catch (OperationCanceledException)
    {
        break;
    }

    try
    {
        await Task.Delay(TimeSpan.FromMinutes(1), cancellation.Token);   // do not hammer an API that keeps refusing
    }
    catch (OperationCanceledException)
    {
        break;
    }
}
```

A stream does not outlive a fixed `Token`: once it expires, the next session is refused and the stream ends. Use a
[token provider](#keeping-the-access-token-fresh) for a stream that runs longer. A stream that has never connected ends with the
provider's error; once it has connected, a provider that fails at a reconnect or a renewal is asked again with the usual back-off.

### Slow readers

Quotes are conflated by design: you get the latest quote of a symbol, not every tick (ticks of one symbol within about 16 ms arrive as the
latest, and `minInterval` paces them further). Between the socket and your code there is a bounded queue of 1024 messages.
Orders, positions and snapshots are never dropped silently. A reader that stays far behind is handled by the server, which sends only the latest quote
of each symbol and, at a backlog of about 2 MiB, closes the socket with `4509`; the stream reconnects and the snapshots bring you up to date.

`QueueCapacity` is the length of the queue (1024 by default). When it is full the stream stops reading the socket (nothing is lost; the server closes a socket that stays behind and the stream reconnects). Set `Backpressure = StreamBackpressure.DropOldest` to drop the oldest waiting quote instead: nothing else is ever dropped, and with no quote waiting it stops reading as above.

### Closing

Close the stream when you are done: it closes the sockets, ends every wait and releases its tasks or threads. Closing it twice
is safe. The SDK never writes a ticket or a token to an error message, a message or a log.

Dispose the stream (`await using`) to close the sockets; cancelling the token you pass to `ReadAllAsync` ends your loop.

### The messages as C# objects

Each message of the trading endpoint that carries state, as the [stream reference](https://docs.traderspost.io/docs/developer-resources/public-api-reference/streaming) shows it on the
wire, is one type. The `Account` of a message is a `StreamAccountKey` (`ConnectionAccountId`, `Mode`, `BrokerSlug`, `PlatformBrokerSlug`).

```csharp
switch (message)
{
    case OrderMessage update:                                   // type "order": the order after a change
        Console.WriteLine(update.Event);                        // OrderEvent.Filled ("filled")
        Console.WriteLine(update.Seq);                          // 42
        Console.WriteLine(update.Account.ConnectionAccountId);  // "5d1a7c93-..."
        Console.WriteLine(update.Data.Status);                  // the Order model REST returns: OrderStatus.Filled
        Console.WriteLine(update.Data.FilledQuantity);          // "10" (a string, as in REST)
        Console.WriteLine(update.Fill?.GetProperty("price").GetString());   // "190.45"; null when the change filled nothing
        break;
    case PositionMessage change:                                // type "position": one position changed
        Console.WriteLine(change.Data.Symbol);                  // "AAPL"
        Console.WriteLine(change.Data.Side);                    // "long" ("short" has a negative Quantity)
        Console.WriteLine(change.Data.Quantity);                // "10"
        Console.WriteLine(change.Data.Closed);                  // false
        Console.WriteLine(change.Data.AverageEntryPrice);       // "190.45", or null
        break;
    case SnapshotMessage snapshot:                              // type "snapshot": the whole state of one stream of one account
        Console.WriteLine(snapshot.Stream);                     // "positions" or "orders"
        Console.WriteLine(snapshot.Reason);                     // SnapshotReason.Subscribe ("subscribe")
        Console.WriteLine($"{snapshot.Part} of {snapshot.Parts}");   // 1 of 1
        Console.WriteLine(snapshot.Positions.Count);            // the Position models of a positions snapshot (Orders is empty then)
        Console.WriteLine(snapshot.Orders.Count);               // the Order models of an orders snapshot
        break;
    case AccountStatusMessage status:                           // type "account.status": a broker's connection changed
        Console.WriteLine(status.Channel);                      // StreamChannel "orders"
        Console.WriteLine(status.State);                        // StreamState.Reconnecting ("reconnecting")
        Console.WriteLine(status.Reason);                       // StreamFailureReason "upstream", or null
        Console.WriteLine(status.Since);                        // 2026-01-02T15:04:02.100Z, or null
        break;
}
```

### Another host, and your own certificate authority

By default the stream connects to the address the API's session names. `StreamOptions.GatewayUri` makes it connect to another host
(a gateway behind your own proxy, a local or staging stack): its scheme (`wss` or `ws`; `https` and `http` mean the same), host and port
replace those of the session's address, and a path on it (`https://proxy.example/tp`) is kept in front of the session's own path, as the path of `BaseUrl` is for the REST calls (a slash at its end makes no double slash: the stream reaches `/tp/stream/market`). It is never read from the environment (a stray variable could send a ticket to another host): set the option yourself. An address with a query, fragment or credentials, or another scheme, throws a `TradersPostConfigurationException` when the stream is made. `StreamOptions.ConfigureWebSocket` sets up the `ClientWebSocketOptions` of every
connection: a proxy, client certificates, or a certificate check. To trust a certificate authority of your own for both transports, make
one callback with `TradersPostTls.TrustCertificateAuthority` (it accepts a chain that ends at the authority in the PEM file, and still refuses a wrong
host name or an expired certificate) and give it to the `HttpClient` of the client and to the stream:

```csharp
var trust = TradersPostTls.TrustCertificateAuthority("/etc/ssl/dev-ca.pem");

using var httpClient = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, SslOptions = { RemoteCertificateValidationCallback = trust } });
using var client = new TradersPostClient(new TradersPostClientOptions { BaseUrl = "https://api.dev.example.test", HttpClient = httpClient });

var options = new StreamOptions
{
    GatewayUri = new Uri("wss://stream.dev.example.test"),
    ConfigureWebSocket = socket => socket.RemoteCertificateValidationCallback = trust,
};
options.Subscriptions.Add(StreamSubscription.Quotes(new[] { "AAPL" }));

await using var stream = client.OpenStream(options);
```

### Tests

For tests, pass `StreamOptions.SocketFactory` (an `IStreamSocket`) and `StreamOptions.TimeProvider`: no network and no waiting.

## Testing your code

Code that uses the SDK is tested without a network, at one of two levels:

- **Put a double in place of the client**, or of the one group of calls your code uses, and the test decides what each call answers.
- **Keep the real client and replace its transport**: give the client an `HttpClient` with a stub `HttpMessageHandler` through `TradersPostClientOptions.HttpClient`. The SDK's own code (decoding, errors, `retryable`, `outcome_unknown`) then
  runs against the answers you script, and nothing leaves the process.

Whichever you use, a good test double never reaches the network (a test needs no real token: any non-empty string builds a client); answers the
calls the test scripted and fails on any other, so a test never reaches the network by accident; and can answer a call with a failure built the way the
SDK builds one (a status, a code, `retry after`, the `retryable` and `outcome_unknown` advice), so the code that handles a failure is tested too. The SDK never retries, so a scripted failure is one call: a test of your own retry counts the calls itself.

Depend on `ITradersPostClient` (and the resource interfaces it returns, such as `IStrategiesResource`) and give the code a double. This example uses
[NSubstitute](https://nsubstitute.github.io); any mocking library does.

```csharp
public class Portfolio
{
    private readonly ITradersPostClient client;

    public Portfolio(ITradersPostClient client) => this.client = client;

    public async Task<string> AccountNameAsync() => (await this.client.Account.GetAsync()).Name;
}
```

```csharp
var fake = Substitute.For<ITradersPostClient>();
var account = Substitute.For<IAccountResource>();
fake.Account.Returns(account);
account.GetAsync(Arg.Any<CancellationToken>()).Returns(new AccountDetails("1", "Test Account", AccountStatus.Paid, "UTC", true));

Assert.Equal("Test Account", await new Portfolio(fake).AccountNameAsync());
```

## Safe trading

- **Preview a write before you send it.** An operation that can be previewed has a `preview` twin that changes nothing and answers
  what the write would do (`PreviewCreateAsync` next to `CreateAsync`); see [Dry runs](#dry-runs).
- **Send your own idempotency key on every order you may repeat.** Every write carries an `Idempotency-Key`: a random one the client
  makes, or yours (`idempotencyKey: "signal-4711"`). The same key and the same request answer the first result and place nothing
  twice (the API keeps a key for 24 hours), so a program that restarts after an unknown outcome repeats the order with the key it
  used. A new call with a new key is a new order.
- **Decimal amounts (quantities, prices) are strings**, so nothing is rounded on the way; see [Decimals](#decimals).
- **Errors are `application/problem+json`** (RFC 9457) with a stable `code` (`error.Code`): switch on it, never on
  the message.
- **Do not log webhook URLs or stream tickets.** The object you ask for holds the real value, and what your program logs is up to
  it. Anyone with a webhook URL can send signals to the strategy.
- **The SDK never retries a call.** It sends each call once; the `retryable` and `outcome_unknown` flags of an error are advice for you to act
  on, spelled as the language does (see [Retries and idempotency](#retries-and-idempotency)).

## Versioning

The SDK follows [semantic versioning](https://semver.org): a patch release never changes the API. While it is in preview (`0.x`) a
minor version may change the API, so pin the minor version you use; every release is listed in the releases of the repository.

The API it talks to is versioned in the path (`/v1`), and a new version of this SDK never changes what `/v1` does. `/v1` changes only
in ways that keep working code working: a new member in an answer and a new value of an enumeration are not breaking changes, so the SDK
reads them instead of failing.

The enums are open: a value the API adds later is kept as it was sent (`IsKnown` is false) and written back unchanged.

`TradersPostClient.Version` is the version of the package.

## Documentation

- [API reference and guides](https://docs.traderspost.io)
- [The `tp` command line](https://github.com/TradersPost/traderspost-cli), for the same API from a terminal

## Licence

Licensed under the [Apache License 2.0](LICENSE).

## About this repository

Most of it is generated by a pinned OpenAPI Generator from the API description and is rewritten on every sync: do not edit
generated files by hand, because a sync replaces them. It is kept in step with the API by pull requests from the TradersPost
team. Report a problem with this SDK by [opening an issue](../../issues); for the API or your account, contact TradersPost support. Security problems: see [SECURITY.md](SECURITY.md).
