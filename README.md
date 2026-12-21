# TradersPost C# SDK

The C# client for the [TradersPost API](https://docs.traderspost.io). Use it to
read and change your account, strategies, subscriptions, orders and positions from C# code.

| | |
|---|---|
| Package | NuGet package `TradersPost` (assembly and root namespace `TradersPost`) |
| Requires | .NET 8 or newer; built and tested on .NET 8, 9 and 10 |
| API | `https://api.traderspost.io`, version 1 (`/v1`) |
| Status | **Preview.** Not published to NuGet yet. |

> **A TradersPost Paper account streams quotes, not orders or positions.** Paper is an account like any other for quotes: a token with only a Paper account gets a market-only session, and `accounts: all` (the default) delivers its quotes tagged with the Paper account. Orders and positions need a broker account that can stream (a broker's own paper account works), or REST polling. A subscription to orders or positions on a session with no trading endpoint ends the stream with a `TradersPostStreamException` (`Reason` `MissingScope`), and a token with only `stream:trading` and nothing that streams orders or positions is refused with `Code` `no_streamable_accounts` (the API answered 422). See [Streaming](#streaming).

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
var order = await client.Orders.CreateAsync(accountId, new CreateOrderInput(symbol: "AAPL", side: OrderSide.Buy, orderType: OrderType.Market) { Quantity = "10" }, idempotencyKey: "signal-4711");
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
  property, set with an object initializer: `new CreateOrderInput(symbol: "AAPL", side: OrderSide.Buy, orderType: OrderType.Limit) { Quantity = "10", LimitPrice = "189.50" }`.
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

### Ids and per-call options

An id in a model is a string (broker order ids are not UUIDs), and a method that takes the id of a record takes a `string` or a `Guid` (written lowercase, hyphenated):
pass `strategy.Id` back as it is, or a `Guid` of your own. The last argument of every method, after the `CancellationToken`, is a `TradersPostRequestOptions` that overrides one call;
cancellation stays the `CancellationToken`. There is no retry option: the SDK never retries.

```csharp
var strategy = await client.Strategies.GetAsync(strategyId);                     // a string
var again = await client.Strategies.GetAsync(Guid.Parse(strategyId));         // a Guid

var created = await client.Orders.CreateAsync(accountId, order, options: new TradersPostRequestOptions
{
    Timeout = TimeSpan.FromSeconds(5),                                       // this call only, headers and body
    IdempotencyKey = "signal-4711",                                          // the same as the idempotencyKey argument
    Headers = { ["X-Trace"] = "abc" },                                       // extra request headers
    OnResponse = info => Console.WriteLine($"{info.Status} {info.RequestId}"), // the final response, success or failure
});
```

`Authorization`, `Content-Type`, `Accept`, `User-Agent` and `Idempotency-Key` are the SDK's: a header with one of those names, a key on a read, or a key that differs from the `idempotencyKey` argument is an `ArgumentException`.

### Decimal amounts

Amounts in answers are strings, so no digit is lost (`order.LimitPrice` is `"190.45"`). On an input you may set the string, or the `decimal` beside it: every amount
`Quantity`, `LimitPrice`... of an input has a `QuantityDecimal`, `LimitPriceDecimal`... that writes the exact plain decimal string (never scientific notation, a
negative zero as `0`) and, read, parses it. Do not build an amount from a `double`: `0.1 + 0.2` is not `0.3`.

```csharp
var limitOrder = new CreateOrderInput(symbol: "AAPL", side: OrderSide.Buy, orderType: OrderType.Limit)
{
    QuantityDecimal = 10.5m,       // sent as "10.5"
    LimitPriceDecimal = 190.45m,   // sent as "190.45"
};
```

An enum value that this version of the SDK does not know (the API adds one) does not fail the call: the enum keeps the raw value in `.Value` (`IsKnown` is false) and
writes it back unchanged.

## Configuration

`new TradersPostClient()` reads the token from `TRADERSPOST_TOKEN`; `new TradersPostClient(token)` takes it; a
`TradersPostClientOptions` sets everything. A client without a token cannot be made: the constructor throws an `ArgumentException`
(it never sends an empty bearer).

```csharp
using var client = new TradersPostClient(new TradersPostClientOptions
{
    Token = "...",                               // default: the TRADERSPOST_TOKEN environment variable
    BaseUrl = "https://api.traderspost.io",      // default: this; never read from the environment
    Timeout = TimeSpan.FromSeconds(30),          // per attempt, headers and body; default 30 seconds
    HttpClient = httpClient,                     // your own HttpClient (proxy, handler, logging, tests); default: the client makes one
    UserAgentSuffix = "my-bot/1.0",              // appended to traderspost-dotnet/<version>
    RequireIdempotencyKey = false,               // true: a write without an idempotencyKey is refused (see Retries and idempotency)
});
```

Only `TRADERSPOST_TOKEN` is read from the environment, and only the token: the plain constructors never read an address (see *Another environment* below for `FromEnvironment()`).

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

### Another environment (development and testing)

Your application talks to the production API with no configuration. The SDK never reads an address from the environment on its own (a stray variable could send your token to another server): to reach a development or staging stack you choose one of three explicit ways.

1. **Options**: `BaseUrl` for the API and `GatewayUrl` for the stream gateway (the address the streaming session names is the default).
2. **`TradersPostClient.FromEnvironment()`**, which reads `TRADERSPOST_TOKEN`, `TRADERSPOST_BASE_URL` and `TRADERSPOST_GATEWAY_URL` when you call it, and nothing else. An option you pass to it wins over the variable, and an empty variable counts as unset. It is for development, tests and the CI of your own app: a customer-facing app uses the plain constructor, which reads only the token.
3. **Your own certificate authority**, for a stack whose certificates it signed: `CaCertificateFile` is the path of a PEM file, trusted by the REST calls **and** the stream sockets of that client (a certificate it signed is accepted; a wrong host name, an expired certificate or another authority is still refused). It cannot be combined with an `HttpClient` of your own: then set `TradersPostTls.TrustCertificateAuthority(path)` on the handler yourself (see Streaming).

```csharp
// 1. Options
using var staging = new TradersPostClient(new TradersPostClientOptions
{
    BaseUrl = "https://api.staging.example.test",
    GatewayUrl = "wss://stream.staging.example.test",
    CaCertificateFile = "/etc/ssl/dev-ca.pem",      // the REST client and the stream sockets trust this authority
});

// 2. The environment, only because you asked for it
using var fromEnvironment = TradersPostClient.FromEnvironment();
```

## Pagination

A list method answers one page: `Data` holds the items and `Pagination.NextCursor` the cursor of the next page. To walk every
page without handling cursors, call the `ListAllAsync` form of a list method: it returns an `IAsyncEnumerable<T>` that requests
a page only when the loop reaches it (nothing is prefetched, and the walk ends if a page repeats its cursor), so you can stop early. It is a loop for you to run, not a way to download everything at once: stop when you have what you need.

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
the session ends, and a back-off between attempts (never shorter than `BaseBackoff`, 1 s, even after a clean close or a `reconnect_after_ms` of 0; it doubles up to `MaxBackoff` with jitter, starts over only after a connection stayed up for `StableAfter`, and honours `goodbye.reconnect_after_ms` and `Retry-After`). Subscriptions are sent again
after every reconnect, and a reconnect brings fresh snapshots.

The token needs the `stream:market` scope for quotes and `stream:trading` for orders and positions. A TradersPost Paper account is an account
like any other for quotes, but it carries only the `quotes` channel: orders and positions need a broker account that can be streamed (a
broker's own paper account works), or REST polling.

A token with only a Paper account (or no connection at all) gets a session with only a market endpoint, and the stream runs on it:
`StreamSubscription.Quotes(new[] { "AAPL" })` (accounts `all`) delivers quotes tagged with the Paper account, and `HelloMessage.Accounts`
lists it with the `quotes` channel. `sources` remain available to name TradersPost's own feeds (the ids the `hello` lists in
`HelloMessage.Sources`, such as `massive`); naming only `sources` leaves the accounts out:

```csharp
var paperQuotes = StreamSubscription.Quotes(new[] { "AAPL" });
var feedQuotes = StreamSubscription.Quotes(new[] { "AAPL" }, sources: new[] { "massive" });
```

A quote from an account carries `QuoteMessage.Source.Account`, a quote from a source carries `QuoteMessage.Source.SourceId` (and a null
`Account`), and the state of a source is a `SourceStatusMessage`. If you subscribe to orders or positions (`StreamSubscription.Trading`)
and the session has no trading endpoint (the token lacks `stream:trading`, or none of its accounts carries orders and positions), the
stream ends with a `TradersPostStreamException` whose `Reason` is `MissingScope`; a token with only `stream:trading` and nothing that
streams orders or positions is refused with `Code` `no_streamable_accounts`.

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

### When the stream ends

A stream ends with a `TradersPostStreamException` only when retrying cannot help. Branch on `Reason` or on `Code`, not on the message:

| `Reason` | `Code` | When | What to do |
|---|---|---|---|
| `SessionRefused` | the `code` of the API's problem: `no_streamable_accounts`, `streaming_not_available`, `insufficient_scope`... | the API refused the session (400, 401, 402, 403, 404, 422); `Status` and `RequestId` tell which | Fix the token, the plan or the account |
| `MissingScope` | `missing_scope` | the session has no endpoint for what you subscribed to (no market endpoint: the token lacks `stream:market`; no trading endpoint: it lacks `stream:trading` or none of its accounts carries orders and positions, as with TradersPost Paper) | Give the token the scope, connect a broker account that streams orders (a broker's own paper account works), or poll over REST |
| `AccessRemoved` | `access_removed` | the socket closed with 4403: the token was revoked or lost its scope | Make a new token |
| `ProtocolError` | `protocol_error` | the socket closed with 4400 | A bug in the client: report it |
| `HandshakeRefused` | `handshake_refused` | the gateway refused the WebSocket upgrade with an HTTP 4xx (`Status`) | Fix the cause (token, scope, address), then open a new stream |

`CloseCode` has the 4403 or 4400. `Retryable` is `false` for all of them: everything that can pass is already retried by the stream, with a
back-off and jitter, for as long as it is open: a 429 or a 5xx when a session is opened (waiting its `Retry-After`; any other 4xx except 408 and 429 ends the stream at once, and so does a handshake the gateway refuses with an HTTP 4xx, except that a 401 gets one more try with a fresh session: a second 401 in a row ends it, and a connection that reached `hello` gives the next 401 its retry again), a connection that fails, and every close code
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
replace those of the session's address, and the path stays. It is never read from the environment (a stray variable could send a ticket to another host): set the option yourself. Only a scheme, host and port are accepted: an address with a path, query, fragment or credentials, or another scheme, throws an `ArgumentException` when the stream is made. `StreamOptions.ConfigureWebSocket` sets up the `ClientWebSocketOptions` of every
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

One session request opens the tickets of both endpoints, so a connect (or a renewal) of the market and trading sockets together costs one request; a failed renewal waits before it is tried again.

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

Every call that does not succeed throws a `TradersPostException`, the root of all of them. There are two branches. `TradersPostApiException` is an answer of
the API, with `Status` (the HTTP status), `Code` (the stable `code` of the problem: `not_found`, `validation_failed`, `rate_limited`...), `Message` (the
`detail` of the problem, never the body or the headers), `Problem` (the parsed `application/problem+json`), `RequestId` (give it to support), `RetryAfter`
(a `TimeSpan?`, null when the API sent no `Retry-After`), all the `Headers` and the raw `Body`. `TradersPostConnectionException` (and its
`TradersPostTimeoutException`) is a call that got no answer: it has no `Status`, and the cause is in `InnerException`. Every one of them has `Retryable`
(advice only: the SDK never retries), `OutcomeUnknown` and, for a write, `IdempotencyKey` (see below). A bad argument or option is an
`ArgumentException`, never one of these. A subclass of the API branch names the kind; a status without a subclass (405, 410...) is a `TradersPostApiException`:

| Exception | When |
|---|---|
| `TradersPostBadRequestException` | 400: a cursor that is not one (`invalid_cursor`), a body that is not JSON |
| `TradersPostAuthenticationException` | 401: the token is missing, wrong or expired |
| `TradersPostPaymentRequiredException` | 402: the plan does not include the API or the feature |
| `TradersPostPermissionException` | 403: the token lacks a scope (`RequiredScopes` names them) or the account may not do it |
| `TradersPostNotFoundException` | 404 |
| `TradersPostConflictException` | 409 |
| `TradersPostValidationException` | 422; `Errors` lists each `Field` and `Message` |
| `TradersPostRateLimitException` | 429; `RetryAfter` is how long to wait |
| `TradersPostServerException` | 5xx |
| `TradersPostConnectionException` | no answer (not an API exception); `TradersPostTimeoutException` when it took longer than `Timeout` |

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
catch (TradersPostException error)
{
    // no answer: a connection that failed or a timeout
    Console.WriteLine(error.Message);
}
```

Cancelling a call through its `CancellationToken` throws an `OperationCanceledException`, as usual.

## Retries and idempotency

**The SDK never retries a call: handle a failure yourself.** Every call is sent once. When it fails you get the exception with everything needed to decide:
`Status`, `Code`, `Message`, the parsed `Problem` and the raw `Body`, `RequestId`, all the response `Headers`, `RetryAfter` (the `Retry-After` header as a
`TimeSpan`, from seconds or an HTTP date; null when the API sent none) and, for a write, the `IdempotencyKey` it was sent with. The `Timeout` covers the
answer and its body; a call you cancel through its `CancellationToken` throws an `OperationCanceledException`.

> **Orders: pass a stable `idempotencyKey`.** A write without one gets a random key **per call**. If *your* code calls `CreateAsync` again after a
> timeout, a crash, a restart or a redelivered message, that is a new call with a new key, and the order is placed twice. For an order create, modify or
> close, pass a key you choose from what the call is for (a signal id, an id of your own), the same on every attempt: the API answers the repeat with the
> first answer. A failed write carries the key it used in `error.IdempotencyKey`. Set `TradersPostClientOptions.RequireIdempotencyKey = true` and a
> write without a key of yours is refused with an `ArgumentException` before anything is sent (a preview is exempt).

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

When `outcome_unknown` is true the call may have been applied: read the state, or repeat it with the same idempotency key; never repeat it with a new key. `OutcomeUnknown` is true only for a write with no definitive answer (a timeout or lost connection after the request was sent, a stalled body, a 408, a bare 502, 503 or 504, and, for an order or position write, any 5xx or 408); it is never true together with `Retryable`.

`Retryable` on an exception is **advice only**, from one rule: true for a read after a 429, 502, 503, 504 or no answer (a timeout included); for a write only
after a 429, a 503 with `Retry-After` (not `outcome_unknown`, not `Idempotency-Key-Kept: true`) or a connection that failed before the request was sent; for
an order or position write only after a 429 or a failure before the request was sent. It is false for a write after a bare 502, 503 or 504, a timeout, a
reset or a stalled body, and for every other 4xx. False on a write means "do not repeat it as a new call": repeat it with the same key, or read the state first.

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
