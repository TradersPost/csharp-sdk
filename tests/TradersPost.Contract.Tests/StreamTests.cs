using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using NSubstitute;
using TradersPost;
using TradersPost.Model;
using TradersPost.Streaming;
using Xunit;

namespace TradersPost.Contract.Tests;

/// <summary>The stream against a fake socket, a fake clock and a double of the client: no network, no real time.</summary>
public class StreamTests
{
    private const string Hello = """{"type":"hello","ts":"2026-01-02T15:04:06Z","protocol":"traderspost.stream.v1","session_id":"ses_1","expires_at":"2026-01-02T15:19:06Z","heartbeat_interval_ms":25000,"limits":{"max_subscriptions":25,"max_symbols":100,"max_message_bytes":16384},"accounts":[{"connection_account_id":"5d1a7c93-0b8e-4a26-b7f4-6e3c9d02a148","mode":"paper","broker_slug":"alpaca","platform_broker_slug":"alpaca","channels":["quotes"]}],"sources":[]}""";

    private const string PaperHello = """{"type":"hello","ts":"2026-01-02T15:04:06Z","protocol":"traderspost.stream.v1","session_id":"ses_1","expires_at":"2026-01-02T15:19:06Z","heartbeat_interval_ms":25000,"limits":{"max_subscriptions":25,"max_symbols":100,"max_message_bytes":16384},"accounts":[{"connection_account_id":"7e2b1c40-5a9d-4f6e-8c13-2d0a9b7e5f61","mode":"paper","broker_slug":"traderspost","platform_broker_slug":"massive","channels":["quotes"]}],"sources":[{"source":"massive","channels":["quotes"]},{"source":"traderspost","channels":["quotes"]}]}""";

    private const string PaperId = "7e2b1c40-5a9d-4f6e-8c13-2d0a9b7e5f61";

