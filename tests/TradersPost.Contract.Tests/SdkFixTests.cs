using System;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TradersPost;
using TradersPost.OAuth;
using TradersPost.Model;
using Xunit;

namespace TradersPost.Contract.Tests;

/// <summary>The token provider, the outcome the server says is unknown, and indented JSON of a model.</summary>
public class SdkFixTests
{
    private const string Id = "00000000-0000-4000-8000-000000000001";
    private const string Unknown = """{"code":"x","detail":"d","outcome_unknown": true}""";

    private static TradersPostClientOptions Options(Answering handler) => new TradersPostClientOptions { HttpClient = new HttpClient(handler), BaseUrl = "http://localhost" };

    private static TradersPostClient Client(int status, string body)
    {
        var options = Options(new Answering(status, body));
        options.Token = "t";

        return new TradersPostClient(options);
    }

    private static CreateOrderInput Order() => new CreateOrderInput(symbol: "AAPL", side: OrderSide.Buy, orderType: OrderType.Market);

    [Fact]
    public async Task TheTokenProviderIsAskedBeforeEveryRequestAndNothingIsCached()
    {
        var handler = new Answering(500, "{}");
        var calls = 0;
        var options = Options(handler);
        options.TokenProvider = _ => Task.FromResult(" token-" + ++calls + "\n");
        using var client = new TradersPostClient(options);

        await Assert.ThrowsAsync<TradersPostServerException>(() => client.Account.GetAsync());
        await Assert.ThrowsAsync<TradersPostServerException>(() => client.Account.GetAsync());

        Assert.Equal(new[] { "Bearer token-1", "Bearer token-2" }, handler.Tokens);
    }

    [Fact]
    public async Task AWriteAnsweredIdempotencyInProgressHasAnUnknownOutcomeAndNamesItsKey()
    {
        using var client = Client(409, """{"code":"idempotency_in_progress","detail":"d"}""");

        var write = await Assert.ThrowsAsync<TradersPostConflictException>(() => client.Strategies.EnableAsync(Id, idempotencyKey: "key-123"));

        Assert.True(write.OutcomeUnknown);
        Assert.False(write.Retryable);
        Assert.Equal("key-123", write.IdempotencyKey);
        Assert.False((await Assert.ThrowsAsync<TradersPostConflictException>(() => client.Strategies.PreviewEnableAsync(Id))).OutcomeUnknown);
        Assert.False((await Assert.ThrowsAsync<TradersPostConflictException>(() => client.Strategies.GetAsync(Id))).OutcomeUnknown);

        using var conflict = Client(409, """{"code":"conflict"}""");

        Assert.False((await Assert.ThrowsAsync<TradersPostConflictException>(() => conflict.Strategies.EnableAsync(Id))).OutcomeUnknown);
    }

    [Fact]
    public void ATokenAndAProviderTogetherAreRefused()
    {
        var options = Options(new Answering(200, "{}"));
        options.Token = "t";
        options.TokenProvider = _ => Task.FromResult("t");

        Assert.Throws<TradersPostConfigurationException>(() => new TradersPostClient(options));
    }

    [Fact]
    public async Task AProviderThatFailsOrAnswersNothingFailsTheWriteBeforeAnythingIsSent()
    {
        var cause = new InvalidOperationException("the store is locked");
        var providers = new List<Func<CancellationToken, Task<string>>>
        {
            _ => throw cause,
            _ => Task.FromException<string>(cause),
            _ => Task.FromResult<string>(null!),
            _ => Task.FromResult("  "),
            _ => Task.FromResult("secret\u0001value"),
        };

        foreach (var provider in providers)
        {
            var handler = new Answering(200, "{}");
            var options = Options(handler);
            options.TokenProvider = provider;
            using var client = new TradersPostClient(options);

            var error = await Assert.ThrowsAnyAsync<TradersPostConfigurationException>(() => client.Orders.CreateAsync(Id, Order()));

            Assert.False(error.OutcomeUnknown);
            Assert.Equal(0, handler.Requests);
            Assert.DoesNotContain("secret", error.ToString());
        }
    }

