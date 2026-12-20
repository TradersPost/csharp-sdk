# TradersPost C# SDK

The C# client for the [TradersPost API](https://docs.traderspost.io). Use it to
read and change your account, strategies, subscriptions, orders and positions from C# code.

| | |
|---|---|
| Package | NuGet package `TradersPost` (assembly and root namespace `TradersPost`) |
| Requires | .NET 8 or newer |
| API | `https://api.traderspost.io`, version 1 (`/v1`) |
| Status | **Preview.** Not published to NuGet yet. |

> **Streaming needs a broker account that can stream.** A TradersPost Paper account cannot be streamed (poll its orders and positions, or stream a broker's own paper account). A stream whose token reaches no streamable account ends at once with a `TradersPostStreamException` whose `Code` is `no_streamable_accounts` (the API answered 422). See [Streaming](#streaming).

## Install

The package is not on NuGet yet, so pack it once from the repository and use the folder as a package source. Then add it like any other package:

```bash
git clone https://github.com/TradersPost/traderspost-dotnet.git
dotnet pack traderspost-dotnet/src/TradersPost -c Release -o "$PWD/feed"
dotnet nuget add source "$PWD/feed" --name traderspost-local
dotnet add package TradersPost
```

Once the package is published, the last line is all you need. Requires .NET 8 or later. The models are in the `TradersPost.Model` namespace (`using TradersPost.Model;`); the client and its exceptions are in `TradersPost`, and the stream is in `TradersPost.Streaming`.

## Authentication

Every call sends `Authorization: Bearer <token>`. A token is one of:

- a **personal API token**, made in your account settings, for your own account;
- an **OAuth access token**, which a trader's approval gives your app, for the accounts that approved it.

A token acts for one account and carries the scopes it was given. Live trading needs `write:trading:live`; the default scopes
cover reading, configuration and paper trading. Keep tokens out of source control: read them from the environment.

## Quick start

```csharp
using TradersPost;

// The token is read from the TRADERSPOST_TOKEN environment variable.
using var client = new TradersPostClient();

var strategies = await client.Strategies.ListAsync(owned: true);

foreach (var strategy in strategies.Data)
{
    Console.WriteLine(strategy.Name);
}
```

The operations are grouped like the API itself, one property per group (`Account`, `Brokers`, `ConnectionAccounts`, `Connections`,
`Options`, `Orders`, `Positions`, `Quotes`, `Signals`, `Strategies`, `Streaming`, `Subscriptions`, `Tickers` and `Trades`), and each
method has the name the `tp` command line gives the operation plus `Async`. Every method is asynchronous and takes a
`CancellationToken` last. Optional parameters are named and default to nothing:

```csharp
var account = await client.Account.GetAsync();                           // the account of the token
var strategies = await client.Strategies.ListAsync(owned: true);
var enabled = await client.Strategies.EnableAsync(strategyId);           // what was written
var order = await client.Orders.CreateAsync(accountId, new CreateOrderInput(symbol: "AAPL", side: OrderSide.Buy, orderType: OrderTypeValue.Market) { Quantity = "10" }, idempotencyKey: "signal-4711");
```

Decimal amounts (quantities, prices) are strings in the models, so nothing is rounded on the way. The order above passes a stable `idempotencyKey`: read [Retries and idempotency](#retries-and-idempotency) before you place orders from code that may run a call twice.

### Models

- **Ids are strings**, in the models and in the parameters (`client.Strategies.GetAsync(strategy.Id)`). A method refuses a value that is not an
  id with an `ArgumentException` that names the parameter.
- **Optional means omitted.** A property you do not set is not sent: `new UpdateStrategyInput { Name = "x" }` sends `{"name":"x"}` and changes
  nothing else. Optional booleans and numbers are nullable (`bool?`), so `false` (send false) differs from `null` (leave it).
- **Required means required.** A value the API needs is a constructor parameter (`new CreateStrategyInput(name: "Momentum")`), so a missing
  one does not compile; every optional value is a property. The models you read are never strict: a property the API left out (`fields=id,name`) is `null`.
- **Enums are open.** `OrderSide.Buy` is a value like an enum member, but a value the API adds later is kept as it was sent
  (`value.Value`, `value.IsKnown` is false) and never fails a call. Compare with `==`. A value the API writes in capitals (an exchange
  or a currency code: `Exchange.NASDAQ`) is a code and keeps its capitals; every other value is `PascalCase` of the wire value.
- **Clearing a field.** A nullable optional property is sent when you assign it, `null` included: `new UpdateStrategyInput { StrikeCount = null }`
  sends `"strike_count": null` and clears it, while a property you never assign is left out.
- **Lists and times.** `symbols` and `assetClasses` take a sequence (`symbols: new[] { "AAPL", "MSFT" }`, sent as `AAPL,MSFT`); `start` and `end`
  take a `DateTimeOffset` (a `DateTime` converts implicitly), sent as RFC 3339.
- **Orders and the other inputs are built by name.** A constructor takes only the values the API requires, and every optional value is a
  property, set with an object initializer: `new CreateOrderInput(symbol: "AAPL", side: OrderSide.Buy, orderType: OrderTypeValue.Limit) { Quantity = "10", LimitPrice = "189.50" }`.
  A quantity cannot land in the price, because nothing is positional beyond the required values.
- **The order status is an open enum too.** `order.Status` is an `OrderStatus`: `OrderStatus.Filled`, `PartiallyFilled`, `Canceled`, `Rejected`,
  `Expired`, `New`, `PendingNew`, `PendingCancel`, `PendingReplace`, `Replaced`, `Failed`, `Draft` (an order a preview planned) and the other
  statuses brokers report (`OrderStatus.Open`, `Accepted`, `Submitted`, `Stopped`, `DoneForDay`...). A broker may report one that is not listed: it is kept as
  it was sent (`order.Status.Value`, `IsKnown` is false), and you should treat it as still working. `order.Status == OrderStatus.Filled` compares.
- **System.Text.Json and Newtonsoft.Json write the same JSON.** Every model carries a `System.Text.Json` converter that uses the code the SDK itself
  uses on the wire, so returning a model from an ASP.NET Core minimal API or controller (`return Results.Ok(order)`) writes the same names
  (`connection_account_id`), the same omitted and null fields and the same enum text as `order.ToJson()`, whatever `JsonSerializerOptions`, naming
  policy or source-generated context the application sets. Reading a model with either serializer gives the same values. A test in the package
  serializes models with both and compares the JSON. The package depends on `Newtonsoft.Json` (the models and the wire format are built on it) and
  on `Microsoft.Extensions.DependencyInjection.Abstractions` (for `AddTradersPost`); it has no other dependency.
- `model.ToString()` is the compact JSON of the model and `model.ToJson()` the indented one.

### Response details

Every method has a `...WithResponseAsync` twin that also gives the status and the headers: `var created = await client.Orders.CreateWithResponseAsync(...)`;
then `created.Data`, `created.Status`, `created.RequestId`, `created.IdempotentReplayed` (the write was answered from an earlier call with the
same `Idempotency-Key`), `created.RateLimitRemaining` and `created.Header("name")`. `TradersPostClient.Version` is the version of the SDK.

## Configuration

`new TradersPostClient()` reads the token from `TRADERSPOST_TOKEN`; `new TradersPostClient(token)` takes it; a
`TradersPostClientOptions` sets everything. A client without a token cannot be made: the constructor throws an `ArgumentException`
(it never sends an empty bearer).

```csharp
using var client = new TradersPostClient(new TradersPostClientOptions
{
    Token = "...",                               // default: the TRADERSPOST_TOKEN environment variable
    BaseUrl = "https://api.traderspost.io",      // default: the TRADERSPOST_BASE_URL environment variable, else this
    Timeout = TimeSpan.FromSeconds(30),          // per attempt; default 30 seconds
    MaxRetries = 2,                              // default 2; 0 sends every call once
    HttpClient = httpClient,                     // your own HttpClient (proxy, handler, logging, tests); default: the client makes one
    UserAgentSuffix = "my-bot/1.0",              // appended to traderspost-dotnet/<version>
    RequireIdempotencyKey = false,               // true: a write without an idempotencyKey is refused (see Retries and idempotency)
});
```

`TRADERSPOST_BASE_URL` points a program at another API (staging, a local server, a mock) without changing it: set it in the shell that runs
your tests and no client reaches production by accident. Without it, and without `BaseUrl`, the client talks to the production API.

The client is safe to share between threads and tasks: make one and keep it. It is `IDisposable`: it disposes the `HttpClient` it
made, never one you gave it.

With dependency injection, `AddTradersPost` registers one `ITradersPostClient` for the application (the token is read from
`TRADERSPOST_TOKEN` unless you set it), and a client made from `IHttpClientFactory` goes in through `HttpClient`:

```csharp
using Microsoft.Extensions.DependencyInjection;

services.AddTradersPost((provider, options) =>
{
    options.HttpClient = provider.GetRequiredService<IHttpClientFactory>().CreateClient("traderspost");
});
```

## Pagination

A list method answers one page: `Data` holds the items and `Pagination.NextCursor` the cursor of the next page. To walk every
page without handling cursors, call the `ListAllAsync` form of a list method: it returns an `IAsyncEnumerable<T>` that requests
a page only when the loop reaches it, so you can stop early:

```csharp
await foreach (var strategy in client.Strategies.ListAllAsync(owned: true, limit: 100))
{
    Console.WriteLine(strategy.Name);
}
```

## Streaming

`client.OpenStream(options)` streams quotes (the market endpoint) and orders and positions (the trading endpoint) over WebSockets, with
the platform `ClientWebSocket`: no extra package. It opens one socket per endpoint your subscriptions need, subscribes, and keeps
them alive: a new session for every connection, a ping every 20 seconds, a reconnect after 60 seconds of silence, `reauthorize` before
the session ends, and a back-off with jitter between attempts (it honours `goodbye.reconnect_after_ms`). Subscriptions are sent again
after every reconnect, and a reconnect brings fresh snapshots.

The token needs the `stream:market` scope for quotes and `stream:trading` for orders and positions, and the account must be one that can
be streamed: a TradersPost Paper account cannot (poll it, or stream a broker's own paper account), and a token that reaches no streamable
account ends the stream with `Code` `no_streamable_accounts`.

```csharp
using TradersPost;
using TradersPost.Streaming;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, args) => { args.Cancel = true; cancellation.Cancel(); };

using var client = new TradersPostClient();   // the token comes from TRADERSPOST_TOKEN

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
            case OrderMessage update:
                Console.WriteLine($"order {update.Data.Id} {update.Event}");
                break;
            case SnapshotMessage snapshot:
                Console.WriteLine($"{snapshot.Stream}: {snapshot.Orders.Count + snapshot.Positions.Count} items ({snapshot.Reason})");
                break;
            case ClosedMessage closed:
                Console.WriteLine($"socket closed with {closed.Code}, reconnecting: {closed.Reconnecting}");
                break;
            case UnknownMessage unknown:
                Console.WriteLine($"not understood: {unknown.Type} {unknown.Problem}");
                break;
        }
    }
}
catch (OperationCanceledException)
{
}
catch (TradersPostStreamException error)
{
    Console.WriteLine($"the stream ended: {error.Reason} {error.Code} (retryable: {error.Retryable})");
}
```

`ReadAllAsync` is an `IAsyncEnumerable<StreamMessage>`: the messages arrive in order and the sequence ends when the stream is
disposed, when every endpoint has ended, or with a `TradersPostStreamException` (below). Cancelling the token you pass ends your loop;
dispose the stream to close the sockets. A message type or a field this version does not know is an `UnknownMessage` (or ignored), never
an error; `Raw` on any message is the whole JSON. Decimals stay strings, as in REST.

A message of a known type that cannot be read (an `order`, `position`, `snapshot` or `account.status` with no valid account:
`connection_account_id`, `mode` and `broker_slug` are all required, or a frame that is not JSON) is delivered as an `UnknownMessage` whose
`Problem` says why, never as a message with empty ids.

### The messages as C# objects

Each message of the trading endpoint that carries state, as the [stream reference](https://docs.traderspost.io) (Streaming) shows it on the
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

### When the stream ends

A stream ends with a `TradersPostStreamException` only when retrying cannot help. Branch on `Reason` or on `Code`, not on the message:

| `Reason` | `Code` | When | What to do |
|---|---|---|---|
| `SessionRefused` | the `code` of the API's problem: `no_streamable_accounts`, `streaming_not_available`, `insufficient_scope`... | the API refused the session (400, 401, 402, 403, 404, 422); `Status` and `RequestId` tell which | Fix the token, the plan or the account |
| `MissingScope` | `missing_scope` | the session has no endpoint for the token | Give the token `stream:market` or `stream:trading` |
| `AccessRemoved` | `access_removed` | the socket closed with 4403: the token was revoked or lost its scope | Make a new token |
| `ProtocolError` | `protocol_error` | the socket closed with 4400 | A bug in the client: report it |

`CloseCode` has the 4403 or 4400. `Retryable` is `false` for all of them: everything that can pass is already retried by the stream, with a
back-off and jitter, for as long as it is open: a 429 or a 5xx when a session is opened, a connection that fails, and every close code
except 4403, 4400, 4410 (idle: that endpoint ends) and 4409 (replaced by a newer connection of the same credential: that endpoint ends
unless `ReconnectWhenReplaced` is set). So the exception is terminal for that stream, and an unattended program must **open a new stream**
after it (and, for a `SessionRefused`, after the cause is fixed), for instance from a loop that waits between attempts:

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
    }
    catch (OperationCanceledException)
    {
        break;
    }

    await Task.Delay(TimeSpan.FromMinutes(1), cancellation.Token);   // do not hammer an API that keeps refusing
}
```

### Another host, and your own certificate authority

By default the stream connects to the address the API's session names. `StreamOptions.GatewayUri` makes it connect to another host
(a gateway behind your own proxy, a local or staging stack): its scheme (`wss` or `ws`; `https` and `http` mean the same), host and port
replace those of the session's address, and the path stays. Without the option, the `TRADERSPOST_GATEWAY_URL` environment variable is used (the option wins). Only a scheme, host and port are accepted: an address with a path, query, fragment or credentials, or another scheme, throws an `ArgumentException` when the stream is made. `StreamOptions.ConfigureWebSocket` sets up the `ClientWebSocketOptions` of every
connection: a proxy, client certificates, or a certificate check. To trust a certificate authority of your own for both transports, make
one callback with `TradersPostTls.TrustCertificateAuthority` (it accepts a chain that ends at the authority in the PEM file, and still refuses a wrong
host name or an expired certificate) and give it to the `HttpClient` of the client and to the stream:

```csharp
var trust = TradersPostTls.TrustCertificateAuthority("/etc/ssl/dev-ca.pem");

using var httpClient = new HttpClient(new SocketsHttpHandler { SslOptions = { RemoteCertificateValidationCallback = trust } });
using var client = new TradersPostClient(new TradersPostClientOptions { BaseUrl = "https://api.dev.example.test", HttpClient = httpClient });

var options = new StreamOptions
{
    GatewayUri = new Uri("wss://stream.dev.example.test"),
    ConfigureWebSocket = socket => socket.RemoteCertificateValidationCallback = trust,
};
options.Subscriptions.Add(StreamSubscription.Quotes(new[] { "AAPL" }));

await using var stream = client.OpenStream(options);
```

Close codes: `4403` (access removed) and `4400` (a protocol error) end the stream with a `TradersPostStreamException`; `4410`
(idle) ends that endpoint; `4409` (a newer connection of the same credential replaced this one) ends that endpoint unless you set
`ReconnectWhenReplaced`; every other close, including `4401`, `4408`, `4429`, `4500`, `4503` and `4509`, reconnects. Each close is a
`ClosedMessage` with the code and whether the stream will reconnect. At most two connections per endpoint can be open for one
credential.

Change what you receive while it runs with `stream.ModifyAsync(quotes, addSymbols: new[] { "MSFT" })`, `stream.SubscribeAsync`,
`stream.UnsubscribeAsync` and `stream.ResyncAsync` (after a gap in `Seq`). If the reader is slower than the server, the stream stops
reading the socket once `QueueCapacity` messages wait (nothing is lost; the server closes a socket that stays behind and the stream
reconnects); set `Backpressure = StreamBackpressure.DropOldest` to drop the oldest message instead. Types such as `OrderEvent` and
`StreamState` are open: a value this version does not know is kept in `.Value` and `IsKnown` is false.

For tests, pass `StreamOptions.SocketFactory` (an `IStreamSocket`) and `StreamOptions.TimeProvider`: no network and no waiting.
The stream never writes a ticket or a token to a log or an exception message.

## Dry runs

Operations that change something can be previewed first. Each has two methods: `EnableAsync` does it and answers what was
written, `PreviewEnableAsync` changes nothing and answers what would happen:

```csharp
var preview = await client.Orders.PreviewCreateAsync(accountId, order);   // nothing is sent to the broker
var created = await client.Orders.CreateAsync(accountId, order, idempotencyKey: "signal-4711");   // the order
```

## Errors

Every call that does not succeed throws a `TradersPostException`, whatever the reason. Its members: `Status` (the HTTP status, 0 when
there was no answer), `Code` (the stable `code` of the problem: `not_found`, `validation_failed`, `rate_limited`...), `Message` (the
`detail` of the problem, never the body or the headers), `Problem` (the parsed `application/problem+json`), `RequestId` (give it to
support), `RetryAfter`, `Headers`, `Retryable` and, for a write, `IdempotencyKey` (see below). A subclass names the kind:

| Exception | When |
|---|---|
| `TradersPostBadRequestException` | 400: a cursor that is not one (`invalid_cursor`), a body that is not JSON |
| `TradersPostAuthenticationException` | 401: the token is missing, wrong or expired |
| `TradersPostPermissionException` | 403: the token lacks a scope; 402: the plan does not include the API |
| `TradersPostNotFoundException` | 404 |
| `TradersPostConflictException` | 409 |
| `TradersPostValidationException` | 422; `Errors` lists each `Field` and `Message` |
| `TradersPostRateLimitException` | 429; `RetryAfter` is how long to wait |
| `TradersPostServerException` | 5xx |
| `TradersPostConnectionException` | no answer; `TradersPostTimeoutException` when it took longer than `Timeout` |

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
catch (TradersPostException error)
{
    Console.WriteLine($"{error.Status} {error.Code} {error.Message} (request {error.RequestId})");
}
```

Cancelling a call through its `CancellationToken` throws an `OperationCanceledException`, as usual.

## Retries and idempotency

> **Orders: pass a stable `idempotencyKey`.** A write without one gets a random key **per call**. The client's own retries share it, but if *your* code
> calls `CreateAsync` again after a timeout, a crash, a restart or a redelivered message, that is a new call with a new key, and the order is
> placed twice. For an order create, modify or close, pass a key you choose from what the call is for (a signal id, an id of your own), the
> same on every attempt, and the API answers the repeat with the first answer. A failure that carries no answer (a timeout, a broken connection, a bare
> 502 or 504) tells you the key it used in `error.IdempotencyKey`: send the call again with `idempotencyKey: error.IdempotencyKey`, or read the state first.
> Set `TradersPostClientOptions.RequireIdempotencyKey = true` and a write without a key of yours is refused with an `ArgumentException` before
> anything is sent (a preview is exempt), so a program that retries cannot forget it.

```csharp
var key = "signal-4711";   // the same on every attempt of this order

try
{
    await client.Orders.CreateAsync(accountId, order, idempotencyKey: key);
}
catch (TradersPostConnectionException error)
{
    // No answer: the order may exist. The same key makes the repeat safe.
    await client.Orders.CreateAsync(accountId, order, idempotencyKey: error.IdempotencyKey);
}
```

Every write (POST, PUT, PATCH, DELETE) is sent with an `Idempotency-Key`: a random UUID for the call, or the key you pass as
`idempotencyKey`. All the attempts of one call carry the same key. A missed order is better than a duplicate one, so a write is sent again
(up to `MaxRetries` times) only when it cannot have been executed, or the API says to:

- after a 429;
- after a 503 that carries `Retry-After`, unless its body says `outcome_unknown: true` or it has the header `Idempotency-Key-Kept: true`;
- after a connection failure before the request was sent (connection refused, unknown host, TLS or proxy failure).

A write is never sent again after a bare 502, a 503 without `Retry-After`, a 504, a timeout or a connection that broke while waiting for the
answer: it may have run. That surfaces as a `TradersPostServerException` or `TradersPostConnectionException`; read the state before you
send it again, or send it again with the same key you used (the API answers a repeated key from the first call).
Calls that reach the broker (placing an order, changing an order, closing a position, closing all positions, and their previews) are stricter
still: they are sent again only after a 429 (the rate limit of the API, so nothing reached the broker; with the same key) or a connection failure
before the request was sent. Never after a 502, 503 (even with `Retry-After`), 504, a timeout, a connection lost after sending, or `outcome_unknown`.
Reads (GET, HEAD) are sent again after 429, 502, 503, 504 and any connection failure. The wait is what `Retry-After` says (at most 30 s),
else an exponential backoff with jitter (0.5 s, 1 s, 2 s... up to 8 s). Other 4xx answers are never retried.

## Testing your code

Depend on `ITradersPostClient` (and the resource interfaces it returns, such as `IStrategiesResource`) and give the code a double: no
network is involved. This example uses [NSubstitute](https://nsubstitute.github.io); any mocking library does.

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

To test the client itself, give it an `HttpClient` with a stub `HttpMessageHandler` through `TradersPostClientOptions.HttpClient`.

## Versioning

The package follows [semantic versioning](https://semver.org). Until 1.0 a minor version may change the API of the package; the
version of the API itself is in the path (`/v1`).

## Requirements

.NET 8 or newer.

## Documentation

- [API reference and guides](https://docs.traderspost.io)
- [The `tp` command line](https://github.com/TradersPost/traderspost-cli), for the same API from a terminal

## Licence

Licensed under the [Apache License 2.0](LICENSE).

## About this repository

Most of it is generated by a pinned OpenAPI Generator from the API description and is rewritten on every sync: do not edit
generated files by hand, because a sync replaces them. It is kept in step with the API by pull requests from the TradersPost
team. Report a problem with this SDK by [opening an issue](../../issues); for the API or your account, contact TradersPost support. Security problems: see [SECURITY.md](SECURITY.md).