    private const string Quote = """{"type":"quote","ts":"2026-01-02T15:04:07Z","subscriptions":["sub_1"],"source":{"connection_account_id":"5d1a7c93-0b8e-4a26-b7f4-6e3c9d02a148","mode":"paper","broker_slug":"alpaca","platform_broker_slug":"alpaca"},"data":{"symbol":"AAPL","asset_class":"us_equity","bid":"100.10","ask":"100.12","last":"100.11","mark":null,"quoted_at":"2026-01-02T15:04:07Z","status":"realtime","source":"sip"},"new_field":1}""";

    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 1, 2, 15, 4, 5, TimeSpan.Zero);

    [Fact]
    public async Task ItConnectsWithTheSubprotocolAndTheTicketThenSubscribesAndReadsTypedMessages()
    {
        var rig = new Rig();
        await using var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }, TimeSpan.FromMilliseconds(250)));
        var messages = rig.Read(stream);

        var socket = await rig.Gateway.Next();
        Assert.Equal("traderspost.v1", socket.Subprotocol);
        Assert.Equal("market-ticket-1", socket.Ticket);
        Assert.Equal("wss://stream.example.test/stream/market", socket.Url.ToString());

        socket.Push(Hello);
        var subscribe = JsonDocument.Parse(await socket.NextSent()).RootElement;
        Assert.Equal("subscribe", subscribe.GetProperty("op").GetString());
        Assert.Equal("AAPL", subscribe.GetProperty("symbols")[0].GetString());
        Assert.Equal(250, subscribe.GetProperty("min_interval_ms").GetInt32());
        var id = subscribe.GetProperty("id").GetString();

        socket.Push("""{"type":"subscribed","ts":"2026-01-02T15:04:06Z","id":"%ID%","subscription_id":"sub_1","channels":["quotes"],"accounts":[{"connection_account_id":"5d1a7c93-0b8e-4a26-b7f4-6e3c9d02a148","mode":"paper","broker_slug":"alpaca","platform_broker_slug":"alpaca","state":"active"}],"sources":[]}""".Replace("%ID%", id));
        socket.Push(Quote);
        socket.Push("""{"type":"some_future_message","x":1}""");
        socket.Push("not json at all");

        var hello = Assert.IsType<HelloMessage>(await messages.Next());
        Assert.Equal("alpaca", hello.Accounts[0].Account.BrokerSlug);
        Assert.Equal(TimeSpan.FromSeconds(25), hello.HeartbeatInterval);
        Assert.Equal("sub_1", Assert.IsType<SubscribedMessage>(await messages.Next()).SubscriptionId);
        var quote = Assert.IsType<QuoteMessage>(await messages.Next());
        Assert.Equal("AAPL", quote.Data.Symbol);
        Assert.Equal("100.10", quote.Data.Bid);
        Assert.Null(quote.Data.Mark);
        Assert.Equal("alpaca", quote.Source.Account!.BrokerSlug);
        Assert.Equal("sub_1", Assert.Single(quote.Subscriptions));
        Assert.Equal("some_future_message", Assert.IsType<UnknownMessage>(await messages.Next()).Type);
        Assert.IsType<UnknownMessage>(await messages.Next());
        Assert.Equal("sub_1", stream.Subscriptions[0].SubscriptionId);
    }

    [Fact]
    public async Task AGoodbyeThenAReconnectWaitsWhatTheServerSaidOpensANewSessionAndSubscribesAgain()
    {
        var rig = new Rig();
        await using var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }));
        var messages = rig.Read(stream);

        var first = await rig.Gateway.Next();
        first.Push(Hello);
        await first.NextSent();
        first.Push("""{"type":"goodbye","ts":"2026-01-02T15:04:06Z","reason":"going_away","reconnect_after_ms":5000}""");
        first.Close(4503);

        Assert.Equal("going_away", Assert.IsType<GoodbyeMessage>(await messages.Skip(typeof(HelloMessage)).Next()).Reason.Value);
        var closed = Assert.IsType<ClosedMessage>(await messages.Next());
        Assert.Equal(4503, closed.Code);
        Assert.True(closed.Reconnecting);
        Assert.InRange(closed.Delay, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(12.5));

        await rig.Settle();
        rig.Clock.Advance(TimeSpan.FromSeconds(4));
        await rig.Settle();
        Assert.Equal(1, rig.Gateway.Count);

        rig.Clock.Advance(TimeSpan.FromSeconds(9));
        var second = await rig.Gateway.Next();
        Assert.Equal("market-ticket-2", second.Ticket); // a new session, a new ticket
        Assert.Equal(2, rig.Sessions);
        second.Push(Hello);
        Assert.Equal("subscribe", JsonDocument.Parse(await second.NextSent()).RootElement.GetProperty("op").GetString());
    }

    [Fact]
    public async Task ItPingsAndReconnectsAfterSixtySecondsOfSilence()
    {
        var rig = new Rig();
        await using var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }));
        var messages = rig.Read(stream);
        var socket = await rig.Gateway.Next();
        socket.Push(Hello);
        await socket.NextSent();
        await rig.Settle();

        rig.Clock.Advance(TimeSpan.FromSeconds(20));
        var ping = JsonDocument.Parse(await socket.NextSent()).RootElement;
        Assert.Equal("ping", ping.GetProperty("op").GetString());
        Assert.Equal("p", ping.GetProperty("id").GetString());

        rig.Clock.Advance(TimeSpan.FromSeconds(20));
        await socket.NextSent();
        rig.Clock.Advance(TimeSpan.FromSeconds(20));
        await socket.NextSent();
        rig.Clock.Advance(TimeSpan.FromSeconds(20)); // 80 s since the last frame
        await Rig.Until(() => socket.Aborted);

        Assert.Equal(1006, Assert.IsType<ClosedMessage>(await messages.Skip(typeof(HelloMessage)).Next()).Code);
    }

    [Fact]
    public async Task ItReauthorizesWithANewTicketBeforeTheSessionEndsAndSchedulesTheNextFromTheAnswer()
    {
        var rig = new Rig();
        await using var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }));
        var messages = rig.Read(stream);
        var socket = await rig.Gateway.Next();
        socket.Push(Hello); // expires in 15 minutes
        await socket.NextSent();
        await rig.Settle();

        for (var elapsed = 0; elapsed < 12 * 60; elapsed += 20)
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(20));
            try
            {
                Assert.Equal("ping", JsonDocument.Parse(await socket.NextSent()).RootElement.GetProperty("op").GetString());
            }
            catch (OperationCanceledException)
            {
                throw new Exception("no ping at " + elapsed + " aborted=" + socket.Aborted + " count=" + rig.Gateway.Count);
            }

            socket.Push("""{"type":"pong","id":"p"}""");
            await Rig.Until(() => socket.Backlog == 0);
            await Task.Delay(10); // the stream has read the pong before the clock moves again
        }

        rig.Clock.Advance(TimeSpan.FromSeconds(20));
        await socket.NextSent(); // the ping
        var reauthorize = JsonDocument.Parse(await socket.NextSent()).RootElement;
        Assert.Equal("reauthorize", reauthorize.GetProperty("op").GetString());
        Assert.Equal("market-ticket-2", reauthorize.GetProperty("ticket").GetString());
        Assert.Equal(2, rig.Sessions);
        socket.Push("""{"type":"reauthorized","ts":"2026-01-02T15:16:00Z","id":"r1","expires_at":"2026-01-02T15:34:06Z"}""");

        Assert.IsType<ReauthorizedMessage>(await messages.Skip(typeof(HelloMessage), typeof(PongMessage)).Next());
    }

    [Fact]
    public async Task AnAccessRemovedCloseEndsTheStreamWithAnExceptionAndDoesNotReconnect()
    {
        foreach (var code in new[] { 4403, 4400 })
        {
            var rig = new Rig();
            await using var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }));
            var messages = rig.Read(stream);
            var socket = await rig.Gateway.Next();
            socket.Push(Hello);
            socket.Close(code);

            var error = await Assert.ThrowsAsync<TradersPostStreamException>(async () =>
            {
                while (true)
                {
                    await messages.Next();
                }
            });

            Assert.Equal(code, error.CloseCode);
            Assert.Equal(code == 4403 ? StreamEndReason.AccessRemoved : StreamEndReason.ProtocolError, error.Reason);
            Assert.Equal(code == 4403 ? "access_removed" : "protocol_error", error.Code);
            Assert.False(error.Retryable);
            Assert.Equal(1, rig.Gateway.Count);
            Assert.DoesNotContain("market-ticket", error.Message);
        }
    }

    [Fact]
    public async Task AnIdleCloseEndsTheEndpointWithoutAnErrorAnd4409RaisesUnlessReconnectIsAsked()
    {
        var idle = new Rig();
        await using (var stream = idle.Open(StreamSubscription.Quotes(new[] { "AAPL" })))
        {
            var messages = idle.Read(stream);
            var socket = await idle.Gateway.Next();
            socket.Push("""{"type":"goodbye","reason":"idle","reconnect_after_ms":1000}""");
            socket.Close(4410);

            var closed = Assert.IsType<ClosedMessage>(await messages.Skip(typeof(GoodbyeMessage)).Next());
            Assert.False(closed.Reconnecting);
            await messages.Ended();
        }

        var replaced = new Rig();
        await using (var stream = replaced.Open(StreamSubscription.Quotes(new[] { "AAPL" })))
        {
            var messages = replaced.Read(stream);
            var socket = await replaced.Gateway.Next();
            socket.Push("""{"type":"goodbye","reason":"replaced"}""");
            socket.Close(4409);

            var closed = Assert.IsType<ClosedMessage>(await messages.Skip(typeof(GoodbyeMessage)).Next());
            Assert.Equal(4409, closed.Code);
            Assert.False(closed.Reconnecting);
            var error = await Assert.ThrowsAsync<TradersPostStreamException>(() => messages.Next());
            Assert.Equal(StreamEndReason.Replaced, error.Reason);
            Assert.Equal(4409, error.CloseCode);
            Assert.Equal("replaced", error.Code);
            Assert.Equal(StreamEndpoint.Market, error.Endpoint);
            Assert.False(error.Retryable);
            Assert.Equal(1, replaced.Gateway.Count);
        }

        var both = new Rig();
        await using (var stream = both.Open(StreamSubscription.Quotes(new[] { "AAPL" }), StreamSubscription.Trading()))
        {
            var messages = both.Read(stream);
            var first = await both.Gateway.Next();
            var second = await both.Gateway.Next();
            first.Close(4409);
            await messages.Ended();
            await Assert.ThrowsAsync<TradersPostStreamException>(async () =>
            {
                while (true)
                {
                    await messages.Next();
                }
            });
            await Rig.Until(() => second.ClosedWith == 1000 || second.Aborted);
        }

        var optIn = new Rig();
        await using (var stream = optIn.Open(options => options.ReconnectWhenReplaced = true, StreamSubscription.Quotes(new[] { "AAPL" })))
        {
            var messages = optIn.Read(stream);
            var socket = await optIn.Gateway.Next();
            socket.Close(4409);
            await Rig.Until(() => messages.Seen.OfType<ClosedMessage>().Any(message => message.Reconnecting));
            await optIn.Settle();
            optIn.Clock.Advance(TimeSpan.FromSeconds(3));
            await optIn.Gateway.Next();
        }
    }

    [Fact]
    public async Task DisposingInterruptsTheBackoffAndClosesTheSocketOnce()
    {
        var rig = new Rig();
        var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }));
        var messages = rig.Read(stream);
        var first = await rig.Gateway.Next();
        first.Push(Hello);
        first.Close(4500);
        await Rig.Until(() => messages.Seen.OfType<ClosedMessage>().Any());
        await rig.Settle();

        await stream.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); // the clock never moved: the wait was cut short
        await stream.DisposeAsync();

        await messages.Ended();
        Assert.Equal(1, rig.Gateway.Count);

        var live = new Rig();
        var open = live.Open(StreamSubscription.Quotes(new[] { "AAPL" }));
        var reading = live.Read(open);
        var socket = await live.Gateway.Next();
        socket.Push(Hello);
        await socket.NextSent();
        await open.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1000, socket.ClosedWith);
    }

    [Fact]
    public async Task ASlowReaderEitherBlocksTheStreamOrLosesTheOldest()
    {
        var wait = new Rig();
        await using (var stream = wait.Open(options => options.QueueCapacity = 2, StreamSubscription.Quotes(new[] { "AAPL" })))
        {
            await using var messages = stream.ReadAllAsync().GetAsyncEnumerator();
            var first = messages.MoveNextAsync().AsTask();
            var socket = await wait.Gateway.Next();
            socket.Push(Hello);
            Assert.True(await first);
            Assert.IsType<HelloMessage>(messages.Current);

            for (var number = 0; number < 5; number++)
            {
                socket.Push(Quote.Replace("100.10", "1" + number));
            }

            await Rig.Until(() => socket.Backlog == 2); // two queued, one waiting to be queued: the stream stopped taking frames off the socket
            await wait.Settle();
            Assert.Equal(2, socket.Backlog);

            for (var number = 0; number < 5; number++)
            {
                Assert.True(await messages.MoveNextAsync());
                Assert.Equal("1" + number, Assert.IsType<QuoteMessage>(messages.Current).Data.Bid); // nothing is lost, nothing is reordered
            }
        }

        var drop = new Rig();
        await using (var stream = drop.Open(options =>
        {
            options.QueueCapacity = 2;
            options.Backpressure = StreamBackpressure.DropOldest;
        }, StreamSubscription.Quotes(new[] { "AAPL" })))
        {
            await using var messages = stream.ReadAllAsync().GetAsyncEnumerator();
            var first = messages.MoveNextAsync().AsTask();
            var socket = await drop.Gateway.Next();
            socket.Push(Hello);
            Assert.True(await first);

            for (var number = 0; number < 5; number++)
            {
                socket.Push(Quote.Replace("100.10", "1" + number));
            }

            await Rig.Until(() => socket.Backlog == 0);
            await drop.Settle();

            Assert.True(await messages.MoveNextAsync());
            Assert.Equal("13", Assert.IsType<QuoteMessage>(messages.Current).Data.Bid);
            Assert.True(await messages.MoveNextAsync());
            Assert.Equal("14", Assert.IsType<QuoteMessage>(messages.Current).Data.Bid);
        }
    }

    [Fact]
    public async Task AConsumerThatBlocksDeliveryForLongerThanTheSilenceLimitDoesNotMakeTheSocketLookSilent()
    {
        var rig = new Rig();
        await using var stream = rig.Open(options => options.QueueCapacity = 1, StreamSubscription.Quotes(new[] { "AAPL" }));
        await using var messages = stream.ReadAllAsync().GetAsyncEnumerator();
        var first = messages.MoveNextAsync().AsTask();
        var socket = await rig.Gateway.Next();
        socket.Push(Hello);
        Assert.True(await first);

        for (var number = 0; number < 3; number++)
        {
            socket.Push(Quote);
        }

        await Rig.Until(() => socket.Backlog == 1); // one queued, one waiting to be queued

        for (var step = 0; step < 6; step++)
        {
            await rig.Settle();
            rig.Clock.Advance(TimeSpan.FromSeconds(20));
        }

        await rig.Settle();
        Assert.False(socket.Aborted, "the socket is not silent: nobody reads it");

        for (var number = 0; number < 3; number++)
        {
            Assert.True(await messages.MoveNextAsync());
            Assert.IsType<QuoteMessage>(messages.Current);
        }

        Assert.False(socket.Aborted);
    }

    [Fact]
    public async Task ASubscriptionWithdrawnBeforeItsAnswerIsUnsubscribedWhenTheAnswerArrives()
    {
        var rig = new Rig();
        var subscription = StreamSubscription.Quotes(new[] { "AAPL" });
        await using var stream = rig.Open(subscription);
        var messages = rig.Read(stream);
        var socket = await rig.Gateway.Next();
        socket.Push(Hello);
        var id = JsonDocument.Parse(await socket.NextSent()).RootElement.GetProperty("id").GetString()!;

        await stream.UnsubscribeAsync(subscription);
        socket.Push(Subscribed(id, "sub_1"));

        var command = JsonDocument.Parse(await socket.NextSent()).RootElement;
        Assert.Equal("unsubscribe", command.GetProperty("op").GetString());
        Assert.Equal("sub_1", command.GetProperty("subscription_id").GetString());
    }

    [Fact]
    public async Task SymbolsChangedBeforeTheAnswerToTheSubscribeAreSentWhenItArrives()
    {
        var rig = new Rig();
        var subscription = StreamSubscription.Quotes(new[] { "AAPL" });
        await using var stream = rig.Open(subscription);
        var messages = rig.Read(stream);
        var socket = await rig.Gateway.Next();
        socket.Push(Hello);
        var id = JsonDocument.Parse(await socket.NextSent()).RootElement.GetProperty("id").GetString()!;

        await stream.ModifyAsync(subscription, addSymbols: new[] { "MSFT" }, removeSymbols: new[] { "AAPL" });
        socket.Push(Subscribed(id, "sub_1"));

        var command = JsonDocument.Parse(await socket.NextSent()).RootElement;
        Assert.Equal("modify", command.GetProperty("op").GetString());
        Assert.Equal("sub_1", command.GetProperty("subscription_id").GetString());
        Assert.Equal("MSFT", command.GetProperty("add_symbols")[0].GetString());
        Assert.Equal("AAPL", command.GetProperty("remove_symbols")[0].GetString());
    }

    private static string Subscribed(string id, string subscriptionId) =>
        """{"type":"subscribed","ts":"2026-01-02T15:04:06Z","id":"%ID%","subscription_id":"%SUB%","channels":["quotes"],"accounts":[],"sources":[]}""".Replace("%ID%", id).Replace("%SUB%", subscriptionId);

    [Fact]
    public async Task AGatewayRefusalOfASubscriptionIsAStreamErrorMessageAndTheSocketStaysOpen()
    {
        var rig = new Rig();
        await using var stream = rig.Open(StreamSubscription.Trading());
        var messages = rig.Read(stream);
        var socket = await rig.Gateway.Next();
        socket.Push(Hello.Replace("\"quotes\"", "\"orders\",\"positions\""));
        await socket.NextSent();

        socket.Push("""{"type":"error","code":"not_found","message":"Unknown account."}""");
        socket.Push("""{"type":"pong","ts":"2026-01-02T15:04:07Z"}""");

        var error = Assert.IsType<StreamErrorMessage>(await messages.Skip(typeof(HelloMessage)).Next());
        Assert.Equal("not_found", error.Code);
        Assert.Equal("Unknown account.", error.Text);
        Assert.IsType<PongMessage>(await messages.Next());
    }

    private const string Refusal = """{"type":"error","ts":"2026-01-02T15:04:07Z","id":"%ID%","code":"insufficient_scope","message":"no access to those channels"}""";

    private static async Task<string> SubscribeId(FakeSocket socket) => JsonDocument.Parse(await socket.NextSent()).RootElement.GetProperty("id").GetString()!;

    [Fact]
    public async Task ARefusedSubscriptionWithNothingElseLiveEndsTheStreamAndNamesIt()
    {
        var rig = new Rig();
        var trading = StreamSubscription.Trading();
        await using var stream = rig.Open(trading);
        var messages = rig.Read(stream);
        var socket = await rig.Gateway.Next();
        socket.Push(Hello.Replace("\"quotes\"", "\"orders\",\"positions\""));
        socket.Push(Refusal.Replace("%ID%", await SubscribeId(socket)));

        var error = Assert.IsType<StreamErrorMessage>(await messages.Skip(typeof(HelloMessage)).Next());
        Assert.Same(trading, error.Subscription);
        var fatal = await Assert.ThrowsAsync<TradersPostStreamException>(async () =>
        {
            while (true)
            {
                await messages.Next();
            }
        });

        Assert.Same(trading, fatal.Subscription);
        Assert.Equal(StreamEndReason.SubscriptionRefused, fatal.Reason);
        Assert.Equal("insufficient_scope", fatal.Code);
        Assert.Contains("no access to those channels", fatal.Message);
        Assert.Equal(1000, socket.ClosedWith);
    }

    [Fact]
    public async Task ARefusedSubscriptionIsOnlyAMessageWhileAnotherIsAcceptedOrPending()
    {
        var rig = new Rig();
        var apple = StreamSubscription.Quotes(new[] { "AAPL" });
        var nope = StreamSubscription.Quotes(new[] { "NOPE" });
        await using var stream = rig.Open(apple, nope);
        var messages = rig.Read(stream);
        var socket = await rig.Gateway.Next();
        socket.Push(Hello);
        var first = await SubscribeId(socket);
        var second = await SubscribeId(socket);

        socket.Push(Refusal.Replace("%ID%", second));
        socket.Push(Quote);
        Assert.Same(nope, Assert.IsType<StreamErrorMessage>(await messages.Skip(typeof(HelloMessage)).Next()).Subscription);
        Assert.IsType<QuoteMessage>(await messages.Next());

        socket.Push(Refusal.Replace("%ID%", first));
        var fatal = await Assert.ThrowsAsync<TradersPostStreamException>(async () =>
        {
            while (true)
            {
                await messages.Next();
            }
        });
        Assert.Same(apple, fatal.Subscription);
    }

    [Fact]
    public async Task ATokenProviderThatFailsAtAReconnectIsRetriedAndTheCloseSaysWhy()
    {
        var calls = 0;
        using var client = new TradersPostClient(new TradersPostClientOptions
        {
            TokenProvider = _ => Interlocked.Increment(ref calls) == 2 ? throw new InvalidOperationException("locked") : Task.FromResult("t"),
            HttpClient = new HttpClient(new SessionHandler("""{"subprotocol":"traderspost.v1","endpoints":{"market":{"url":"wss://stream.example.test/stream/market","ticket":"tk","expires_at":"2026-01-02T15:05:05Z"}},"accounts":[],"limits":{"max_connections":2,"max_subscriptions":25,"max_symbols":100,"max_message_bytes":16384}}""")),
        });
        var clock = new ManualTimeProvider(Start);
        var gateway = new FakeGateway();
        var options = new StreamOptions { TimeProvider = clock, SocketFactory = gateway.Make, Jitter = () => 0.5 };
        options.Subscriptions.Add(StreamSubscription.Quotes(new[] { "AAPL" }));
        await using var stream = client.OpenStream(options);
        await using var messages = stream.ReadAllAsync().GetAsyncEnumerator();

        var first = messages.MoveNextAsync();
        var socket = await gateway.Next();
        socket.Push(Hello);
        Assert.True(await first);
        Assert.IsType<HelloMessage>(messages.Current);
        socket.Close(1000);

        // The close of the server, then the failed session with its cause.
        Assert.True(await messages.MoveNextAsync());
        Assert.True(Assert.IsType<ClosedMessage>(messages.Current).Reconnecting);

        var next = messages.MoveNextAsync();
        for (var attempt = 0; attempt < 400 && !next.IsCompleted; attempt++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(10);
        }

        Assert.True(await next);
        var closed = Assert.IsType<ClosedMessage>(messages.Current);
        Assert.True(closed.Reconnecting);
        Assert.IsType<InvalidOperationException>(Assert.IsAssignableFrom<TradersPostConfigurationException>(closed.Error).InnerException);

        var again = messages.MoveNextAsync();
        for (var attempt = 0; attempt < 400 && gateway.Count < 2; attempt++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(10);
        }

        (await gateway.Next()).Push(Hello);
        Assert.True(await again);
        Assert.IsType<HelloMessage>(messages.Current);
    }

    [Fact]
    public async Task ATokenProviderThatFailsBeforeTheStreamWasEverConnectedEndsIt()
    {
        using var client = new TradersPostClient(new TradersPostClientOptions
        {
            TokenProvider = _ => throw new InvalidOperationException("signed out"),
        });
        var gateway = new FakeGateway();
        var options = new StreamOptions { TimeProvider = new ManualTimeProvider(Start), SocketFactory = gateway.Make, Jitter = () => 0.5 };
        options.Subscriptions.Add(StreamSubscription.Quotes(new[] { "AAPL" }));
        await using var stream = client.OpenStream(options);
        await using var messages = stream.ReadAllAsync().GetAsyncEnumerator();

        var error = await Assert.ThrowsAnyAsync<TradersPostConfigurationException>(async () => await messages.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.IsType<InvalidOperationException>(error.InnerException);
        Assert.Equal(0, gateway.Count);
    }

    [Fact]
    public async Task OrdersAndPositionsComeFromTheTradingEndpointAsTypedMessages()
    {
        var rig = new Rig();
        await using var stream = rig.Open(StreamSubscription.Trading());
        var messages = rig.Read(stream);
        var socket = await rig.Gateway.Next();
        Assert.Equal("trading-ticket-1", socket.Ticket);
        socket.Push(Hello.Replace("\"quotes\"", "\"orders\",\"positions\""));
        var subscribe = JsonDocument.Parse(await socket.NextSent()).RootElement;
        Assert.Equal(new[] { "orders", "positions" }, subscribe.GetProperty("channels").EnumerateArray().Select(item => item.GetString()).ToArray());

        var order = JsonDocument.Parse(Fixture("POST /v1/connection-accounts/{id}/orders")).RootElement.GetProperty("result").GetProperty("order").GetRawText();
        socket.Push("""{"type":"order","ts":"2026-01-02T15:04:07Z","subscriptions":["sub_1"],"connection_account_id":"5d1a7c93-0b8e-4a26-b7f4-6e3c9d02a148","mode":"paper","broker_slug":"alpaca","platform_broker_slug":"alpaca","stream":"orders","seq":4,"event":"filled","data":""" + order + ""","fill":{"quantity":"1"}}""");
        socket.Push("""{"type":"position","ts":"2026-01-02T15:04:07Z","subscriptions":["sub_1"],"connection_account_id":"5d1a7c93-0b8e-4a26-b7f4-6e3c9d02a148","mode":"paper","broker_slug":"alpaca","platform_broker_slug":"alpaca","stream":"positions","seq":5,"data":{"symbol":"AAPL","side":"short","quantity":"-3","closed":false,"average_entry_price":"100.5"}}""");
        socket.Push("""{"type":"snapshot","ts":"2026-01-02T15:04:07Z","subscription_id":"sub_1","connection_account_id":"5d1a7c93-0b8e-4a26-b7f4-6e3c9d02a148","mode":"paper","broker_slug":"alpaca","platform_broker_slug":"alpaca","stream":"orders","seq":1,"as_of":"2026-01-02T15:04:07Z","reason":"subscribe","part":1,"parts":1,"data":[]}""");
        socket.Push("""{"type":"account.status","ts":"2026-01-02T15:04:07Z","connection_account_id":"5d1a7c93-0b8e-4a26-b7f4-6e3c9d02a148","mode":"paper","broker_slug":"alpaca","platform_broker_slug":"alpaca","channel":"orders","state":"reconnecting","reason":"upstream"}""");

        var filled = Assert.IsType<OrderMessage>(await messages.Skip(typeof(HelloMessage)).Next());
        Assert.Equal(OrderEvent.Filled, filled.Event);
        Assert.Equal(4, filled.Seq);
        Assert.NotNull(filled.Data.Id);
        Assert.Equal("1", filled.Fill!.Value.GetProperty("quantity").GetString());
        var position = Assert.IsType<PositionMessage>(await messages.Next());
        Assert.Equal("-3", position.Data.Quantity);
        Assert.Equal("short", position.Data.Side);
        var snapshot = Assert.IsType<SnapshotMessage>(await messages.Next());
        Assert.Equal(SnapshotReason.Subscribe, snapshot.Reason);
        Assert.Empty(snapshot.Orders);
        var status = Assert.IsType<AccountStatusMessage>(await messages.Next());
        Assert.Equal(StreamState.Reconnecting, status.State);
        Assert.Equal(StreamFailureReason.Upstream, status.Reason);
    }

    [Fact]
    public async Task APaperOnlySessionWithAMarketEndpointOnlyStreamsQuotesForAllAccountsTaggedWithThePaperAccount()
    {
        var rig = new Rig { TradingEndpoint = false };
        await using var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }));
        var messages = rig.Read(stream);

        var socket = await rig.Gateway.Next();
        Assert.Equal("market-ticket-1", socket.Ticket);
        socket.Push(PaperHello);

        var subscribe = JsonDocument.Parse(await socket.NextSent()).RootElement;
        Assert.False(subscribe.TryGetProperty("accounts", out _), "leaving accounts out means all of them");
        var id = subscribe.GetProperty("id").GetString();

        socket.Push("""{"type":"subscribed","ts":"2026-01-02T15:04:06Z","id":"%ID%","subscription_id":"sub_1","channels":["quotes"],"accounts":[{"connection_account_id":"%PAPER%","mode":"paper","broker_slug":"traderspost","platform_broker_slug":"massive","state":"active"}],"sources":[]}""".Replace("%ID%", id).Replace("%PAPER%", PaperId));
        socket.Push("""{"type":"quote","ts":"2026-01-02T15:04:07Z","subscriptions":["sub_1"],"source":{"connection_account_id":"%PAPER%","mode":"paper","broker_slug":"traderspost","platform_broker_slug":"massive"},"data":{"symbol":"AAPL","asset_class":"us_equity","bid":"100.10","ask":"100.12","last":"100.11","mark":null,"quoted_at":"2026-01-02T15:04:07Z","status":"realtime","source":"sip"}}""".Replace("%PAPER%", PaperId));

        var hello = Assert.IsType<HelloMessage>(await messages.Next());
        var account = Assert.Single(hello.Accounts);
        Assert.Equal(PaperId, account.Account.ConnectionAccountId.ToString());
        Assert.Equal("traderspost", account.Account.BrokerSlug);
        Assert.Equal(new[] { "quotes" }, account.Channels.Select(channel => channel.Value).ToArray());
        Assert.Equal(new[] { "massive", "traderspost" }, hello.Sources);
        Assert.IsType<SubscribedMessage>(await messages.Next());
        var quote = Assert.IsType<QuoteMessage>(await messages.Next());
        Assert.Equal(PaperId, quote.Source.Account!.ConnectionAccountId.ToString());
        Assert.Null(quote.Source.SourceId);
        Assert.Equal("AAPL", quote.Data.Symbol);
        Assert.Equal(1, rig.Calls);
    }

    [Fact]
    public async Task ASourcesOnlySubscriptionOnAMarketOnlySessionDeliversQuotesFromTheSource()
    {
        var rig = new Rig { TradingEndpoint = false };
        await using var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }, sources: new[] { "massive" }));
        var messages = rig.Read(stream);

        var socket = await rig.Gateway.Next();
        socket.Push(PaperHello);

        var subscribe = JsonDocument.Parse(await socket.NextSent()).RootElement;
        Assert.Equal("massive", subscribe.GetProperty("sources")[0].GetString());
        Assert.Equal(0, subscribe.GetProperty("accounts").GetArrayLength());
        var id = subscribe.GetProperty("id").GetString();

        socket.Push("""{"type":"subscribed","ts":"2026-01-02T15:04:06Z","id":"%ID%","subscription_id":"sub_1","channels":["quotes"],"accounts":[],"sources":[{"source":"massive","state":"active"}]}""".Replace("%ID%", id));
        socket.Push("""{"type":"quote","ts":"2026-01-02T15:04:07Z","subscriptions":["sub_1"],"source":{"source":"massive"},"data":{"symbol":"AAPL","asset_class":"us_equity","bid":"100.10","ask":"100.12","last":"100.11","mark":null,"quoted_at":"2026-01-02T15:04:07Z","status":"realtime","source":"sip"}}""");

        Assert.IsType<HelloMessage>(await messages.Next());
        var subscribed = Assert.IsType<SubscribedMessage>(await messages.Next());
        Assert.Equal("massive", Assert.Single(subscribed.Targets).SourceId);
        var quote = Assert.IsType<QuoteMessage>(await messages.Next());
        Assert.Equal("massive", quote.Source.SourceId);
        Assert.Null(quote.Source.Account);
    }

    [Fact]
    public async Task AskingForOrdersWhenTheSessionHasNoTradingEndpointEndsWithAClearErrorAndOpensNoSocket()
    {
        var rig = new Rig { TradingEndpoint = false };
        await using var stream = rig.Open(StreamSubscription.Trading());
        var messages = rig.Read(stream);

        var error = await Assert.ThrowsAsync<TradersPostStreamException>(async () =>
        {
            while (true)
            {
                await messages.Next();
            }
        });

        Assert.Equal(StreamEndpoint.Trading, error.Endpoint);
        Assert.Equal(StreamEndReason.MissingScope, error.Reason);
        Assert.Contains("no trading endpoint", error.Message);
        Assert.Contains("TradersPost Paper carries quotes only", error.Message);
        Assert.Equal(1, rig.Calls);
        Assert.Equal(0, rig.Gateway.Count);
    }

    [Fact]
    public async Task ASessionTheApiRefusesEndsTheStreamWithAnExceptionThatNamesNoTicket()
    {
        var rig = new Rig { SessionError = new TradersPostValidationException("No account can stream.", 422, "no_streamable_accounts") };
        await using var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }));
        var messages = rig.Read(stream);

        var error = await Assert.ThrowsAsync<TradersPostStreamException>(async () =>
        {
            while (true)
            {
                await messages.Next();
            }
        });

        Assert.Contains("no_streamable_accounts", error.Message);
        Assert.IsType<TradersPostValidationException>(error.InnerException);
        Assert.Equal("no_streamable_accounts", error.Code);
        Assert.Equal(StreamEndReason.SessionRefused, error.Reason);
        Assert.Equal(422, error.Status);
        Assert.False(error.Retryable);
        Assert.Null(error.CloseCode);
    }

    /// <summary>The real gateway frames every SDK is tested against (<c>real-frames.json</c>, the same file in each, from <c>contract/real-frames.json</c>): per entry the frame, its endpoint and the facts every SDK asserts about it.</summary>
    private static List<(string Name, string Frame, JsonElement Expect)> RealFrames(string endpoint) =>
        JsonDocument.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "real-frames.json"))).RootElement.GetProperty("frames")
            .EnumerateArray().Where(entry => entry.GetProperty("endpoint").GetString() == endpoint)
            .Select(entry => (entry.GetProperty("name").GetString()!, entry.GetProperty("frame").GetRawText(), entry.GetProperty("expect"))).ToList();

    /// <summary>What a message says, in the words of the shared expectations (the wire's names, the same list in every SDK), as JSON with its keys in order.</summary>
    private static string FactsOf(StreamMessage message)
    {
        var facts = new SortedDictionary<string, object?>(StringComparer.Ordinal) { ["type"] = message.Type };
        switch (message)
        {
            case HelloMessage hello:
                facts["heartbeat_interval_ms"] = (long)hello.HeartbeatInterval.TotalMilliseconds;
                facts["accounts"] = hello.Accounts.Count;
                break;
            case SubscribedMessage subscribed:
                facts["subscription_id"] = subscribed.SubscriptionId;
                break;
            case SnapshotMessage snapshot:
                var orders = snapshot.Stream == "orders";
                facts["stream"] = snapshot.Stream;
                facts["seq"] = snapshot.Seq;
                facts["reason"] = snapshot.Reason.Value;
                facts["part"] = snapshot.Part;
                facts["parts"] = snapshot.Parts;
                facts["items"] = orders ? snapshot.Orders.Count : snapshot.Positions.Count;
                facts["symbol"] = orders ? snapshot.Orders[0].Symbol : snapshot.Positions[0].Symbol;
                break;
            case OrderMessage order:
                facts["event"] = order.Event.Value;
                facts["seq"] = order.Seq;
                facts["id"] = order.Data.Id;
                facts["status"] = order.Data.Status.Value;
                facts["symbol"] = order.Data.Symbol;
                facts["quantity"] = order.Data.Quantity;
                facts["filled_quantity"] = order.Data.FilledQuantity;
                facts["fill_price"] = order.Fill?.GetProperty("price").GetString();
                break;
            case PositionMessage position:
                facts["seq"] = position.Seq;
                facts["symbol"] = position.Data.Symbol;
                facts["side"] = position.Data.Side;
                facts["closed"] = position.Data.Closed;
                facts["quantity"] = position.Data.Quantity;
                facts["average_entry_price"] = position.Data.AverageEntryPrice;
                break;
            case QuoteMessage quote:
                facts["symbol"] = quote.Data.Symbol;
                facts["bid"] = quote.Data.Bid;
                facts["ask"] = quote.Data.Ask;
                facts["broker_slug"] = quote.Source.Account?.BrokerSlug;
                break;
            case AccountStatusMessage status:
                facts["state"] = status.State.Value;
                facts["channel"] = status.Channel.Value;
                break;
            case StreamErrorMessage error:
                facts["code"] = error.Code;
                facts["message"] = error.Text;
                break;
            default:
                Assert.Fail("a real frame was read as " + message.GetType().Name);
                break;
        }

        return JsonSerializer.Serialize(facts);
    }

    private static string Canonical(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object
            ? "{" + string.Join(",", element.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal).Select(property => JsonSerializer.Serialize(property.Name) + ":" + Canonical(property.Value))) + "}"
            : element.GetRawText();

    private static async Task AssertEveryRealFrameIsReadAsItsTypeAsync(string endpoint, StreamSubscription subscription)
    {
        var frames = RealFrames(endpoint);
        var rig = new Rig();
        await using var stream = rig.Open(subscription);
        var messages = rig.Read(stream);
        var socket = await rig.Gateway.Next();

        foreach (var (_, frame, _) in frames)
        {
            socket.Push(frame);
        }

        foreach (var (name, _, expect) in frames)
        {
            var message = await messages.Next();

            Assert.IsNotType<UnknownMessage>(message);
            var facts = FactsOf(message);
            Assert.True(Canonical(expect) == facts, $"{name}: read as {facts}, want {Canonical(expect)}");
        }
    }

    [Fact]
    public async Task EveryFrameTheRealGatewaySentOnTheTradingEndpointDecodesToItsTypedMessageWithTheFactsEverySdkAsserts() =>
        await AssertEveryRealFrameIsReadAsItsTypeAsync("trading", StreamSubscription.Trading());

    [Fact]
    public async Task EveryFrameTheRealGatewaySentOnTheMarketEndpointDecodesToItsTypedMessageWithTheFactsEverySdkAsserts() =>
        await AssertEveryRealFrameIsReadAsItsTypeAsync("market", StreamSubscription.Quotes(new[] { "BTC-USD" }));

    [Fact]
    public async Task AMessageWithoutAValidAccountIsAnUnknownMessageThatSaysWhyAndNeverAnOrderWithEmptyIds()
    {
        var rig = new Rig();
        await using var stream = rig.Open(StreamSubscription.Trading());
        var messages = rig.Read(stream);
        var socket = await rig.Gateway.Next();
        socket.Push(Hello.Replace("\"quotes\"", "\"orders\",\"positions\""));
        const string Order = """{"id":"ord_1","symbol":"AAPL","side":"buy","status":"filled"}""";
        socket.Push("""{"type":"order","ts":"2026-01-02T15:04:07Z","subscriptions":["sub_1"],"mode":"paper","broker_slug":"alpaca","stream":"orders","seq":4,"event":"filled","data":""" + Order + "}");
        socket.Push("""{"type":"position","ts":"2026-01-02T15:04:07Z","connection_account_id":"","mode":"paper","broker_slug":"alpaca","stream":"positions","seq":5,"data":{"symbol":"AAPL"}}""");
        socket.Push("""{"type":"snapshot","ts":"2026-01-02T15:04:07Z","subscription_id":"sub_1","connection_account_id":7,"mode":"paper","broker_slug":"alpaca","stream":"orders","seq":1,"as_of":"2026-01-02T15:04:07Z","reason":"subscribe","part":1,"parts":1,"data":[]}""");
        socket.Push("""{"type":"account.status","ts":"2026-01-02T15:04:07Z","mode":"paper","broker_slug":"alpaca","channel":"orders","state":"reconnecting"}""");

        messages.Skip(typeof(HelloMessage));

        foreach (var type in new[] { "order", "position", "snapshot", "account.status" })
        {
            var unknown = Assert.IsType<UnknownMessage>(await messages.Next());
            Assert.Equal(type, unknown.Type);
            Assert.Contains("account", unknown.Problem);
        }
    }

    [Fact]
    public async Task AHelloWithABadAccountEntryStillSubscribesForTheGoodOnes()
    {
        var rig = new Rig();
        await using var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }));
        var messages = rig.Read(stream);
        var socket = await rig.Gateway.Next();
        socket.Push(Hello.Replace("\"accounts\":[", "\"accounts\":[{\"mode\":\"paper\"},"));

        var hello = Assert.IsType<HelloMessage>(await messages.Next());
        Assert.Equal("alpaca", Assert.Single(hello.Accounts).Account.BrokerSlug);
        Assert.Equal("subscribe", JsonDocument.Parse(await socket.NextSent()).RootElement.GetProperty("op").GetString());
    }

    [Fact]
    public async Task AMessageWhoseDataCannotBeReadIsAnUnknownMessageAndTheStreamGoesOn()
    {
        var rig = new Rig();
        await using var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }));
        var messages = rig.Read(stream);
        var socket = await rig.Gateway.Next();
        socket.Push(Hello);
        await socket.NextSent();
        socket.Push(Quote.Replace("\"symbol\":\"AAPL\"", "\"symbol\":{\"renamed\":true}"));
        socket.Push(Quote);
        messages.Skip(typeof(HelloMessage));

        var unknown = Assert.IsType<UnknownMessage>(await messages.Next());
        Assert.Equal("quote", unknown.Type);
        Assert.NotNull(unknown.Problem);
        Assert.IsType<QuoteMessage>(await messages.Next());
    }

    [Fact]
    public async Task ASubscriptionMadeBeforeTheHelloIsSentOnce()
    {
        var rig = new Rig();
        await using var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }));
        var messages = rig.Read(stream);
        var socket = await rig.Gateway.Next();
        await rig.Settle();

        await stream.SubscribeAsync(StreamSubscription.Quotes(new[] { "MSFT" }));
        socket.Push(Hello);
        socket.Push(Quote);
        messages.Skip(typeof(HelloMessage));
        Assert.IsType<QuoteMessage>(await messages.Next());

        var symbols = new List<string?>();
        while (socket.SentCount > 0)
        {
            symbols.Add(JsonDocument.Parse(await socket.NextSent()).RootElement.GetProperty("symbols")[0].GetString());
        }

        Assert.Equal(new[] { "AAPL", "MSFT" }, symbols);
    }

    [Theory]
    [InlineData("https://gateway.internal:8443", "wss://gateway.internal:8443/stream/market")]
    [InlineData("wss://gateway.internal", "wss://gateway.internal/stream/market")]
    [InlineData("http://localhost:8841", "ws://localhost:8841/stream/market")]
    [InlineData("wss://gateway.internal/", "wss://gateway.internal/stream/market")]
    [InlineData("https://proxy.example/prefix", "wss://proxy.example/prefix/stream/market")]
    [InlineData("https://proxy.example/prefix/", "wss://proxy.example/prefix/stream/market")]
    [InlineData("http://localhost:8841/a/b", "ws://localhost:8841/a/b/stream/market")]
    public async Task TheGatewayUriReplacesTheSchemeHostAndPortOfTheSessionUrlAndPutsItsPathInFrontOfThePathOfTheSession(string gateway, string expected)
    {
        var rig = new Rig();
        await using var stream = rig.Open(options => options.GatewayUri = new Uri(gateway), StreamSubscription.Quotes(new[] { "AAPL" }));
        var messages = rig.Read(stream);

        var socket = await rig.Gateway.Next();

        Assert.Equal(expected, socket.Url.ToString());
        Assert.Equal("market-ticket-1", socket.Ticket);
    }

    [Theory]
    [InlineData("ftp://gateway.internal")]
    [InlineData("wss://gateway.internal/stream?x=1")]
    [InlineData("wss://gateway.internal?x=1")]
    [InlineData("wss://gateway.internal/stream#top")]
    [InlineData("wss://user:pw@gateway.internal")]
    public void AGatewayAddressWithAQueryAFragmentCredentialsOrAnotherSchemeIsRefusedWhenTheStreamIsMade(string address)
    {
        var rig = new Rig();

        Assert.Throws<TradersPostConfigurationException>(() => rig.Open(options => options.GatewayUri = new Uri(address), StreamSubscription.Quotes(new[] { "AAPL" })));
    }

    [Theory]
    [InlineData("https://proxy.example/tp", "wss://proxy.example/tp/stream/market")]
    [InlineData("https://proxy.example/tp/", "wss://proxy.example/tp/stream/market")]
    public async Task TheGatewayUrlOfTheClientKeepsItsPathAsAPrefixOfTheStreamPathAsTheBaseUrlDoesForRest(string gatewayUrl, string expected)
    {
        var clock = new ManualTimeProvider(Start);
        var gateway = new FakeGateway();
        var session = "{\"subprotocol\":\"traderspost.v1\",\"endpoints\":{\"market\":{\"url\":\"wss://stream.example.test/stream/market\",\"ticket\":\"market-ticket-1\",\"expires_at\":\"2026-01-02T15:05:05Z\"}},\"accounts\":[],\"limits\":{\"max_connections\":2,\"max_subscriptions\":25,\"max_symbols\":100,\"max_message_bytes\":16384}}";
        var http = new HttpClient(new SessionHandler(session));
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = http, GatewayUrl = gatewayUrl });
        var options = new StreamOptions { TimeProvider = clock, SocketFactory = gateway.Make, Jitter = () => 0.5 };
        options.Subscriptions.Add(StreamSubscription.Quotes(new[] { "AAPL" }));
        await using var stream = client.OpenStream(options);
        var messages = new Reader(stream);

        var socket = await gateway.Next();

        Assert.Equal(expected, socket.Url.ToString());
        Assert.NotNull(messages);
    }

    private sealed class SessionHandler : HttpMessageHandler
    {
        private readonly string session;

        public SessionHandler(string session) => this.session = session;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Created) { Content = new StringContent(this.session, System.Text.Encoding.UTF8, "application/json") });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(500)]
    [InlineData(999)]
    public void ABaseBackoffShorterThanASecondIsRefusedSoNoReconnectWaitsLessThanASecond(int milliseconds)
    {
        var rig = new Rig();

        Assert.Throws<TradersPostConfigurationException>(() => rig.Open(options => options.BaseBackoff = TimeSpan.FromMilliseconds(milliseconds), StreamSubscription.Quotes(new[] { "AAPL" })));
        Assert.Throws<TradersPostConfigurationException>(() => rig.Open(options => { options.BaseBackoff = TimeSpan.FromSeconds(2); options.MaxBackoff = TimeSpan.FromSeconds(1); }, StreamSubscription.Quotes(new[] { "AAPL" })));
    }

    [Fact]
    public async Task AStreamThatIsMisconfiguredOrGivenNoSubscriptionIsAnSdkErrorAndAFatalStreamErrorIsOneToo()
    {
        var rig = new Rig();

        Assert.Throws<TradersPostConfigurationException>(() => rig.Open(options => options.QueueCapacity = 0, StreamSubscription.Quotes(new[] { "AAPL" })));
        Assert.Throws<TradersPostInvalidArgumentException>(() => StreamSubscription.Trading(orders: false, positions: false));
        Assert.Throws<TradersPostInvalidArgumentException>(() => StreamSubscription.Quotes(null!));
        Assert.True(typeof(TradersPostException).IsAssignableFrom(typeof(TradersPostStreamException)));

        await using var empty = rig.Open();
        await Assert.ThrowsAsync<TradersPostConfigurationException>(async () =>
        {
            await foreach (var _ in empty.ReadAllAsync())
            {
            }
        });
    }

    [Fact]
    public async Task TheGatewayIsNeverReadFromTheEnvironmentOnlyFromTheOption()
    {
        Environment.SetEnvironmentVariable("TRADERSPOST_GATEWAY_URL", "https://from-env.internal:9443");
        try
        {
            var rig = new Rig();
            await using var viaEnvironment = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }));
            rig.Read(viaEnvironment);
            Assert.Equal("wss://stream.example.test/stream/market", (await rig.Gateway.Next()).Url.ToString()); // the variable is ignored

            var other = new Rig();
            await using var viaOption = other.Open(options => options.GatewayUri = new Uri("wss://from-option.internal"), StreamSubscription.Quotes(new[] { "AAPL" }));
            other.Read(viaOption);
            Assert.Equal("wss://from-option.internal/stream/market", (await other.Gateway.Next()).Url.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("TRADERSPOST_GATEWAY_URL", null);
        }
    }

    [Fact]
    public async Task TheClientWebSocketAdapterSendsTheTicketAsABearerHeaderJoinsFramesAndReadsA4xxxCloseCode()
    {
        var port = FreePort();
        using var listener = new System.Net.HttpListener();
        listener.Prefixes.Add("http://127.0.0.1:" + port + "/stream/market/");
        listener.Start();

        string? authorization = null;
        string? query = null;
        var server = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            authorization = context.Request.Headers["Authorization"];
            query = context.Request.Url!.Query;
            var accepted = await context.AcceptWebSocketAsync("traderspost.v1");
            var socket = accepted.WebSocket;
            var first = System.Text.Encoding.UTF8.GetBytes("{\"type\":\"po");
            var second = System.Text.Encoding.UTF8.GetBytes("ng\"}");
            await socket.SendAsync(first, System.Net.WebSockets.WebSocketMessageType.Text, false, CancellationToken.None);
            await socket.SendAsync(second, System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
            var received = new byte[256];
            var result = await socket.ReceiveAsync(received, CancellationToken.None);
            Assert.Equal("{\"op\":\"ping\"}", System.Text.Encoding.UTF8.GetString(received, 0, result.Count));
            await socket.CloseAsync((System.Net.WebSockets.WebSocketCloseStatus)4503, "restart", CancellationToken.None);
        });

        await using var adapter = new ClientWebSocketAdapter();
        await adapter.ConnectAsync(new Uri("ws://127.0.0.1:" + port + "/stream/market/"), "traderspost.v1", "secret-ticket", CancellationToken.None);
        var frame = await adapter.ReceiveAsync();
        Assert.Equal("{\"type\":\"pong\"}", frame.Text);
        await adapter.SendAsync("{\"op\":\"ping\"}", CancellationToken.None);
        var closed = await adapter.ReceiveAsync();
        await server;

        Assert.Null(closed.Text);
        Assert.Equal(4503, closed.CloseCode);
        Assert.Equal("Bearer secret-ticket", authorization);
        Assert.True(string.IsNullOrEmpty(query)); // the ticket is never in the URL
    }

    [Fact]
    public async Task TheClientWebSocketAdapterReusesItsBufferForEveryMessageAndReadsLongMessagesAcrossFramesIntact()
    {
        var port = FreePort();
        using var listener = new System.Net.HttpListener();
        listener.Prefixes.Add("http://127.0.0.1:" + port + "/stream/market/");
        listener.Start();

        var small = "{\"type\":\"pong\"}";
        var long1 = "{\"pad\":\"" + new string('é', 20000) + "\"}";   // 40 KB of UTF-8: three frames, split inside a character
        var huge = "{\"pad\":\"" + new string('x', 600 * 1024) + "\"}";  // larger than the spill the socket keeps
        var texts = new[] { small, long1, small, huge, small, long1, small };
        var server = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            var accepted = await context.AcceptWebSocketAsync("traderspost.v1");

            foreach (var text in texts)
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(text);

                for (var offset = 0; offset < bytes.Length || offset == 0; offset += 10001)
                {
                    var count = Math.Min(10001, bytes.Length - offset);
                    await accepted.WebSocket.SendAsync(new ArraySegment<byte>(bytes, offset, count), System.Net.WebSockets.WebSocketMessageType.Text, offset + count >= bytes.Length, CancellationToken.None);

                    if (count == 0)
                    {
                        break;
                    }
                }
            }

            await accepted.WebSocket.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        });

        await using var adapter = new ClientWebSocketAdapter();
        await adapter.ConnectAsync(new Uri("ws://127.0.0.1:" + port + "/stream/market/"), "traderspost.v1", "t", CancellationToken.None);

        foreach (var text in texts)
        {
            Assert.Equal(text, (await adapter.ReceiveAsync()).Text);
        }

        Assert.Null((await adapter.ReceiveAsync()).Text);
        await server;
    }

    private static int FreePort()
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        return port;
    }

    private static string Fixture(string operation)
    {
        var directory = new System.IO.DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null && !System.IO.File.Exists(System.IO.Path.Combine(directory.FullName, "contract", "fixtures.json")))
        {
            directory = directory.Parent;
        }

        var fixtures = JsonDocument.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(directory!.FullName, "contract", "fixtures.json")));

        return JsonSerializer.Serialize(fixtures.RootElement.GetProperty("operations").GetProperty(operation).GetProperty("body"));
    }

    private static async Task<ClosedMessage> ClosedAfter(Reader messages) => Assert.IsType<ClosedMessage>(await messages.Skip(typeof(HelloMessage), typeof(GoodbyeMessage)).Next());

    [Fact]
    public async Task ThereIsAMinimumWaitBeforeAnyReconnectEvenAfterACleanOrAnImmediateCloseOrAGoodbyeOfZero()
    {
        var rig = new Rig();
        await using var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }));
        var messages = rig.Read(stream);

        var first = await rig.Gateway.Next();
        first.Close(1000); // a clean close, right after connecting
        var closed = await ClosedAfter(messages);
        Assert.True(closed.Reconnecting);
        Assert.True(closed.Delay >= TimeSpan.FromSeconds(1), "the wait is at least BaseBackoff: " + closed.Delay);

        await rig.Settle();
        rig.Clock.Advance(TimeSpan.FromSeconds(0.9));
        await rig.Settle();
        Assert.Equal(1, rig.Gateway.Count); // no tight loop

        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        var second = await rig.Gateway.Next();
        second.Push("""{"type":"goodbye","reason":"going_away","reconnect_after_ms":0}""");
        second.Close(4503);
        var again = await ClosedAfter(messages);
        Assert.True(again.Delay >= TimeSpan.FromSeconds(1), "a reconnect_after_ms of 0 still waits BaseBackoff: " + again.Delay);
    }

    [Fact]
    public async Task TheBackoffDoublesWithJitterAndStartsOverOnlyAfterAConnectionStayedUp()
    {
        var rig = new Rig();
        await using var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }));
        var messages = rig.Read(stream);
        var delays = new List<double>();

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var socket = await rig.Gateway.Next();
            socket.Close(1000);
            var closed = await ClosedAfter(messages);
            delays.Add(closed.Delay.TotalSeconds);
            await rig.Settle();
            rig.Clock.Advance(closed.Delay);
        }

        Assert.Equal(new[] { 1.5, 2.5, 4.5 }, delays); // 1, 2, 4 seconds plus 0.5 of BaseBackoff of jitter

        var stable = await rig.Gateway.Next();
        await rig.Settle();
        rig.Clock.Advance(TimeSpan.FromSeconds(31)); // up longer than StableAfter
        await rig.Settle();
        stable.Close(1000);

        Assert.Equal(1.5, (await ClosedAfter(messages)).Delay.TotalSeconds);
    }

    [Fact]
    public async Task ARateLimitedSessionOpenWaitsRetryAfterBeforeTheNextRequest()
    {
        var rig = new Rig
        {
            SessionError = new TradersPostRateLimitException("Slow down.", 429, "rate_limited", retryAfter: TimeSpan.FromSeconds(120)),
        };
        await using var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }));
        var messages = rig.Read(stream);

        var closed = await ClosedAfter(messages);
        Assert.True(closed.Delay >= TimeSpan.FromSeconds(120), closed.Delay.ToString());
        Assert.Equal(1, rig.Calls);

        await rig.Settle();
        rig.Clock.Advance(TimeSpan.FromSeconds(100));
        await rig.Settle();
        Assert.Equal(1, rig.Calls); // nothing before Retry-After

        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        await Rig.Until(() => rig.Calls == 2);
    }

    [Fact]
    public async Task AHostileRetryAfterIsHonouredForAtMostAnHour()
    {
        var rig = new Rig
        {
            SessionError = new TradersPostRateLimitException("Slow down.", 429, "rate_limited", retryAfter: TimeSpan.FromSeconds(315360000)),
        };
        await using var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }));
        var messages = rig.Read(stream);

        var closed = await ClosedAfter(messages);
        Assert.True(closed.Delay >= TimeSpan.FromHours(1) && closed.Delay < TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1), closed.Delay.ToString());
        Assert.Equal(1, rig.Calls);

        await rig.Settle();
        rig.Clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1));
        await Rig.Until(() => rig.Calls == 2);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(405)]
    [InlineData(410)]
    [InlineData(422)]
    public async Task ASessionRefusalThatRepeatingCannotFixEndsTheStreamAfterOneRequest(int status)
    {
        var rig = new Rig { SessionError = new TradersPostApiException("Refused.", status, "refused") };
        await using var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }));
        var messages = rig.Read(stream);

        var error = await Assert.ThrowsAsync<TradersPostStreamException>(async () =>
        {
            while (true)
            {
                await messages.Next();
            }
        });

        Assert.Equal(status, error.Status);
        Assert.Equal(1, rig.Calls);
    }

    [Fact]
    public async Task OneSessionIsOpenedForBothEndpointsOfAConnectAndAnEndpointNeverTakesTwoTicketsOfOne()
    {
        var rig = new Rig();
        await using var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }), StreamSubscription.Trading());
        var messages = rig.Read(stream);

        var one = await rig.Gateway.Next();
        var two = await rig.Gateway.Next();

        Assert.Equal(1, rig.Calls); // one request for two sockets
        Assert.Equal(new[] { "market-ticket-1", "trading-ticket-1" }, new[] { one.Ticket, two.Ticket }.OrderBy(ticket => ticket).ToArray());

        one.Close(1000);
        await Rig.Until(() => messages.Seen.OfType<ClosedMessage>().Any());
        await rig.Settle();
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        var third = await rig.Gateway.Next();

        Assert.Equal(2, rig.Calls); // the same endpoint needs a ticket of a new session
        Assert.EndsWith("-2", third.Ticket);
    }

    [Fact]
    public async Task AFailedRenewalWaitsBeforeItIsTriedAgainInsteadOfRepeatingAtEveryPing()
    {
        var rig = new Rig();
        await using var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }));
        var messages = rig.Read(stream);
        var socket = await rig.Gateway.Next();
        socket.Push(Hello); // expires in 15 minutes, renewed 3 minutes before
        await socket.NextSent();
        await rig.Settle();
        rig.SessionError = new TradersPostServerException("Unavailable.", 503, "unavailable", retryAfter: TimeSpan.FromSeconds(300));

        for (var elapsed = 0; elapsed < 14 * 60 && rig.Calls == 1; elapsed += 20)
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(20));
            await socket.NextSent();
            socket.Push("""{"type":"pong","id":"p"}""");
            await Rig.Until(() => socket.Backlog == 0);
            await Task.Delay(10);
        }

        Assert.Equal(2, rig.Calls); // the renewal was tried once and refused

        for (var tick = 0; tick < 3; tick++)
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(20));
            await socket.NextSent();
            socket.Push("""{"type":"pong","id":"p"}""");
            await Rig.Until(() => socket.Backlog == 0);
            await Task.Delay(10);
        }

        Assert.Equal(2, rig.Calls); // 60 s later: not again, Retry-After says 300 s
    }

    [Theory]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(405)]
    [InlineData(410)]
    public async Task AHandshakeRefusedWithA4xxThatRepeatingCannotFixEndsTheStreamAtOnce(int status)
    {
        var rig = new Rig();
        rig.Gateway.Refuse = status;
        await using var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }));
        var messages = rig.Read(stream);

        var error = await Assert.ThrowsAsync<TradersPostStreamException>(async () =>
        {
            while (true)
            {
                await messages.Next();
            }
        });

        Assert.Equal(StreamEndReason.HandshakeRefused, error.Reason);
        Assert.Equal(status, error.Status);
        Assert.Equal(1, rig.Gateway.Count);
        Assert.Equal(1, rig.Calls);
    }

    [Fact]
    public async Task AHandshakeRefusedWith401IsTriedOnceMoreWithAFreshSessionAndASecondRefusalInARowEndsTheStream()
    {
        var rig = new Rig();
        rig.Gateway.Refuse = 401;
        await using var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }));
        var messages = rig.Read(stream);

        var closed = await ClosedAfter(messages);
        Assert.True(closed.Reconnecting);
        Assert.Equal(1, rig.Gateway.Count);
        await rig.Settle();
        rig.Clock.Advance(closed.Delay);

        var error = await Assert.ThrowsAsync<TradersPostStreamException>(async () =>
        {
            while (true)
            {
                await messages.Next();
            }
        });

        Assert.Equal(401, error.Status);
        Assert.Equal(2, rig.Gateway.Count);
        Assert.Equal(2, rig.Calls); // the second attempt used a fresh session
    }

    [Fact]
    public async Task AConnectionThatReachedHelloGivesTheNext401ItsOneRetryAgain()
    {
        var rig = new Rig();
        rig.Gateway.Refuse = 401;
        await using var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }));
        var messages = rig.Read(stream);

        var refused = await ClosedAfter(messages); // the one retry is used
        rig.Gateway.Refuse = null;
        await rig.Settle();
        rig.Clock.Advance(refused.Delay);

        var connected = await rig.Gateway.Next();
        connected.Push(Hello); // reached hello: the count starts over
        await connected.NextSent();
        rig.Gateway.Refuse = 401;
        connected.Close(4503);
        var closed = await ClosedAfter(messages);
        await rig.Settle();
        rig.Clock.Advance(closed.Delay);
        await Rig.Until(() => rig.Gateway.Count == 3); // refused with 401 again

        var again = await ClosedAfter(messages);
        Assert.True(again.Reconnecting); // it still has its one retry
    }

    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    public async Task AHandshakeRefusedWith408Or429WaitsAndTriesAgain(int status)
    {
        var rig = new Rig();
        rig.Gateway.Refuse = status;
        await using var stream = rig.Open(StreamSubscription.Quotes(new[] { "AAPL" }));
        var messages = rig.Read(stream);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var closed = await ClosedAfter(messages);
            Assert.True(closed.Reconnecting);
            Assert.True(closed.Delay >= TimeSpan.FromSeconds(1));
            await rig.Settle();
            rig.Clock.Advance(closed.Delay);
            await Rig.Until(() => rig.Gateway.Count == attempt + 2);
        }
    }

    private sealed class Rig
    {
        private int sessions;
        private int calls;

        public Rig()
        {
            this.Clock = new ManualTimeProvider(Start);
            this.Gateway = new FakeGateway();
        }

        public ManualTimeProvider Clock { get; }

        public FakeGateway Gateway { get; }

        public Exception? SessionError { get; set; }

        /// <summary>False for a session with no trading endpoint, as for a token whose only account is TradersPost Paper (it lists that account with the quotes channel only).</summary>
        public bool TradingEndpoint { get; set; } = true;

        public int Sessions => Volatile.Read(ref this.sessions);

        /// <summary>The requests that opened (or tried to open) a session.</summary>
        public int Calls => Volatile.Read(ref this.calls);

        public static async Task Until(Func<bool> condition)
        {
            for (var attempt = 0; attempt < 400 && !condition(); attempt++)
            {
                await Task.Delay(10);
            }

            Assert.True(condition(), "The condition did not become true.");
        }

        public Task Settle() => Task.Delay(50);

        public TradersPostStream Open(params StreamSubscription[] subscriptions) => this.Open(_ => { }, subscriptions);

        public TradersPostStream Open(Action<StreamOptions> configure, params StreamSubscription[] subscriptions)
        {
            var client = Substitute.For<ITradersPostClient>();
            var resource = Substitute.For<IStreamingResource>();
            client.Streaming.Returns(resource);
            resource.OpenAsync(Arg.Any<CreateStreamingSessionInput?>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                Interlocked.Increment(ref this.calls);

                if (this.SessionError != null)
                {
                    return Task.FromException<StreamingSession>(this.SessionError);
                }

                var number = Interlocked.Increment(ref this.sessions);

                var trading = this.TradingEndpoint ? ",\"trading\":{\"url\":\"wss://stream.example.test/stream/trading\",\"ticket\":\"trading-ticket-%N%\",\"expires_at\":\"2026-01-02T15:05:05Z\"}" : string.Empty;
                var accounts = this.TradingEndpoint ? "[]" : "[{\"connection_account_id\":\"7e2b1c40-5a9d-4f6e-8c13-2d0a9b7e5f61\",\"mode\":\"paper\",\"broker_slug\":\"traderspost\",\"platform_broker_slug\":\"massive\",\"channels\":[\"quotes\"]}]";
                var json = "{\"subprotocol\":\"traderspost.v1\",\"endpoints\":{\"market\":{\"url\":\"wss://stream.example.test/stream/market\",\"ticket\":\"market-ticket-%N%\",\"expires_at\":\"2026-01-02T15:05:05Z\"}" + trading + "},\"accounts\":" + accounts + ",\"limits\":{\"max_connections\":2,\"max_subscriptions\":25,\"max_symbols\":100,\"max_message_bytes\":16384}}";

                return Task.FromResult(Newtonsoft.Json.JsonConvert.DeserializeObject<StreamingSession>(
                    json.Replace("%N%", number.ToString()),
                    new Newtonsoft.Json.JsonSerializerSettings { ConstructorHandling = Newtonsoft.Json.ConstructorHandling.AllowNonPublicDefaultConstructor })!);
            });

            var options = new StreamOptions { TimeProvider = this.Clock, SocketFactory = this.Gateway.Make, Jitter = () => 0.5 };

            foreach (var subscription in subscriptions)
            {
                options.Subscriptions.Add(subscription);
            }

            configure(options);

            return client.OpenStream(options);
        }

        public Reader Read(TradersPostStream stream) => new Reader(stream);
    }

    private sealed class Reader
    {
        private readonly Channel<StreamMessage> messages = Channel.CreateUnbounded<StreamMessage>();
        private readonly List<StreamMessage> seen = new List<StreamMessage>();
        private readonly Task pump;
        private Type[] skip = Array.Empty<Type>();

        public Reader(TradersPostStream stream)
        {
            this.pump = Task.Run(async () =>
            {
                try
                {
                    await foreach (var message in stream.ReadAllAsync())
                    {
                        lock (this.seen)
                        {
                            this.seen.Add(message);
                        }

                        await this.messages.Writer.WriteAsync(message);
                    }

                    this.messages.Writer.TryComplete();
                }
                catch (Exception exception)
                {
                    this.messages.Writer.TryComplete(exception);
                }
            });
        }

        public IReadOnlyList<StreamMessage> Seen
        {
            get
            {
                lock (this.seen)
                {
                    return this.seen.ToList();
                }
            }
        }

        public Reader Skip(params Type[] types)
        {
            this.skip = types;

            return this;
        }

        public async Task<StreamMessage> Next()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            while (true)
            {
                StreamMessage message;

                try
                {
                    message = await this.messages.Reader.ReadAsync(timeout.Token);
                }
                catch (ChannelClosedException exception) when (exception.InnerException != null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException).Throw();

                    throw;
                }

                if (!this.skip.Contains(message.GetType()))
                {
                    this.skip = Array.Empty<Type>();

                    return message;
                }
            }
        }

        public async Task Ended()
        {
            await this.pump.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class FakeGateway
    {
        private readonly Channel<FakeSocket> sockets = Channel.CreateUnbounded<FakeSocket>();
        private int count;

        public int Count => Volatile.Read(ref this.count);

        /// <summary>When set, a socket made now refuses the handshake with this HTTP status.</summary>
        public int? Refuse { get; set; }

        public IStreamSocket Make()
        {
            // The socket is handed to the test when it has connected, not when it was made: the stream connects it a moment after the
            // factory returns, and a test that read its url, subprotocol or ticket in between saw them empty (a race that only a slow runner hit).
            var socket = new FakeSocket(this.sockets.Writer, this.Refuse);
            Interlocked.Increment(ref this.count);

            return socket;
        }

        public async Task<FakeSocket> Next()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            return await this.sockets.Reader.ReadAsync(timeout.Token);
        }
    }

    private sealed class FakeSocket : IStreamSocket
    {
        private readonly ChannelWriter<FakeSocket> connected;
        private readonly Channel<StreamFrame> inbound = Channel.CreateUnbounded<StreamFrame>();
        private readonly Channel<string> sent = Channel.CreateUnbounded<string>();
        private int backlog;

        private readonly int? refuse;

        public FakeSocket(ChannelWriter<FakeSocket> connected, int? refuse = null)
        {
            this.connected = connected;
            this.refuse = refuse;
        }

        public Uri Url { get; private set; } = new Uri("about:blank");

        public string Subprotocol { get; private set; } = string.Empty;

        public string Ticket { get; private set; } = string.Empty;

        public bool Aborted { get; private set; }

        public int? ClosedWith { get; private set; }

        public int Backlog => Volatile.Read(ref this.backlog);

        public int SentCount => this.sent.Reader.Count;

        public Task ConnectAsync(Uri url, string subprotocol, string ticket, CancellationToken cancellationToken)
        {
            if (this.refuse is { } status)
            {
                throw new System.Net.Http.HttpRequestException("refused", null, (System.Net.HttpStatusCode)status);
            }

            this.Url = url;
            this.Subprotocol = subprotocol;
            this.Ticket = ticket;
            this.connected.TryWrite(this);

            return Task.CompletedTask;
        }

        public ValueTask SendAsync(string text, CancellationToken cancellationToken)
        {
            this.sent.Writer.TryWrite(text);

            return default;
        }

        public async ValueTask<StreamFrame> ReceiveAsync()
        {
            var frame = await this.inbound.Reader.ReadAsync();
            Interlocked.Decrement(ref this.backlog);

            return frame;
        }

        public Task CloseAsync(int code, string reason, CancellationToken cancellationToken)
        {
            this.ClosedWith = code;
            this.Close(code);

            return Task.CompletedTask;
        }

        public void Abort()
        {
            this.Aborted = true;
            this.Close(1006);
        }

        public ValueTask DisposeAsync() => default;

        public void Push(string text)
        {
            Interlocked.Increment(ref this.backlog);
            this.inbound.Writer.TryWrite(new StreamFrame(text, 0));
        }

        public void Close(int code)
        {
            Interlocked.Increment(ref this.backlog);
            this.inbound.Writer.TryWrite(new StreamFrame(null, code));
        }

        public async Task<string> NextSent()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            return await this.sent.Reader.ReadAsync(timeout.Token);
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object gate = new object();
        private readonly List<ManualTimer> timers = new List<ManualTimer>();
        private DateTimeOffset now;
        private long ticks;

        public ManualTimeProvider(DateTimeOffset start) => this.now = start;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow()
        {
            lock (this.gate)
            {
                return this.now;
            }
        }

        public override long GetTimestamp()
        {
            lock (this.gate)
            {
                return this.ticks;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);

            return timer;
        }

        public void Advance(TimeSpan span)
        {
            var target = this.GetUtcNow() + span;

            while (true)
            {
                ManualTimer? next;
                lock (this.gate)
                {
                    next = this.timers.Where(timer => timer.Due <= target).OrderBy(timer => timer.Due).FirstOrDefault();

                    if (next == null)
                    {
                        this.ticks += (target - this.now).Ticks;
                        this.now = target;

                        return;
                    }

                    this.ticks += (next.Due!.Value - this.now).Ticks;
                    this.now = next.Due!.Value;
                }

                next.Fire();
            }
        }

        internal void Add(ManualTimer timer)
        {
            lock (this.gate)
            {
                if (!this.timers.Contains(timer))
                {
                    this.timers.Add(timer);
                }
            }
        }

        internal void Remove(ManualTimer timer)
        {
            lock (this.gate)
            {
                this.timers.Remove(timer);
            }
        }
    }

    private sealed class ManualTimer : ITimer
    {
        private readonly ManualTimeProvider clock;
        private readonly TimerCallback callback;
        private readonly object? state;
        private TimeSpan period;

        public ManualTimer(ManualTimeProvider clock, TimerCallback callback, object? state)
        {
            this.clock = clock;
            this.callback = callback;
            this.state = state;
        }

        public DateTimeOffset? Due { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            this.period = period;

            if (dueTime == Timeout.InfiniteTimeSpan)
            {
                this.Due = null;
                this.clock.Remove(this);

                return true;
            }

            this.Due = this.clock.GetUtcNow() + dueTime;
            this.clock.Add(this);

            return true;
        }

        public void Fire()
        {
            if (this.period != Timeout.InfiniteTimeSpan && this.period > TimeSpan.Zero)
            {
                this.Due += this.period;
            }
            else
            {
                this.Due = null;
                this.clock.Remove(this);
            }

            this.callback(this.state);
        }

        public void Dispose() => this.clock.Remove(this);

        public ValueTask DisposeAsync()
        {
            this.Dispose();

            return default;
        }
    }
}
