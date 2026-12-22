using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TradersPost;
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

        public List<string> Bodies { get; } = new List<string>();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.Bodies.Add(request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            this.Requests++;
            this.Tokens.Add(request.Headers.Authorization?.ToString() ?? string.Empty);

            if (this.status == 0)
            {
                throw new HttpRequestException("reset");
            }

            return new HttpResponseMessage((HttpStatusCode)this.status) { Content = new StringContent(this.body, Encoding.UTF8, "application/json") };
        }
    }
}