    [Theory]
    [InlineData(400)]
    [InlineData(422)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task TheServerSayingTheOutcomeIsUnknownMakesItSoOnAnyStatus(int status)
    {
        using var client = Client(status, Unknown);

        var write = await Assert.ThrowsAnyAsync<TradersPostException>(() => client.Orders.CreateAsync(Id, Order()));
        var read = await Assert.ThrowsAnyAsync<TradersPostException>(() => client.Account.GetAsync());

        Assert.True(write.OutcomeUnknown);
        Assert.False(write.Retryable);
        Assert.False(read.OutcomeUnknown);
    }

    [Theory]
    [InlineData(500, Unknown)]
    [InlineData(504, "{}")]
    [InlineData(0, "")]
    public async Task APreviewIsNeverOutcomeUnknown(int status, string body)
    {
        using var client = Client(status, body);

        var error = await Assert.ThrowsAnyAsync<TradersPostException>(() => client.Orders.PreviewCreateAsync(Id, Order()));

        Assert.False(error.OutcomeUnknown);
    }

    [Fact]
    public async Task ANullMemberOfAnOrderIsSentLikeOneLeftOutAndASettingKeepsItsNull()
    {
        var handler = new Answering(500, "{}");
        var options = Options(handler);
        options.Token = "t";
        using var client = new TradersPostClient(options);
        var left = Order();
        var unset = Order();
        unset.LimitPrice = null;
        var modify = new ModifyOrderInput { StopPrice = null };
        var settings = new UpdateStrategyInput { Quantity = null };

        await Assert.ThrowsAnyAsync<TradersPostException>(() => client.Orders.CreateAsync(Id, left));
        await Assert.ThrowsAnyAsync<TradersPostException>(() => client.Orders.CreateAsync(Id, unset));
        await Assert.ThrowsAnyAsync<TradersPostException>(() => client.Orders.ModifyAsync(Id, Id, body: modify));
        await Assert.ThrowsAnyAsync<TradersPostException>(() => client.Strategies.UpdateAsync(Id, body: settings));

        Assert.Equal(handler.Bodies[0], handler.Bodies[1]);
        Assert.DoesNotContain("stop_price", handler.Bodies[2]);
        Assert.Contains("\"quantity\":null", handler.Bodies[3]);
    }

    [Fact]
    public void AModelIsWrittenIndentedWhenAsked()
    {
        var model = new CreateStrategyInput(name: "Momentum");

        var json = JsonSerializer.Serialize(model, new JsonSerializerOptions { WriteIndented = true });

        Assert.Contains("\n  \"name\": \"Momentum\"", json.Replace("\r", string.Empty));
    }

    [Theory]
    [InlineData(422)]
    [InlineData(429)]
    [InlineData(500)]
    public async Task AWriteWhoseKeyTheApiKeptHasAnUnknownOutcomeAndIsNotRetryable(int status)
    {
        var handler = new Answering(status, "{}") { Kept = true };
        using var client = new TradersPostClient(With(handler));

        var write = await Assert.ThrowsAnyAsync<TradersPostApiException>(() => client.Strategies.EnableAsync(Id));

        Assert.True(write.OutcomeUnknown);
        Assert.False(write.Retryable);
        Assert.False((await Assert.ThrowsAnyAsync<TradersPostApiException>(() => client.Strategies.GetAsync(Id))).OutcomeUnknown);
    }

    [Fact]
    public async Task ARedirectIsAnErrorAndNotAnAnswer()
    {
        using var client = Client(307, "{}");

        var write = await Assert.ThrowsAsync<TradersPostApiException>(() => client.Strategies.EnableAsync(Id));

        Assert.Equal(307, write.Status);
        Assert.False(write.Retryable);
        Assert.False(write.OutcomeUnknown);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    public async Task APathValueThatWouldNameAnotherAddressIsRefusedWithNothingSent(string? value)
    {
        var handler = new Answering(200, "{}");
        using var client = new TradersPostClient(With(handler));

        await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(async () => await client.Orders.CancelAsync(Id, value!));
        await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(async () => await client.Positions.CloseAsync(Id, value!));
        await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(async () => await client.Positions.GetAsync(Id, value!));
        await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(async () => await client.Strategies.GetAsync(value!));

        Assert.Equal(0, handler.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task AnEmptyIdempotencyKeyIsReplacedByARandomOne(string key)
    {
        var handler = new Answering(500, "{}");
        using var client = new TradersPostClient(With(handler));

        await Assert.ThrowsAsync<TradersPostServerException>(() => client.Strategies.EnableAsync(Id, idempotencyKey: key));
        await Assert.ThrowsAsync<TradersPostServerException>(() => client.Strategies.EnableAsync(Id, options: new TradersPostRequestOptions { IdempotencyKey = key }));

        Assert.Equal(2, handler.Keys.Count);
        Assert.All(handler.Keys, sent => Assert.True(Guid.TryParse(sent, out _), sent));
    }

    [Fact]
    public async Task ASuccessThatIsNotJsonIsAnSdkErrorAndAWriteIsUnknown()
    {
        using var client = Client(200, "<html>ok</html>");

        var write = await Assert.ThrowsAsync<TradersPostApiException>(() => client.Strategies.EnableAsync(Id));

        Assert.Equal("invalid_response", write.Code);
        Assert.True(write.OutcomeUnknown);
        Assert.False((await Assert.ThrowsAsync<TradersPostApiException>(() => client.Account.GetAsync())).OutcomeUnknown);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHugeOrInfiniteTimeoutWaitsForTheAnswer(bool infinite)
    {
        var timeout = infinite ? Timeout.InfiniteTimeSpan : TimeSpan.MaxValue;
        var options = With(new Answering(500, "{}"));
        options.Timeout = timeout;
        using var client = new TradersPostClient(options);

        await Assert.ThrowsAsync<TradersPostServerException>(() => client.Account.GetAsync());
        await Assert.ThrowsAsync<TradersPostServerException>(() => client.Account.GetAsync(options: new TradersPostRequestOptions { Timeout = timeout }));
    }

    private static TradersPostClientOptions With(Answering handler)
    {
        var options = Options(handler);
        options.Token = "t";

        return options;
    }

    private const string RotateReplay = """{"dry_run":false,"result":{"applied":true,"replayed":true,"message":"This change was already applied."},"preview":null}""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReplayedRotationThatLeavesOutTheUrlIsAnErrorThatSaysToReadIt(bool withResponse)
    {
        var handler = new Answering(200, RotateReplay) { Replayed = true };
        using var client = new TradersPostClient(With(handler));

        var error = await Assert.ThrowsAsync<TradersPostApiException>(async () =>
        {
            if (withResponse)
            {
                await client.Strategies.RotateWebhookWithResponseAsync(Id, "rotate-1");
            }
            else
            {
                await client.Strategies.RotateWebhookAsync(Id, "rotate-1");
            }
        });

        Assert.Equal("secret_not_replayed", error.Code);
        Assert.False(error.OutcomeUnknown);
        Assert.False(error.Retryable);
        Assert.Equal("rotate-1", error.IdempotencyKey);
        Assert.Equal("req_replay", error.RequestId);
        Assert.Equal(200, error.Status);
        Assert.Equal("true", Assert.Single(error.Headers["Idempotent-Replayed"]));
        Assert.Contains("GetWebhookAsync", error.Message);
        Assert.Equal(1, handler.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARotationThatCarriesTheUrlReturnsItReplayedOrNot(bool replayed)
    {
        var handler = new Answering(200, """{"dry_run":false,"result":{"webhook_id":"wh_1","url":"https://example.test/hook"},"preview":null}""") { Replayed = replayed };
        using var client = new TradersPostClient(With(handler));

        Assert.Equal("https://example.test/hook", (await client.Strategies.RotateWebhookAsync(Id)).Url);
    }

    [Theory]
    [InlineData("rotate", "{\"dry_run\":false,\"result\":\"s3cret-value\"}")]
    [InlineData("webhook", "\"s3cret-value\"")]
    [InlineData("session", "\"s3cret-value\"")]
    public async Task AnAnswerThatHoldsASecretAndCannotBeReadKeepsNoneOfIt(string operation, string body)
    {
        using var client = Client(200, body);

        var error = await Assert.ThrowsAnyAsync<TradersPostApiException>(() => operation switch
        {
            "rotate" => client.Strategies.RotateWebhookAsync(Id),
            "webhook" => client.Strategies.GetWebhookAsync(Id),
            _ => client.Streaming.OpenAsync(),
        });

        Assert.Equal("invalid_response", error.Code);
        Assert.Null(error.Body);
        Assert.Contains("left out", error.Message);
        Assert.DoesNotContain("s3cret-value", error.ToString());
    }

    [Fact]
    public async Task AnyOtherAnswerThatCannotBeReadKeepsItsBodyAndTheMessageRepeatsNoneOfIt()
    {
        using var client = Client(200, "\"s3cret-value\"");

        var error = await Assert.ThrowsAnyAsync<TradersPostApiException>(() => client.Account.GetAsync());

        Assert.Equal("invalid_response", error.Code);
        Assert.Equal("\"s3cret-value\"", error.Body);
        Assert.DoesNotContain("s3cret-value", error.ToString());
    }

    [Fact]
    public void SerializingTheOAuthObjectsWritesNoSecretAndTheClientSecretIsStillRead()
    {
        var options = new TradersPost.OAuth.OAuthOptions { ClientId = "app", ClientSecret = "s3cret-value" };
        var request = new TradersPost.OAuth.AuthorizationRequest("https://example.test/authorize", "state", "v3rifier-value");

        foreach (var json in new[] { JsonSerializer.Serialize(options), Newtonsoft.Json.JsonConvert.SerializeObject(options) })
        {
            Assert.DoesNotContain("s3cret-value", json);
            Assert.Contains("app", json);
        }

        foreach (var json in new[] { JsonSerializer.Serialize(request), Newtonsoft.Json.JsonConvert.SerializeObject(request) })
        {
            Assert.DoesNotContain("v3rifier-value", json);
            Assert.Contains("state", json);
        }

        const string Stored = """{"ClientSecret":"s3cret-value"}""";
        Assert.Equal("s3cret-value", JsonSerializer.Deserialize<TradersPost.OAuth.OAuthOptions>(Stored)!.ClientSecret);
        Assert.Equal("s3cret-value", Newtonsoft.Json.JsonConvert.DeserializeObject<TradersPost.OAuth.OAuthOptions>(Stored)!.ClientSecret);
    }

    private const string Tokens = """{"access_token":"a2","token_type":"Bearer","refresh_token":"r2","expires_in":3600}""";

    [Fact]
    public async Task ARefreshCanceledBeforeItIsSentSendsNothing()
    {
        var sent = 0;
        using var oauth = new OAuthClient(new OAuthOptions { ClientId = "app-1", HttpClient = new HttpClient(new Replying(_ => { sent++; return Replying.Json(Tokens); })) });

        var refresh = oauth.RefreshAsync("r1", cancellationToken: new CancellationToken(true));

        Assert.True(refresh.IsCanceled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);
        Assert.Equal(0, sent);
    }

    [Fact]
    public async Task ARefreshThatWasSentIsReadToTheEndWhenItsCallerCancels()
    {
        using var caller = new CancellationTokenSource();
        using var oauth = new OAuthClient(new OAuthOptions
        {
            ClientId = "app-1",
            HttpClient = new HttpClient(new Replying(token =>
            {
                caller.Cancel();
                token.ThrowIfCancellationRequested();

                return Replying.Json(Tokens);
            })),
        });

        Assert.Equal("r2", (await oauth.RefreshAsync("r1", cancellationToken: caller.Token)).RefreshToken);
    }

    [Theory]
    [InlineData("no-such-charset")]
    [InlineData("\"\"")]
    public async Task AnAnswerInACharsetThatIsNotKnownLeavesAWriteOfUnknownOutcome(string charset)
    {
        using var client = new TradersPostClient(new TradersPostClientOptions
        {
            Token = "t",
            HttpClient = new HttpClient(new Replying(_ =>
            {
                var answer = Replying.Json("{}");
                answer.Content.Headers.ContentType!.CharSet = charset;

                return answer;
            })),
        });

        var write = await Assert.ThrowsAsync<TradersPostConnectionException>(() => client.Orders.CreateAsync(Guid.Parse(Id), Order(), idempotencyKey: "k-1"));

        Assert.True(write.OutcomeUnknown);
        Assert.False(write.Retryable);
        Assert.Equal("k-1", write.IdempotencyKey);
        await Assert.ThrowsAsync<TradersPostConnectionException>(() => client.Account.GetAsync());
    }

    [Theory]
    [InlineData("{\"code\":\"x\",\"errors\":[{\"field\":[1],\"message\":\"m\"}]}")]
    [InlineData("{\"code\":\"x\",\"errors\":[{\"code\":{}}]}")]
    [InlineData("{\"code\":\"x\",\"status\":99999999999999999999999}")]
    [InlineData("{\"code\":\"c\",\"required_scopes\":[null]}")]
    public async Task AnErrorAnswerOfAnotherShapeKeepsTheKeyOfAnOrder(string body)
    {
        foreach (var status in new[] { HttpStatusCode.BadGateway, HttpStatusCode.Conflict })
        {
            using var client = new TradersPostClient(new TradersPostClientOptions
            {
                Token = "t",
                HttpClient = new HttpClient(new Replying(_ => new HttpResponseMessage(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") })),
            });

            var error = await Assert.ThrowsAnyAsync<TradersPostApiException>(() => client.Orders.CreateAsync(Guid.Parse(Id), Order(), idempotencyKey: "k-1"));

            Assert.Equal("k-1", error.IdempotencyKey);
            Assert.Equal(body, error.Body);
            Assert.False(error.Retryable);

            if (status == HttpStatusCode.BadGateway)
            {
                Assert.True(error.OutcomeUnknown);
            }
        }
    }

    [Fact]
    public async Task AConflictWhoseCodeIsNoTextLeavesAnOrderOfUnknownOutcome()
    {
        const string body = "{\"type\":\"about:blank\",\"title\":\"t\",\"status\":409,\"detail\":\"d\",\"code\":5,\"request_id\":\"r\",\"errors\":[],\"required_scopes\":[]}";
        using var client = new TradersPostClient(new TradersPostClientOptions
        {
            Token = "t",
            HttpClient = new HttpClient(new Replying(_ => new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/problem+json") })),
        });

        var error = await Assert.ThrowsAsync<TradersPostConflictException>(() => client.Orders.CreateAsync(Guid.Parse(Id), Order(), idempotencyKey: "k-1"));

        Assert.True(error.OutcomeUnknown);
        Assert.False(error.Retryable);
        Assert.Equal("k-1", error.IdempotencyKey);
    }

    [Fact]
    public async Task ACallCanceledWhileItsTokenWasFetchedIsNotSent()
    {
        var sent = 0;
        using var caller = new CancellationTokenSource();
        using var client = new TradersPostClient(new TradersPostClientOptions
        {
            TokenProvider = _ =>
            {
                caller.Cancel();

                return Task.FromResult("t");
            },
            HttpClient = new HttpClient(new Replying(_ => { sent++; return Replying.Json("{}"); })),
        });

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.Orders.CreateAsync(Guid.Parse(Id), Order(), cancellationToken: caller.Token));

        Assert.IsNotType<TradersPostCanceledException>(error);
        Assert.Equal(0, sent);
    }

    [Fact]
    public async Task ARefusedConnectionOfTheCallersOwnClientDoesNotSayAWriteWasNotSent()
    {
        var reached = 0;
        // A client that repeats by itself: the first attempt reaches the server, the second finds nobody.
        var retrying = new Replying(_ => throw (reached++ == 0
            ? new IOException("reset")
            : new HttpRequestException("refused", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused))));
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(new Twice(retrying)) });

        var write = await Assert.ThrowsAsync<TradersPostConnectionException>(() => client.Orders.CreateAsync(Guid.Parse(Id), Order(), idempotencyKey: "k-1"));

        Assert.Equal(1, reached - 1);
        Assert.True(write.OutcomeUnknown);
        Assert.False(write.Retryable);
        Assert.Equal("k-1", write.IdempotencyKey);
    }

    [Fact]
    public async Task ARefusedConnectionOfTheSdksOwnClientSaysAWriteWasNotSent()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", BaseUrl = "http://127.0.0.1:" + port });

        var write = await Assert.ThrowsAsync<TradersPostConnectionException>(() => client.Orders.CreateAsync(Guid.Parse(Id), Order(), idempotencyKey: "k-1"));

        Assert.False(write.OutcomeUnknown);
        Assert.True(write.Retryable);
    }

    // The members of the update inputs that cannot be null; every other one must send a null it was given, which is how a PATCH clears it.
    private static readonly HashSet<string> NotNullable = new HashSet<string>(
        ("allow_add_to_position allow_any_ticker allow_auto_submit allow_batch_signals allow_entry_extended_hours allow_exit_extended_hours allow_exit_outside_trading_windows " +
        "allow_live_trading auto_submit cancel_enabled defaults ignore_exits invert_puts retry_failed_to_plan sides_isolated sides_swapping_enabled subtract_exit_quantity " +
        "trade_locking_enabled use_fractional_quantity use_signal_contract use_signal_entry_bid_ask_spread_filter use_signal_entry_cancel_after use_signal_entry_order_type " +
        "use_signal_entry_price use_signal_entry_reject_after use_signal_entry_time_in_force use_signal_exit_bid_ask_spread_filter use_signal_exit_cancel_after " +
        "use_signal_exit_order_type use_signal_exit_price use_signal_exit_reject_after use_signal_exit_time_in_force use_signal_quantity use_signal_settings " +
        "use_signal_stop_loss use_signal_take_profit").Split(' '));

    [Theory]
    [InlineData(typeof(UpdateStrategyInput), 62, "name")]
    [InlineData(typeof(UpdateSubscriptionInput), 61, "")]
    [InlineData(typeof(UpdateTradeInput), 57, "")]
    [InlineData(typeof(ModifyOrderInput), 6, "time_in_force")]
    public void EveryNullableMemberOfAnUpdateSendsTheNullItWasGiven(Type type, int atLeast, string alsoNotNullable)
    {
        var members = type.GetProperties()
            .Select(property => (property, name: property.GetCustomAttribute<System.Runtime.Serialization.DataMemberAttribute>()?.Name))
            .Where(member => member.name != null && !NotNullable.Contains(member.name) && member.name != alsoNotNullable)
            .ToList();
        var missed = new List<string>();

        Assert.True(members.Count >= atLeast, members.Count + " members");

        foreach (var (property, name) in members)
        {
            var assigned = Activator.CreateInstance(type, nonPublic: true)!;
            property.SetValue(assigned, null);
            var expected = "\"" + name + "\":null";
            var read = "{" + expected + "}";

            foreach (var written in new[]
            {
                JsonSerializer.Serialize(assigned, type),
                Newtonsoft.Json.JsonConvert.SerializeObject(assigned),
                JsonSerializer.Serialize(JsonSerializer.Deserialize(read, type), type),
                Newtonsoft.Json.JsonConvert.SerializeObject(Newtonsoft.Json.JsonConvert.DeserializeObject(read, type)),
            })
            {
                if (!written.Contains(expected))
                {
                    missed.Add(name!);

                    break;
                }
            }
        }

        Assert.Empty(missed);
        var untouched = Activator.CreateInstance(type, nonPublic: true)!;
        Assert.Equal("{}", JsonSerializer.Serialize(untouched, type));
        Assert.Equal("{}", Newtonsoft.Json.JsonConvert.SerializeObject(untouched));
    }

    [Fact]
    public void AnEnumOfAnUpdateThatWasGivenAValueIsWritten()
    {
        var input = Newtonsoft.Json.JsonConvert.DeserializeObject<UpdateStrategyInput>("""{"expiration_type":"leaps"}""")!;

        Assert.Contains("\"expiration_type\":\"leaps\"", JsonSerializer.Serialize(input));
        Assert.Contains("\"expiration_type\":\"leaps\"", Newtonsoft.Json.JsonConvert.SerializeObject(input));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"code\":")]
    [InlineData("<html>conflict</html>")]
    [InlineData("{}")]
    public async Task AConflictWithNoCodeThatCanBeReadLeavesAWriteOfUnknownOutcome(string body)
    {
        using var client = new TradersPostClient(new TradersPostClientOptions
        {
            Token = "t",
            HttpClient = new HttpClient(new Replying(_ => new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent(body) })),
        });

        var write = await Assert.ThrowsAsync<TradersPostConflictException>(() => client.Orders.CreateAsync(Guid.Parse(Id), Order(), idempotencyKey: "k-1"));

        Assert.True(write.OutcomeUnknown);
        Assert.False(write.Retryable);
        Assert.Equal("k-1", write.IdempotencyKey);
    }

    private sealed class Twice : DelegatingHandler
    {
        public Twice(HttpMessageHandler inner)
            : base(inner)
        {
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            try
            {
                return await base.SendAsync(request, cancellationToken);
            }
            catch (IOException)
            {
                return await base.SendAsync(request, cancellationToken);
            }
        }
    }

    private const string TokenAnswer = """{"access_token":"a2","refresh_token":"r2","token_type":"Bearer","expires_in":3600}""";

    /// <summary>A body that hands out what it is given and then breaks, as a connection does.</summary>
    private sealed class Broken : System.IO.MemoryStream
    {
        public Broken(byte[] bytes)
            : base(bytes)
        {
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            this.Position < this.Length ? base.ReadAsync(buffer, cancellationToken) : ValueTask.FromException<int>(new System.IO.IOException("reset"));
    }

    private static HttpResponseMessage Answer(int status, System.IO.Stream body, string? encoding = null)
    {
        var answer = new HttpResponseMessage((HttpStatusCode)status) { Content = new StreamContent(body) };
        answer.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");

        if (encoding != null)
        {
            answer.Content.Headers.TryAddWithoutValidation("Content-Encoding", encoding);
        }

        return answer;
    }

    private static byte[] Gzipped(string text)
    {
        using var packed = new System.IO.MemoryStream();

        using (var gzip = new System.IO.Compression.GZipStream(packed, System.IO.Compression.CompressionMode.Compress))
        {
            gzip.Write(System.Text.Encoding.UTF8.GetBytes(text));
        }

        return packed.ToArray();
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("deflate")]
    [InlineData("br")]
    [InlineData("x-unknown")]
    public async Task AnErrorWhoseBodyCannotBeUnpackedLeavesAWriteOfUnknownOutcome(string encoding)
    {
        var cut = Gzipped("""{"code":"server_error","outcome_unknown":true}""").Take(15).ToArray();

        foreach (var status in new[] { 408, 409, 500, 502, 503, 504 })
        {
            foreach (var body in new[] { Array.Empty<byte>(), System.Text.Encoding.UTF8.GetBytes("plain text"), cut })
            {
                using var client = new TradersPostClient(new TradersPostClientOptions
                {
                    Token = "t",
                    HttpClient = new HttpClient(new Replying(_ =>
                    {
                        var answer = Answer(status, new System.IO.MemoryStream(body), encoding);
                        answer.Headers.TryAddWithoutValidation("Retry-After", "1");

                        return answer;
                    })),
                });

                var error = await Assert.ThrowsAnyAsync<TradersPostException>(() => client.Strategies.CreateAsync(new CreateStrategyInput("s"), idempotencyKey: "k-1"));

                Assert.True(error.OutcomeUnknown, status + " " + body.Length);
                Assert.False(error.Retryable, status + " " + body.Length);
                Assert.Equal("k-1", error.IdempotencyKey);
            }
        }
    }

    [Fact]
    public async Task ABodyThatAClientOfTheCallerFailsToUnpackIsAnErrorOfTheSdk()
    {
        using var client = new TradersPostClient(new TradersPostClientOptions
        {
            Token = "t",
            HttpClient = new HttpClient(new Replying(_ => Answer(200, new System.IO.Compression.GZipStream(new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes("plain text")), System.IO.Compression.CompressionMode.Decompress)))),
        });

        await Assert.ThrowsAsync<TradersPostConnectionException>(() => client.Account.GetAsync());
        var write = await Assert.ThrowsAsync<TradersPostConnectionException>(() => client.Orders.CreateAsync(Guid.Parse(Id), Order(), idempotencyKey: "k-1"));
        Assert.True(write.OutcomeUnknown);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWholeTokenAnswerIsKeptWhenTheConnectionThenBreaks(bool packed)
    {
        using var oauth = new OAuthClient(new OAuthOptions
        {
            ClientId = "app-1",
            HttpClient = new HttpClient(new Replying(_ => Answer(200, packed
                ? new System.IO.Compression.GZipStream(new Broken(Gzipped(TokenAnswer)), System.IO.Compression.CompressionMode.Decompress)
                : new Broken(System.Text.Encoding.UTF8.GetBytes(TokenAnswer))))),
        });

        Assert.Equal("r2", (await oauth.RefreshAsync("r1")).RefreshToken);
        Assert.Equal("r2", (await oauth.ExchangeAsync("code", "https://example.test/callback", new string('v', 43))).RefreshToken);
    }

    [Fact]
    public async Task ATokenAnswerCutInsideOrNotUnpackableIsAnErrorOfTheSdk()
    {
        var bodies = new System.IO.Stream[]
        {
            new Broken(System.Text.Encoding.UTF8.GetBytes(TokenAnswer[..^1])),
            new System.IO.Compression.GZipStream(new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes("plain text")), System.IO.Compression.CompressionMode.Decompress),
        };

        foreach (var body in bodies)
        {
            using var oauth = new OAuthClient(new OAuthOptions { ClientId = "app-1", HttpClient = new HttpClient(new Replying(_ => Answer(200, body))) });

            await Assert.ThrowsAsync<TradersPostConnectionException>(() => oauth.RefreshAsync("r1"));
        }
    }

    private sealed class Replying : HttpMessageHandler
    {
        private readonly Func<CancellationToken, HttpResponseMessage> reply;

        public Replying(Func<CancellationToken, HttpResponseMessage> reply) => this.reply = reply;

        internal static HttpResponseMessage Json(string body) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(this.reply(cancellationToken));
    }

    private sealed class Failing : HttpMessageHandler
    {
        private readonly Exception exception;

        public Failing(Exception exception) => this.exception = exception;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromException<HttpResponseMessage>(this.exception);
    }

    [Fact]
    public async Task AClientThatFailsAWriteWithAnyExceptionLeavesAnUnknownOutcomeAndItsKey()
    {
        foreach (var thrown in new Exception[] { new InvalidOperationException("s3cret-value"), new TradersPostInvalidArgumentException("s3cret-value", "x"), new TradersPostConnectionException("s3cret-value") })
        {
            using var client = new TradersPostClient(new TradersPostClientOptions { HttpClient = new HttpClient(new Failing(thrown)), BaseUrl = "http://localhost", Token = "t" });

            var error = await Assert.ThrowsAsync<TradersPostConnectionException>(() => client.Orders.CreateAsync(Guid.Parse(Id), Order(), idempotencyKey: "k-1"));

            Assert.True(error.OutcomeUnknown);
            Assert.False(error.Retryable);
            Assert.Equal("k-1", error.IdempotencyKey);
            Assert.DoesNotContain("s3cret-value", error.ToString());
            Assert.Contains(thrown.GetType().Name, error.Message);
            Assert.Same(thrown, await Record.ExceptionAsync(() => client.Account.GetAsync()));
        }
    }

    [Theory]
    [InlineData("{}", false, false)]
    [InlineData("""{"url":""}""", false, false)]
    [InlineData("""{"url":null}""", false, false)]
    [InlineData("null", false, false)]
    [InlineData("""{"url":""}""", true, true)]
    [InlineData("""{"applied":true,"replayed":true,"message":"m"}""", false, true)]
    public async Task ARotationWithoutAUsableUrlIsNeverASuccess(string result, bool replayed, bool already)
    {
        var handler = new Answering(200, "{\"dry_run\":false,\"result\":" + result + ",\"preview\":null}") { Replayed = replayed };
        var options = Options(handler);
        options.Token = "t";
        using var client = new TradersPostClient(options);

        var error = await Assert.ThrowsAnyAsync<TradersPostApiException>(() => client.Strategies.RotateWebhookAsync(Guid.Parse(Id), idempotencyKey: "k-1"));

        Assert.Equal("secret_not_replayed", error.Code);
        Assert.False(error.OutcomeUnknown);
        Assert.False(error.Retryable);
        Assert.Equal("k-1", error.IdempotencyKey);
        Assert.Equal(already, error.Message.Contains("already"));
        Assert.Contains("GetWebhookAsync", error.Message);
    }

    [Fact]
    public async Task WhatTheCallbackThrowsIsNotKeptForASecretOperation()
    {
        using var client = Client(200, """{"dry_run":false,"result":{"url":"https://example.test/hook"},"preview":null}""");
        var call = new TradersPostRequestOptions { OnResponse = _ => throw new InvalidOperationException("s3cret-value") };

        var error = await Assert.ThrowsAsync<TradersPostConnectionException>(() => client.Strategies.RotateWebhookAsync(Guid.Parse(Id), idempotencyKey: "k-1", options: call));

        Assert.Null(error.InnerException);
        Assert.DoesNotContain("s3cret-value", error.ToString());
        Assert.Contains("InvalidOperationException", error.Message);
    }

    [Fact]
    public void AProblemReadFromJsonKeepsEachErrorAsItsOwnKindThroughARoundTrip()
    {
        const string Json = """{"type":"about:blank","title":"Invalid","status":422,"code":"validation_failed","detail":"d","request_id":"r","errors":[{"field":"quantity","message":"must be positive"},{"code":"missing_ticker","title":"No ticker","description":null}]}""";

        static void Check(Problem problem)
        {
            Assert.Equal(2, problem.Errors.Count);
            Assert.Equal("must be positive", problem.Errors[0].GetFieldError().Message);
            Assert.Equal("missing_ticker", problem.Errors[1].GetSignalError().Code);
        }

        var read = JsonSerializer.Deserialize<Problem>(Json)!;
        Check(read);
        Check(JsonSerializer.Deserialize<Problem>(JsonSerializer.Serialize(read))!);
        var other = Newtonsoft.Json.JsonConvert.DeserializeObject<Problem>(Json)!;
        Check(other);
        Check(Newtonsoft.Json.JsonConvert.DeserializeObject<Problem>(Newtonsoft.Json.JsonConvert.SerializeObject(other))!);
    }

    [Fact]
    public async Task ATokenProviderThatNeverAnswersIsATimeoutOfTheCallWithNothingSent()
    {
        var handler = new Answering(200, "{}");
        var options = Options(handler);
        options.Timeout = TimeSpan.FromMilliseconds(200);
        options.TokenProvider = _ => new TaskCompletionSource<string>().Task;
        using var client = new TradersPostClient(options);

        var read = await Assert.ThrowsAsync<TradersPostTimeoutException>(() => client.Account.GetAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        var write = await Assert.ThrowsAsync<TradersPostTimeoutException>(() => client.Orders.CreateAsync(Guid.Parse(Id), Order(), idempotencyKey: "k-1").WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.True(read.Retryable);
        Assert.True(write.Retryable);
        Assert.False(write.OutcomeUnknown);
        Assert.Equal("k-1", write.IdempotencyKey);
        Assert.Contains("nothing was sent", write.Message);
        Assert.Equal(0, handler.Requests);

        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        options.Timeout = TimeSpan.FromSeconds(30);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.Account.GetAsync(cancel.Token).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void AnAsyncVoidCallbackIsRefusedWhereItIsGiven()
    {
        static async void Log(TradersPostResponseInfo info) => await Task.Yield();
        Action<TradersPostResponseInfo> fine = _ => { };

        foreach (var callback in new Action<TradersPostResponseInfo>[] { Log, async _ => await Task.Yield(), fine + Log })
        {
            var error = Assert.Throws<ArgumentException>(() => new TradersPostRequestOptions { OnResponse = callback });
            Assert.Contains("synchronous", error.Message);
        }

        Assert.NotNull(new TradersPostRequestOptions { OnResponse = fine }.OnResponse);
        Assert.Null(new TradersPostRequestOptions { OnResponse = null }.OnResponse);
        Assert.Throws<ArgumentException>(() => new TradersPost.Streaming.StreamOptions { ConfigureWebSocket = async _ => await Task.Yield() });
        Assert.Throws<ArgumentException>(() => new TradersPost.Streaming.ClientWebSocketAdapter(async _ => await Task.Yield()));
        var services = new ServiceCollection();
        Assert.Throws<ArgumentException>(() => services.AddTradersPost(async (TradersPostClientOptions _) => await Task.Yield()));
        Assert.Throws<ArgumentException>(() => services.AddTradersPost(async (IServiceProvider _, TradersPostClientOptions _) => await Task.Yield()));
    }

    // Decided on purpose: the app that asked gets the values, in the objects and in their JSON; only ToString() hides them.
    [Fact]
    public void TheWebhookUrlAndTheStreamTicketAreInJsonAndNotInToString()
    {
        var hook = Newtonsoft.Json.JsonConvert.DeserializeObject<WebhookUrl>("""{"url":"https://example.test/s3cret-hook"}""")!;
        var endpoint = Newtonsoft.Json.JsonConvert.DeserializeObject<StreamingEndpoint>("""{"url":"wss://example.test/stream","ticket":"s3cret-ticket","expires_at":"2099-01-02T15:05:05Z"}""")!;

        Assert.Contains("s3cret-hook", JsonSerializer.Serialize(hook));
        Assert.DoesNotContain("s3cret-hook", hook.ToString());
        Assert.Contains("s3cret-ticket", JsonSerializer.Serialize(endpoint));
        Assert.DoesNotContain("s3cret-ticket", endpoint.ToString());
    }

    private sealed class Answering : HttpMessageHandler
    {
        private readonly int status;
        private readonly string body;

        public Answering(int status, string body)
        {
            this.status = status;
            this.body = body;
        }

        public List<string> Tokens { get; } = new List<string>();

        public int Requests { get; private set; }

        public List<string> Keys { get; } = new List<string>();

        public bool Kept { get; init; }

        public bool Replayed { get; init; }

        public List<string> Bodies { get; } = new List<string>();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.Bodies.Add(request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            this.Requests++;

            if (request.Headers.TryGetValues("Idempotency-Key", out var keys))
            {
                this.Keys.AddRange(keys);
            }

            this.Tokens.Add(request.Headers.Authorization?.ToString() ?? string.Empty);

            if (this.status == 0)
            {
                throw new HttpRequestException("reset");
            }

            var response = new HttpResponseMessage((HttpStatusCode)this.status) { Content = new StringContent(this.body, Encoding.UTF8, "application/json") };

            if (this.Kept)
            {
                response.Headers.Add("Idempotency-Key-Kept", "true");
            }

            if (this.Replayed)
            {
                response.Headers.Add("Idempotent-Replayed", "true");
                response.Headers.Add("X-Request-Id", "req_replay");
            }

            return response;
        }
    }
}
