using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using TradersPost.Model;
using TradersPost.Streaming;
using Xunit;

namespace TradersPost.Contract.Tests;

// Runs the client against the mock TradersPost API (contract/server.js). Set CONTRACT_BASE_URL to its address;
// without it the tests are skipped, so a plain local test run stays green. CI sets it and fails if it is missing.
// The tests with a stub handler need no mock and always run.
[Collection("contract")]
public class ContractTests
{
    private const string Token = "contract-test-token";
    private static readonly HttpClient Http = new HttpClient();
    private const string StrategyId = "5b1f0c3e-6d2a-4e8b-9a47-0c1d2e3f4a5b";

    private static string BaseUrl()
    {
        var url = Environment.GetEnvironmentVariable("CONTRACT_BASE_URL");
        Skip.If(string.IsNullOrEmpty(url), "CONTRACT_BASE_URL is not set: start `node contract/server.js 8089` and set it to run the contract tests");
        return url!.TrimEnd('/');
    }

    private static TradersPostClient NewClient(string baseUrl, string token = Token) =>
        new TradersPostClient(new TradersPostClientOptions { Token = token, BaseUrl = baseUrl });

    private static string Scenario(int status) => "00000000-0000-0000-0000-000000000" + status.ToString("000");

    private static JsonElement Get(string baseUrl, string path)
    {
        var body = Http.GetStringAsync(baseUrl + path).GetAwaiter().GetResult();
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    [SkippableFact]
    public async Task AccountGetWithTheRightTokenParsesTheAccount()
    {
        var baseUrl = BaseUrl();
        Get(baseUrl, "/__reset");

        var account = await NewClient(baseUrl).Account.GetAsync();

        Assert.Equal("9a4c2e17-3d58-4b60-a1f9-7c0e5d8b3a26", account.Id);
        Assert.Equal("Wage Capital", account.Name);
        Assert.True(account.IsActive);
        Assert.Equal("America/New_York", account.Timezone);

        var seen = Get(baseUrl, "/__requests");
        Assert.Equal(1, seen.GetArrayLength());
        Assert.Equal("Bearer " + Token, seen[0].GetProperty("headers").GetProperty("authorization").GetString());
        Assert.StartsWith("traderspost-dotnet/", seen[0].GetProperty("headers").GetProperty("user-agent").GetString());
        Assert.False(seen[0].GetProperty("headers").TryGetProperty("idempotency-key", out _), "a read carries no Idempotency-Key");
    }

    [SkippableFact]
    public async Task AWrongTokenThrowsTheAuthenticationExceptionWithTheProblem()
    {
        var baseUrl = BaseUrl();
        Get(baseUrl, "/__reset");

        var error = await Assert.ThrowsAsync<TradersPostAuthenticationException>(() => NewClient(baseUrl, "wrong-token").Account.GetAsync());

        Assert.Equal(401, error.Status);
        Assert.Equal("invalid_token", error.Code);
        Assert.Equal("The access token is not valid.", error.Message);
        Assert.Equal("7a37f7ba-9385-4701-98a5-f0f9de716dcf", error.RequestId);
        Assert.Equal("invalid_token", error.Problem!.Code);
        Assert.False(error.Retryable);
        Assert.Equal(1, Get(baseUrl, "/__requests").GetArrayLength());
    }

    [SkippableFact]
    public async Task StrategiesEnableSendsTheGivenIdempotencyKeyAndParsesTheResult()
    {
        var baseUrl = BaseUrl();
        Get(baseUrl, "/__reset");

        var enabled = await NewClient(baseUrl).Strategies.EnableAsync(StrategyId, "key-123");

        Assert.True(enabled.Enabled);
        Assert.True(enabled.Changed);

        var seen = Get(baseUrl, "/__requests");
        Assert.Equal(1, seen.GetArrayLength());
        Assert.Equal("POST", seen[0].GetProperty("method").GetString());
        Assert.Equal("/v1/strategies/" + StrategyId + "/enable", seen[0].GetProperty("path").GetString());
        Assert.Equal("key-123", seen[0].GetProperty("headers").GetProperty("idempotency-key").GetString());
        Assert.False(seen[0].GetProperty("query").TryGetProperty("dry_run", out _));
    }

    [SkippableFact]
    public async Task AWriteWithoutAKeyGetsARandomIdempotencyKeyForEveryCall()
    {
        var baseUrl = BaseUrl();
        Get(baseUrl, "/__reset");
        var client = NewClient(baseUrl);

        await client.Strategies.EnableAsync(StrategyId);
        await client.Strategies.EnableAsync(StrategyId);

        var seen = Get(baseUrl, "/__requests");
        var first = seen[0].GetProperty("headers").GetProperty("idempotency-key").GetString();
        var second = seen[1].GetProperty("headers").GetProperty("idempotency-key").GetString();
        Assert.True(Guid.TryParse(first, out _));
        Assert.True(Guid.TryParse(second, out _));
        Assert.NotEqual(first, second);
    }

    [SkippableFact]
    public async Task PreviewEnableAsksForADryRunAndAnswersThePreview()
    {
        var baseUrl = BaseUrl();
        Get(baseUrl, "/__reset");

        var preview = await NewClient(baseUrl).Strategies.PreviewEnableAsync(StrategyId);

        Assert.Single(preview.WouldChange);
        Assert.Equal("b80bb774-0288-4fda-81f2-01890375a60c", preview.WouldChange[0].Id.ToString());
        Assert.Equal("Momentum", preview.WouldChange[0].Name);

        var seen = Get(baseUrl, "/__requests");
        Assert.Equal(1, seen.GetArrayLength());
        Assert.Equal("POST", seen[0].GetProperty("method").GetString());
        Assert.Equal("/v1/strategies/" + StrategyId + "/enable", seen[0].GetProperty("path").GetString());
        Assert.Equal("true", seen[0].GetProperty("query").GetProperty("dry_run").GetString());
    }

    [SkippableFact]
    public async Task StrategiesListAllWalksEveryPageFollowingTheCursor()
    {
        var baseUrl = BaseUrl();
        Get(baseUrl, "/__reset");

        var ids = new List<string>();
        await foreach (var strategy in NewClient(baseUrl).Strategies.ListAllAsync(limit: 1))
        {
            ids.Add(strategy.Id.ToString());
        }

        Assert.Equal(new[] { "8f0c2b6e-4a1d-4f7e-9c35-2d1e7a9b0c11", "3b1f6c0a-7d24-4e8b-9a52-6c0d1e4f8a77" }, ids);

        var seen = Get(baseUrl, "/__requests");
        Assert.Equal(2, seen.GetArrayLength());
        Assert.Equal("1", seen[0].GetProperty("query").GetProperty("limit").GetString());
        Assert.False(seen[0].GetProperty("query").TryGetProperty("cursor", out _));
        Assert.Equal("page2", seen[1].GetProperty("query").GetProperty("cursor").GetString());
    }

    [SkippableFact]
    public async Task StrategiesListParsesAnEnumTheApiAnswersWithNullAsNull()
    {
        var baseUrl = BaseUrl();
        Get(baseUrl, "/__reset");

        // The mock's strategies answer `option_type: null` and `intrinsic_value: null` (a strategy that trades no options), which is a
        // required property whose schema is `oneOf: [enum, null]`; the model has to hold it as null instead of failing to read it.
        var strategies = (await NewClient(baseUrl).Strategies.ListAsync()).Data;

        Assert.NotEmpty(strategies);
        Assert.Null(strategies[0].TradeConfiguration.OptionType);
        Assert.Null(strategies[0].TradeConfiguration.IntrinsicValue);
    }

    [SkippableFact]
    public async Task EveryKindOfRefusalIsItsOwnException()
    {
        var baseUrl = BaseUrl();
        var cases = new (int Status, Type Expected)[]
        {
            (401, typeof(TradersPostAuthenticationException)),
            (402, typeof(TradersPostPaymentRequiredException)),
            (403, typeof(TradersPostPermissionException)),
            (404, typeof(TradersPostNotFoundException)),
            (409, typeof(TradersPostConflictException)),
            (422, typeof(TradersPostValidationException)),
            (429, typeof(TradersPostRateLimitException)),
            (500, typeof(TradersPostServerException)),
            (502, typeof(TradersPostServerException)),
            (503, typeof(TradersPostServerException)),
        };

        foreach (var (status, expected) in cases)
        {
            Get(baseUrl, "/__reset");

            var error = await Assert.ThrowsAnyAsync<TradersPostApiException>(() => NewClient(baseUrl).Strategies.GetAsync(Scenario(status)));

            Assert.Equal(expected, error.GetType());
            Assert.Equal(status, error.Status);
            Assert.Equal("The mock answers " + status + " for /v1/strategies/" + Scenario(status) + ".", error.Message);
            Assert.Equal("req-" + status, error.RequestId);
            Assert.NotNull(error.Problem);
            Assert.Equal(status, error.Problem!.Status);
            Assert.Equal(status is 429 or 502 or 503, error.Retryable);
            Assert.Equal(1, Get(baseUrl, "/__requests").GetArrayLength());
        }
    }

    [SkippableFact]
    public async Task AValidationErrorListsTheFieldsAndARateLimitTheWait()
    {
        var baseUrl = BaseUrl();
        Get(baseUrl, "/__reset");

        var invalid = await Assert.ThrowsAsync<TradersPostValidationException>(() => NewClient(baseUrl).Strategies.GetAsync(Scenario(422)));
        var field = Assert.Single(invalid.Errors);
        Assert.Equal("quantity", field.Field);
        Assert.Equal("Must be a decimal sent as a string.", field.Message);

        var limited = await Assert.ThrowsAsync<TradersPostRateLimitException>(() => NewClient(baseUrl).Strategies.GetAsync(Scenario(429)));
        Assert.Equal(TimeSpan.FromSeconds(1), limited.RetryAfter);
        Assert.Equal("1", limited.Headers["retry-after"][0]);
    }

    [SkippableFact]
    public async Task ANotFoundIsSentOnce()
    {
        var baseUrl = BaseUrl();
        Get(baseUrl, "/__reset");

        await Assert.ThrowsAsync<TradersPostNotFoundException>(() => NewClient(baseUrl).Strategies.GetAsync(Scenario(404)));

        Assert.Equal(1, Get(baseUrl, "/__requests").GetArrayLength());
    }

    [Fact]
    public void ThereIsNoClientWithoutAToken()
    {
        var previous = Environment.GetEnvironmentVariable("TRADERSPOST_TOKEN");
        Environment.SetEnvironmentVariable("TRADERSPOST_TOKEN", null);

        try
        {
            Assert.Throws<TradersPostConfigurationException>(() => new TradersPostClient());
            Assert.Throws<TradersPostConfigurationException>(() => new TradersPostClient(""));
            Assert.Throws<TradersPostConfigurationException>(() => new TradersPostClient(new TradersPostClientOptions { Token = "  " }));

            Environment.SetEnvironmentVariable("TRADERSPOST_TOKEN", "from-the-environment");
            new TradersPostClient().Dispose();
        }
        finally
        {
            Environment.SetEnvironmentVariable("TRADERSPOST_TOKEN", previous);
        }
    }

    [Fact]
    public async Task TheInjectedHttpClientSendsTheRequestsWithTheTokenAndTheUserAgentSuffix()
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.OK, Fixture("GET /v1/account")));
        using var http = new HttpClient(handler);
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t-1", BaseUrl = "https://example.test/", HttpClient = http, UserAgentSuffix = "my-bot/2.0" });

        var account = await client.Account.GetAsync();

        Assert.Equal("Wage Capital", account.Name);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://example.test/v1/account", request.Uri);
        Assert.Equal("Bearer t-1", request.Headers["Authorization"]);
        Assert.StartsWith("traderspost-dotnet/", request.Headers["User-Agent"]);
        Assert.EndsWith(" my-bot/2.0", request.Headers["User-Agent"]);

        client.Dispose();
        await http.GetAsync("https://example.test/again"); // the client left a HttpClient it was given alone
    }

    [Fact]
    public async Task ACreateReadsThe201AsTheWrittenAnswerAndAPreviewTheDryRunAnswer()
    {
        var strategy = JsonSerializer.Serialize(JsonDocument.Parse(Fixture("GET /v1/strategies")).RootElement.GetProperty("data")[0]);
        var handler = new StubHandler(request => request.Uri.Contains("dry_run=true")
            ? Json(HttpStatusCode.OK, """{"dry_run":true,"result":null,"preview":{"strategy":""" + strategy + "}}")
            : Json(HttpStatusCode.Created, """{"dry_run":false,"result":""" + strategy + ""","preview":null}"""));
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler) });
        var input = new CreateStrategyInput(name: "Momentum");

        var created = await client.Strategies.CreateAsync(input);
        var preview = await client.Strategies.PreviewCreateAsync(input);

        Assert.Equal("Momentum", created.Name);
        Assert.Equal("Momentum", preview.Strategy.Name);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("POST", handler.Requests[0].Method);
        Assert.True(Guid.TryParse(handler.Requests[0].Headers["Idempotency-Key"], out _));
        Assert.Contains("\"name\":\"Momentum\"", handler.Requests[0].Body);
        Assert.EndsWith("/v1/strategies?dry_run=true", handler.Requests[1].Uri);
    }

    [Fact]
    public async Task AWriteThatFailsWithNoAnswerCarriesTheKeyItWasSentWithSoACallerRetryIsTheSameCall()
    {
        var reset = new StubHandler(request => throw new HttpRequestException("connection reset"));
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(reset) });

        var generated = await Assert.ThrowsAsync<TradersPostConnectionException>(() => client.Strategies.EnableAsync(StrategyId));
        Assert.Equal(reset.Requests[0].Headers["Idempotency-Key"], generated.IdempotencyKey);

        var kept = await Assert.ThrowsAsync<TradersPostConnectionException>(() => client.Strategies.EnableAsync(StrategyId, idempotencyKey: "signal-4711"));
        Assert.Equal("signal-4711", kept.IdempotencyKey);

        var read = new StubHandler(request => Json(HttpStatusCode.NotFound, """{"title":"Not found","status":404,"code":"not_found"}"""));
        using var reader = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(read) });
        Assert.Null((await Assert.ThrowsAsync<TradersPostNotFoundException>(() => reader.Strategies.GetAsync(StrategyId))).IdempotencyKey);
    }

    [Fact]
    public async Task RequireIdempotencyKeyRefusesAWriteWithoutOneBeforeAnythingIsSentButNotAPreviewOrARead()
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.OK, Fixture("GET /v1/account")));
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler), RequireIdempotencyKey = true });

        var refused = await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => client.Strategies.EnableAsync(StrategyId));
        Assert.Equal("idempotencyKey", refused.ParameterName);
        Assert.Empty(handler.Requests);

        await client.Account.GetAsync();
        try
        {
            await client.Strategies.EnableAsync(StrategyId, idempotencyKey: "enable-1");
        }
        catch (TradersPostException)
        {
            // The stub answers an account: the answer does not matter, the key sent does.
        }

        Assert.Equal("enable-1", handler.Requests[^1].Headers["Idempotency-Key"]);
    }

    [Theory]
    [InlineData("signal-1\r\nX-Injected: 1")]
    [InlineData("se\u00f1al-1")]
    public async Task AnIdempotencyKeyOrAHeaderValueThatCannotBeAHeaderIsRefusedBeforeAnythingIsSent(string value)
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.OK, Fixture("GET /v1/account")));
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler) });
        var header = new TradersPostRequestOptions();
        header.Headers["X-Trace"] = value;

        foreach (var call in new Func<Task>[]
        {
            () => client.Strategies.EnableAsync(StrategyId, idempotencyKey: value),
            () => client.Strategies.EnableAsync(StrategyId, options: new TradersPostRequestOptions { IdempotencyKey = value }),
            () => client.Account.GetAsync(options: header),
        })
        {
            var refused = await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(call);
            Assert.DoesNotContain(value, refused.Message);
        }

        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("t", "my\u2019app/1.0")]
    [InlineData("t", "app/1.0\r\nX-Injected: 1")]
    [InlineData("tok\u2019en", null)]
    [InlineData("tok\r\nen", null)]
    public void ATokenOrAUserAgentSuffixThatCannotBeAHeaderIsRefusedWhenTheClientIsBuilt(string token, string? suffix)
    {
        var refused = Assert.Throws<TradersPostConfigurationException>(() => new TradersPostClient(new TradersPostClientOptions { Token = token, UserAgentSuffix = suffix }));

        Assert.DoesNotContain(suffix ?? token, refused.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Created, true)]
    [InlineData(HttpStatusCode.UnprocessableEntity, false)]
    public async Task AnOnResponseThatThrowsOnAWriteLeavesItsKeyAndWhetherTheOutcomeIsKnown(HttpStatusCode status, bool unknown)
    {
        var handler = new StubHandler(request =>
        {
            var response = Json(status, "{}");
            response.Headers.Add("X-Request-Id", "req_9");

            return response;
        });
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler) });
        var thrown = new InvalidOperationException("the log is full");

        var caught = await Assert.ThrowsAsync<TradersPostConnectionException>(() => client.Strategies.EnableAsync(StrategyId, options: new TradersPostRequestOptions { OnResponse = _ => throw thrown }));

        Assert.Same(thrown, caught.InnerException);
        Assert.Equal(unknown, caught.OutcomeUnknown);
        Assert.False(caught.Retryable);
        Assert.Equal("req_9", caught.RequestId);
        Assert.Equal(handler.Requests[0].Headers["Idempotency-Key"], caught.IdempotencyKey);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOnResponseThatThrowsOnAnErrorStatusCarriesTheApiError(bool write)
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.UnprocessableEntity, """{"code":"strategy_locked","title":"Locked","detail":"It is locked.","request_id":"req_9","status":422}"""));
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler) });
        var options = new TradersPostRequestOptions { OnResponse = _ => throw new InvalidOperationException("the log is full") };

        var caught = await Assert.ThrowsAnyAsync<Exception>(() => write ? client.Strategies.EnableAsync(StrategyId, options: options) : client.Account.GetAsync(options: options));

        Assert.IsType(write ? typeof(TradersPostConnectionException) : typeof(InvalidOperationException), caught);
        var refusal = Assert.IsAssignableFrom<TradersPostApiException>(caught.Data["TradersPost.ApiError"]);
        Assert.Equal(422, refusal.Status);
        Assert.Equal("strategy_locked", refusal.Code);
        Assert.Equal("req_9", refusal.RequestId);
        Assert.Equal("It is locked.", refusal.Problem?.Detail);
        Assert.False(refusal.OutcomeUnknown);
    }

    [Theory]
    [InlineData("https://user:s3cr3t@api.example.test")]
    [InlineData("https://api.example.test?a=b")]
    [InlineData("https://api.example.test#a")]
    public void ABaseUrlWithCredentialsAQueryOrAFragmentIsRefusedWithoutShowingIt(string baseUrl)
    {
        var refused = Assert.Throws<TradersPostConfigurationException>(() => new TradersPostClient(new TradersPostClientOptions { Token = "t", BaseUrl = baseUrl }));

        Assert.DoesNotContain("s3cr3t", refused.ToString());
    }

    [Theory]
    [InlineData("ftp://stream.example.test")]
    [InlineData("wss://user:s3cr3t@stream.example.test")]
    [InlineData("not an address")]
    public void AGatewayUrlThatCannotBeUsedIsRefusedWhenTheClientIsBuilt(string gatewayUrl)
    {
        var refused = Assert.Throws<TradersPostConfigurationException>(() => new TradersPostClient(new TradersPostClientOptions { Token = "t", GatewayUrl = gatewayUrl }));

        Assert.DoesNotContain("s3cr3t", refused.ToString());
    }

    [Theory]
    [InlineData("X-Bad\r\nName")]
    [InlineData("")]
    [InlineData("X-Caf\u00e9")]
    [InlineData("X Space")]
    [InlineData("Host")]
    [InlineData("host")]
    public async Task AHeaderNameThatCannotBeSentIsRefusedBeforeAnythingIsSent(string name)
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.OK, Fixture("GET /v1/account")));
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler) });
        var options = new TradersPostRequestOptions();
        options.Headers[name] = "v";

        await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => client.Account.GetAsync(options: options));

        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("api.example.test")]
    [InlineData("localhost:8080")]
    [InlineData("/v1")]
    [InlineData("ftp://api.example.test")]
    [InlineData("https://")]
    public void ABaseUrlWithoutAnHttpSchemeAndAHostIsRefused(string baseUrl)
    {
        Assert.Throws<TradersPostConfigurationException>(() => new TradersPostClient(new TradersPostClientOptions { Token = "t", BaseUrl = baseUrl }));
    }

    // A listener that never answers the TLS handshake: the connection is never made, so nothing of the call was sent.
    [Fact]
    public async Task AWriteWhoseConnectionNeverOpensIsNotOfUnknownOutcome()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", BaseUrl = "https://127.0.0.1:" + port, Timeout = TimeSpan.FromMilliseconds(500) });

            var error = await Assert.ThrowsAnyAsync<TradersPostConnectionException>(() => client.Strategies.EnableAsync(StrategyId, idempotencyKey: "enable-1"));

            Assert.False(error.OutcomeUnknown, error.Message);
            Assert.True(error.Retryable);
        }
        finally
        {
            listener.Stop();
        }
    }

    // The call's own timeout ends the connection attempt before the client's connect timeout does.
    [Fact]
    public async Task AWriteThatTimesOutBeforeItsConnectionOpensIsNotOfUnknownOutcome()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", BaseUrl = "https://127.0.0.1:" + port });
            var options = new TradersPostRequestOptions { Timeout = TimeSpan.FromMilliseconds(500) };

            var error = await Assert.ThrowsAsync<TradersPostTimeoutException>(() => client.Strategies.EnableAsync(StrategyId, idempotencyKey: "enable-1", options: options));

            Assert.False(error.OutcomeUnknown, error.Message);
            Assert.True(error.Retryable);
        }
        finally
        {
            listener.Stop();
        }
    }

    // The request is read and never answered: it may have been applied.
    [Fact]
    public async Task AWriteThatIsSentAndNotAnsweredInTimeIsOfUnknownOutcome()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            var accepted = listener.AcceptTcpClientAsync();
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", BaseUrl = "http://127.0.0.1:" + port });
            var options = new TradersPostRequestOptions { Timeout = TimeSpan.FromSeconds(1) };

            var error = await Assert.ThrowsAsync<TradersPostTimeoutException>(() => client.Strategies.EnableAsync(StrategyId, idempotencyKey: "enable-1", options: options));

            Assert.True(error.OutcomeUnknown, error.Message);
            (await accepted).Dispose();
        }
        finally
        {
            listener.Stop();
        }
    }

    // The write goes on a reused connection that dies after reading it: it may have been applied, whatever a second attempt would meet.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task AWriteOnAReusedConnectionThatDiesIsSentOnceAndOfUnknownOutcome(bool refuseAfter, bool ownHttpClient)
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var writes = 0;
        var account = Fixture("GET /v1/account");

        var server = Task.Run(async () =>
        {
            while (true)
            {
                using var accepted = await listener.AcceptTcpClientAsync();
                var stream = accepted.GetStream();
                var buffer = new byte[16 * 1024];

                while (await stream.ReadAsync(buffer) is var count and > 0)
                {
                    if (System.Text.Encoding.ASCII.GetString(buffer, 0, count).StartsWith("GET ", StringComparison.Ordinal))
                    {
                        var head = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " + System.Text.Encoding.UTF8.GetByteCount(account) + "\r\n\r\n";
                        await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(head + account));
                        continue;
                    }

                    Interlocked.Increment(ref writes);

                    if (refuseAfter)
                    {
                        listener.Stop();
                    }

                    break;
                }
            }
        });

        try
        {
            var options = new TradersPostClientOptions { Token = "t", BaseUrl = "http://127.0.0.1:" + port, Timeout = TimeSpan.FromSeconds(10) };

            if (ownHttpClient)
            {
                options.HttpClient = new HttpClient(new SocketsHttpHandler());
            }

            using var client = new TradersPostClient(options);
            await client.Account.GetAsync();

            var error = await Assert.ThrowsAnyAsync<TradersPostConnectionException>(() => client.Strategies.EnableAsync(StrategyId, idempotencyKey: "enable-1"));

            Assert.True(error.OutcomeUnknown, error.Message);
            Assert.Equal(1, writes);
        }
        finally
        {
            listener.Stop();
        }
    }

    // What an HttpClient of the caller's does with a request is not known.
    [Fact]
    public async Task AWriteThatTimesOutInTheCallersOwnHttpClientIsOfUnknownOutcome()
    {
        var handler = new UnreadHandler();
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler), Timeout = TimeSpan.FromMilliseconds(100) });

        var error = await Assert.ThrowsAsync<TradersPostTimeoutException>(() => client.Strategies.EnableAsync(StrategyId, idempotencyKey: "enable-1"));

        Assert.True(error.OutcomeUnknown, error.Message);
    }

    private sealed class UnreadHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public void TheWebhookAddressAndTheStreamingTicketAreNotPrinted()
    {
        var webhook = Newtonsoft.Json.JsonConvert.DeserializeObject<WebhookUrl>("""{"webhook_id":"w1","url":"https://hooks.example/w1/the-password"}""", new Newtonsoft.Json.JsonSerializerSettings { ConstructorHandling = Newtonsoft.Json.ConstructorHandling.AllowNonPublicDefaultConstructor })!;
        var session = Newtonsoft.Json.JsonConvert.DeserializeObject<StreamingSession>("""{"subprotocol":"traderspost.v1","endpoints":{"market":{"url":"wss://stream.example/market","ticket":"the-ticket","expires_at":"2099-01-02T15:05:05Z"}},"accounts":[],"limits":{"max_connections":2,"max_subscriptions":25,"max_symbols":100,"max_message_bytes":16384}}""", new Newtonsoft.Json.JsonSerializerSettings { ConstructorHandling = Newtonsoft.Json.ConstructorHandling.AllowNonPublicDefaultConstructor })!;

        Assert.Contains("w1", webhook.ToString());
        Assert.DoesNotContain("the-password", webhook.ToString());
        foreach (var text in new[] { session.ToString(), session.Endpoints.ToString(), session.Endpoints.Market.ToString() })
        {
            Assert.DoesNotContain("the-ticket", text);
        }

        Assert.Equal("the-ticket", session.Endpoints.Market.Ticket);
    }

    [Fact]
    public async Task AnAttemptThatTakesLongerThanTheTimeoutIsATimeoutException()
    {
        var handler = new StubHandler(async (request, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), token);
            return Json(HttpStatusCode.OK, "{}");
        });
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler), Timeout = TimeSpan.FromMilliseconds(100) });

        var error = await Assert.ThrowsAsync<TradersPostTimeoutException>(() => client.Account.GetAsync());

        Assert.IsAssignableFrom<TradersPostConnectionException>(error);
    }

    [Fact]
    public async Task ACancelledCallIsNotARetriedFailure()
    {
        var handler = new StubHandler(async (request, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), token);
            return Json(HttpStatusCode.OK, "{}");
        });
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler) });
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.Account.GetAsync(cancel.Token));

        Assert.Single(handler.Requests);
    }

    // The way to unit test code that uses the client: depend on ITradersPostClient and give it a double. (NSubstitute here; any library does.)
    private sealed class Portfolio
    {
        private readonly ITradersPostClient client;

        public Portfolio(ITradersPostClient client) => this.client = client;

        public async Task<string?> AccountNameAsync() => (await this.client.Account.GetAsync()).Name;
    }

    [Fact]
    public async Task CodeThatDependsOnTheInterfaceIsTestedWithADouble()
    {
        var client = Substitute.For<ITradersPostClient>();
        var account = Substitute.For<IAccountResource>();
        client.Account.Returns(account);
        account.GetAsync(Arg.Any<CancellationToken>()).Returns(new AccountDetails("1", "Test Account", AccountStatus.Paid, "UTC", true));

        Assert.Equal("Test Account", await new Portfolio(client).AccountNameAsync());

        account.GetAsync(Arg.Any<CancellationToken>()).Returns<AccountDetails>(_ => throw new TradersPostNotFoundException("gone"));
        await Assert.ThrowsAsync<TradersPostNotFoundException>(() => new Portfolio(client).AccountNameAsync());
    }

    // The body the API description gives for an operation, from the mock's fixtures (contract/fixtures.json, at the root of the repository).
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

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed record Seen(string Method, string Uri, Dictionary<string, string> Headers, string Body);

    [Fact]
    public async Task ACreateAndAnUpdateSendOnlyTheFieldsThatWereSet()
    {
        var strategy = JsonSerializer.Serialize(JsonDocument.Parse(Fixture("GET /v1/strategies")).RootElement.GetProperty("data")[0]);
        var handler = new StubHandler(request => Json(HttpStatusCode.OK, """{"dry_run":false,"result":""" + strategy + ""","preview":null}"""));
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler) });

        await client.Strategies.UpdateAsync(StrategyId, body: new UpdateStrategyInput { Name = "y" });
        await client.Strategies.UpdateAsync(StrategyId, body: new UpdateStrategyInput { AllowAnyTicker = false, IgnoreExits = true });

        SameJson("{\"name\":\"y\"}", handler.Requests[0].Body);
        await client.Strategies.UpdateAsync(StrategyId, body: new UpdateStrategyInput { StrikeCount = null, Name = "z" });
        SameJson("{\"strike_count\":null,\"name\":\"z\"}", handler.Requests[2].Body);
        Assert.Equal("PATCH", handler.Requests[0].Method);
        SameJson("{\"ignore_exits\":true,\"allow_any_ticker\":false}", handler.Requests[1].Body);

        var created = new StubHandler(request => Json(HttpStatusCode.Created, """{"dry_run":false,"result":""" + strategy + ""","preview":null}"""));
        using var other = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(created) });
        await other.Strategies.CreateAsync(new CreateStrategyInput(name: "x") { AllowAnyTicker = true });
        SameJson("{\"name\":\"x\",\"allow_any_ticker\":true}", created.Requests[0].Body);
    }

    [Fact]
    public async Task AValueTheSdkDoesNotKnowIsKeptAndASparseAnswerReads()
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.OK, """{"data":[{"id":"5b1f0c3e-6d2a-4e8b-9a47-0c1d2e3f4a5b","name":"A","style":"holographic","asset_class":"spaceship"}],"pagination":{"has_more":false,"next_cursor":null}}"""));
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler) });

        var page = await client.Strategies.ListAsync(fields: "id,name,style");
        var strategy = Assert.Single(page.Data);

        Assert.Equal("A", strategy.Name);
        Assert.Equal("holographic", strategy.Style.Value);
        Assert.False(strategy.Style.IsKnown);
        Assert.Equal("spaceship", strategy.AssetClass.ToString());
        Assert.Null(strategy.Description);
        Assert.Contains("holographic", strategy.ToString());
    }

    /// <summary>The API adds fields to an answer without a new version: a write that was done must not read as one that failed.</summary>
    [Fact]
    public async Task AFieldAddedToTheAnswerOfAWriteOrAPreviewIsIgnoredAtAnyDepth()
    {
        var written = System.Text.Json.Nodes.JsonNode.Parse(Fixture("POST /v1/connection-accounts/{id}/orders"))!;
        written["added_later"] = 1;
        written["result"]!["added_later"] = 1;
        written["result"]!["order"]!["added_later"] = 1;
        var previewed = """{"dry_run":true,"result":null,"preview":{"would_change":[],"unchanged":[],"not_found":[],"added_later":1},"added_later":1}""";
        var handler = new StubHandler(request => Json(HttpStatusCode.OK, request.Uri.Contains("dry_run=true") ? previewed : written.ToJsonString()));
        using var client = this.Stubbed(handler);

        var order = await client.Orders.CreateAsync(StrategyId, new CreateOrderInput(symbol: "AAPL", side: OrderSide.Buy, orderType: OrderType.Market));
        var preview = await client.Strategies.PreviewEnableAsync(StrategyId);

        Assert.Equal((string?)written["result"]!["order"]!["id"], order.Order.Id);
        Assert.Empty(preview.WouldChange);
    }

    [Fact]
    public async Task AnAnswerThatCannotBeReadReportsTheStatusTheApiSent()
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.OK, "<html>maintenance</html>"));
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler) });

        var error = await Assert.ThrowsAsync<TradersPostApiException>(() => client.Strategies.ListAsync());

        Assert.Equal(200, error.Status);
        Assert.Equal("invalid_response", error.Code);
        Assert.False(error.Retryable);
    }

    /// <summary>A refused signal payload lists its mistakes by code, not by field: they are on the problem.</summary>
    [Fact]
    public async Task TheMistakesOfARefusedSignalPayloadAreOnTheProblem()
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.UnprocessableEntity, """{"status":422,"title":"x","code":"invalid_payload","errors":[{"code":"invalid-action","title":"Invalid action","description":"The action is not one of the allowed values.","added_later":1},{"field":"ticker","message":"Required."}]}"""));
        using var client = this.Stubbed(handler);

        var error = await Assert.ThrowsAsync<TradersPostValidationException>(() => client.Strategies.ListAsync());

        var mistake = error.Problem!.Errors![0].GetSignalError();
        Assert.Equal("invalid-action", mistake.Code);
        Assert.Equal("Invalid action", mistake.Title);
        Assert.Equal("ticker", error.Problem.Errors[1].GetFieldError().Field);
        Assert.Equal("ticker", Assert.Single(error.Errors).Field);
    }

    [Fact]
    public async Task ABadRequestIsABadRequestException()
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.BadRequest, """{"type":"about:blank","title":"Bad request","status":400,"code":"invalid_cursor","detail":"The cursor is not valid."}"""));
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler) });

        var error = await Assert.ThrowsAsync<TradersPostBadRequestException>(() => client.Strategies.ListAsync(cursor: "x"));

        Assert.Equal("invalid_cursor", error.Code);
    }

    [Fact]
    public async Task WithResponseGivesTheStatusAndTheHeaders()
    {
        var strategy = JsonSerializer.Serialize(JsonDocument.Parse(Fixture("GET /v1/strategies")).RootElement.GetProperty("data")[0]);
        var handler = new StubHandler(request =>
        {
            var response = Json(HttpStatusCode.Created, """{"dry_run":false,"result":""" + strategy + ""","preview":null}""");
            response.Headers.Add("Idempotent-Replayed", "true");
            response.Headers.Add("X-Request-Id", "req_1");

            return response;
        });
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler) });

        var response = await client.Strategies.CreateWithResponseAsync(new CreateStrategyInput(name: "Momentum"));

        Assert.Equal(201, response.Status);
        Assert.True(response.IdempotentReplayed);
        Assert.Equal("req_1", response.RequestId);
        Assert.Equal("Momentum", response.Data.Name);
    }

    [Fact]
    public async Task AnIdIsAStringThatMustBeAnId()
    {
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(new StubHandler(request => Json(HttpStatusCode.OK, "{}"))) });

        var error = await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => client.Strategies.GetAsync("not-an-id"));

        Assert.Equal("id", error.ParameterName);
        Assert.IsAssignableFrom<TradersPostException>(error);
        Assert.IsNotAssignableFrom<TradersPostApiException>(error);
        Assert.IsType<TradersPostConfigurationException>(Assert.ThrowsAny<TradersPostException>(() => new TradersPostClient("")));
        Assert.False(string.IsNullOrEmpty(TradersPostClient.Version));
    }

    [Fact]
    public async Task TheBaseUrlIsNeverReadFromTheEnvironment()
    {
        var previous = Environment.GetEnvironmentVariable("TRADERSPOST_BASE_URL");
        Environment.SetEnvironmentVariable("TRADERSPOST_BASE_URL", "https://staging.example.test/");

        try
        {
            var handler = new StubHandler(request => Json(HttpStatusCode.OK, Fixture("GET /v1/account")));
            using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler) });
            await client.Account.GetAsync();

            Assert.Equal("https://api.traderspost.io/v1/account", handler.Requests[0].Uri); // the variable is ignored: the production API

            using var explicitClient = new TradersPostClient(new TradersPostClientOptions { Token = "t", BaseUrl = "https://staging.example.test", HttpClient = new HttpClient(handler) });
            await explicitClient.Account.GetAsync();
            Assert.Equal("https://staging.example.test/v1/account", handler.Requests[1].Uri);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TRADERSPOST_BASE_URL", previous);
        }
    }

    [Fact]
    public async Task AListOfSymbolsAndATimeAreWrittenTheWayTheApiReadsThem()
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.OK, """{"data":[],"pagination":{"has_more":false,"next_cursor":null}}"""));
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler) });

        await client.Orders.ListAsync(StrategyId, symbols: new[] { "AAPL", "MSFT" });
        await client.Signals.ListAsync(dateRange: DateRange.Custom, start: new DateTimeOffset(2026, 1, 31, 9, 30, 0, TimeSpan.FromHours(-5)));

        Assert.True(System.Text.RegularExpressions.Regex.IsMatch(handler.Requests[0].Uri, "symbols=AAPL(,|%2C)MSFT", System.Text.RegularExpressions.RegexOptions.IgnoreCase), handler.Requests[0].Uri);
        Assert.True(System.Text.RegularExpressions.Regex.IsMatch(handler.Requests[1].Uri, "start=2026-01-31T09(:|%3A)30(:|%3A)00-05(:|%3A)00", System.Text.RegularExpressions.RegexOptions.IgnoreCase), handler.Requests[1].Uri);
    }

    [Theory]
    [InlineData("read", 503, null, false)]
    [InlineData("read", 504, null, false)]
    [InlineData("write", 502, null, true)]
    [InlineData("write", 503, null, true)]
    [InlineData("write", 504, null, true)]
    [InlineData("write", 503, "0", false)]
    [InlineData("write", 503, "0 outcome_unknown", true)]
    [InlineData("write", 429, null, false)]
    [InlineData("write", 404, null, false)]
    [InlineData("order", 503, "0", true)]
    [InlineData("order", 500, null, true)]
    [InlineData("order", 502, null, true)]
    [InlineData("order", 503, null, true)]
    [InlineData("order", 504, null, true)]
    [InlineData("order", 408, null, true)]
    [InlineData("write", 408, null, true)]
    [InlineData("write", 500, null, false)]
    [InlineData("order", 429, null, false)]
    public async Task OutcomeUnknownMeansAWriteMayHaveBeenAppliedAndIsNeverTrueWithRetryable(string kind, int status, string? special, bool expected)
    {
        var handler = new StubHandler(request =>
        {
            var response = Json((HttpStatusCode)status, """{"status":503,"title":"x","code":"unavailable"}""");
            if (special != null) response.Headers.Add("Retry-After", "0");
            if (special == "0 outcome_unknown") response.Headers.Add("Idempotency-Key-Kept", "true");

            return response;
        });
        using var client = this.Stubbed(handler);

        var error = await Assert.ThrowsAnyAsync<TradersPostApiException>(() => Call(client, kind));

        Assert.Equal(expected, error.OutcomeUnknown);
        Assert.False(error.OutcomeUnknown && error.Retryable);
    }

    // The set that every SDK holds to the stricter rule: place, modify and cancel an order, cancel all orders, close a position, close all.
    private static Task CallAt(TradersPostClient client, string name) => name switch
    {
        "order create" => client.Orders.CreateAsync(StrategyId, new CreateOrderInput(symbol: "AAPL", side: OrderSide.Buy, orderType: OrderType.Market)),
        "order modify" => client.Orders.ModifyAsync(StrategyId, "ord-1"),
        "order cancel" => client.Orders.CancelAsync(StrategyId, "ord-1"),
        "cancel all orders" => client.Orders.CancelAllAsync(StrategyId),
        "position close" => client.Positions.CloseAsync(StrategyId, "AAPL"),
        "close all positions" => client.Positions.CloseAllAsync(StrategyId),
        "another write" => client.Strategies.EnableAsync(StrategyId),
        "order read" => client.Orders.GetAsync(StrategyId, "ord-1"),
        "orders list" => client.Orders.ListAsync(StrategyId),
        _ => client.Positions.GetAsync(StrategyId, "AAPL"),
    };

    [Theory]
    [InlineData("order create", true, true)]
    [InlineData("order modify", true, true)]
    [InlineData("order cancel", true, true)]
    [InlineData("cancel all orders", true, true)]
    [InlineData("position close", true, true)]
    [InlineData("close all positions", true, true)]
    [InlineData("another write", false, true)]
    [InlineData("order read", false, false)]
    [InlineData("orders list", false, false)]
    [InlineData("positions read", false, false)]
    public async Task OnlyTheSixOrderAndPositionWritesAreBrokerWrites(string name, bool atBroker, bool write)
    {
        foreach (var (status, retryAfter) in new[] { (500, false), (502, false), (503, false), (503, true), (504, false), (408, false) })
        {
            var handler = new StubHandler(request =>
            {
                var response = Json((HttpStatusCode)status, """{"status":503,"title":"x","code":"unavailable"}""");
                if (retryAfter) response.Headers.Add("Retry-After", "1");

                return response;
            });
            using var client = this.Stubbed(handler);

            var error = await Assert.ThrowsAnyAsync<TradersPostApiException>(() => CallAt(client, name));
            var label = $"{name} {status}{(retryAfter ? " with Retry-After" : "")}";

            if (atBroker)
            {
                Assert.True(error.OutcomeUnknown, label);
                Assert.False(error.Retryable, label);
            }
            else if (!write || status == 500)
            {
                Assert.False(error.OutcomeUnknown, label);
            }
            else if (retryAfter)
            {
                Assert.True(error.Retryable, label);
                Assert.False(error.OutcomeUnknown, label);
            }
        }
    }

    [Fact]
    public async Task ATimeoutOfAWriteIsAnOutcomeUnknownAndAConnectionErrorIsNotAnApiError()
    {
        var handler = new StubHandler(async (request, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), token);

            return Json(HttpStatusCode.OK, "{}");
        });
        using var client = this.Stubbed(handler, timeout: TimeSpan.FromMilliseconds(50));

        var write = await Assert.ThrowsAsync<TradersPostTimeoutException>(() => Call(client, "write"));
        var read = await Assert.ThrowsAsync<TradersPostTimeoutException>(() => Call(client, "read"));

        Assert.True(write.OutcomeUnknown);
        Assert.False(write.Retryable);
        Assert.False(read.OutcomeUnknown);
        Assert.IsNotAssignableFrom<TradersPostApiException>(write);
        Assert.IsAssignableFrom<TradersPostException>(write);
    }

    [Fact]
    public async Task APaymentRequiredIsNotAPermissionDeniedAndTheScopesAreListed()
    {
        var handler = new StubHandler(request => Json(request.Uri.Contains("strategies") ? HttpStatusCode.Forbidden : HttpStatusCode.PaymentRequired,
            """{"status":403,"title":"x","code":"insufficient_scope","required_scopes":["strategies:write","orders:write"]}"""));
        using var client = this.Stubbed(handler);

        var denied = await Assert.ThrowsAsync<TradersPostPermissionException>(() => client.Strategies.GetAsync(StrategyId));
        var payment = await Assert.ThrowsAsync<TradersPostPaymentRequiredException>(() => client.Account.GetAsync());

        Assert.Equal(403, denied.Status);
        Assert.Equal(new[] { "strategies:write", "orders:write" }, denied.RequiredScopes);
        Assert.Equal(402, payment.Status);
    }

    [Fact]
    public async Task AnIdIsAStringOrAGuidAndTheModelsIdGoesBackAsItIs()
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.OK, Fixture("GET /v1/account")));
        using var client = this.Stubbed(handler);
        var id = Guid.Parse(StrategyId);

        await client.Strategies.GetAsync(StrategyId);
        await client.Strategies.GetAsync(id);
        await client.Strategies.GetAsync(StrategyId.ToUpperInvariant());

        Assert.All(handler.Requests, seen => Assert.EndsWith("/v1/strategies/" + StrategyId, seen.Uri));
        Assert.Throws<TradersPostInvalidArgumentException>(() => client.Strategies.GetAsync("not-an-id").GetAwaiter().GetResult());
    }

    [Fact]
    public async Task PerCallOptionsSetTheKeyTheHeadersTheTimeoutAndTellTheResponse()
    {
        TradersPostResponseInfo? told = null;
        var handler = new StubHandler(async (request, token) =>
        {
            if (request.Uri.EndsWith("/slow"))
            {
                await Task.Delay(TimeSpan.FromSeconds(10), token);
            }

            var response = Json(HttpStatusCode.NotFound, """{"status":404,"title":"x","code":"not_found"}""");
            response.Headers.Add("X-Request-Id", "req-1");

            return response;
        });
        using var client = this.Stubbed(handler);

        await Assert.ThrowsAsync<TradersPostNotFoundException>(() => client.Strategies.EnableAsync(StrategyId, options: new TradersPostRequestOptions
        {
            IdempotencyKey = "signal-1",
            Headers = { ["X-Trace"] = "abc" },
            OnResponse = info => told = info,
        }));

        Assert.Equal("signal-1", handler.Requests[0].Headers["Idempotency-Key"]);
        Assert.Equal("abc", handler.Requests[0].Headers["X-Trace"]);
        Assert.Equal(404, told!.Status);
        Assert.Equal("req-1", told.RequestId);

        await Assert.ThrowsAsync<TradersPostNotFoundException>(() => client.Strategies.EnableAsync(StrategyId, idempotencyKey: "same", options: new TradersPostRequestOptions { IdempotencyKey = "same" }));
        await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => client.Strategies.EnableAsync(StrategyId, idempotencyKey: "a", options: new TradersPostRequestOptions { IdempotencyKey = "b" }));
        await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => client.Account.GetAsync(options: new TradersPostRequestOptions { IdempotencyKey = "x" }));
        await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => client.Account.GetAsync(options: new TradersPostRequestOptions { Headers = { ["Authorization"] = "Bearer other" } }));
    }

    [Fact]
    public async Task APerCallTimeoutEndsOnlyThatCall()
    {
        var handler = new StubHandler(async (request, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), token);

            return Json(HttpStatusCode.OK, "{}");
        });
        using var client = this.Stubbed(handler, timeout: TimeSpan.FromSeconds(30));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAsync<TradersPostTimeoutException>(() => client.Account.GetAsync(options: new TradersPostRequestOptions { Timeout = TimeSpan.FromMilliseconds(50) }));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task FromEnvironmentReadsTheTokenAndTheTwoAddressesOnlyWhenCalledAnExplicitOptionWinsAndAnEmptyVariableIsUnset()
    {
        var names = new[] { "TRADERSPOST_TOKEN", "TRADERSPOST_BASE_URL", "TRADERSPOST_GATEWAY_URL" };
        var previous = names.Select(Environment.GetEnvironmentVariable).ToArray();

        try
        {
            Environment.SetEnvironmentVariable("TRADERSPOST_TOKEN", "env-token");
            Environment.SetEnvironmentVariable("TRADERSPOST_BASE_URL", "https://api.dev.example.test");
            Environment.SetEnvironmentVariable("TRADERSPOST_GATEWAY_URL", "wss://stream.dev.example.test");
            var handler = new StubHandler(request => Json(HttpStatusCode.OK, Fixture("GET /v1/account")));

            // The plain constructor reads the token only.
            using (var plain = new TradersPostClient(new TradersPostClientOptions { HttpClient = new HttpClient(handler) }))
            {
                await plain.Account.GetAsync();
            }

            Assert.Equal("https://api.traderspost.io/v1/account", handler.Requests[0].Uri);
            Assert.Equal("Bearer env-token", handler.Requests[0].Headers["Authorization"]);

            // FromEnvironment reads the three.
            using (var fromEnvironment = TradersPostClient.FromEnvironment(new TradersPostClientOptions { HttpClient = new HttpClient(handler) }))
            {
                await fromEnvironment.Account.GetAsync();
                Environment.SetEnvironmentVariable("TRADERSPOST_GATEWAY_URL", "ftp://stream.dev.example.test");

                Assert.Throws<TradersPostConfigurationException>(() => TradersPostClient.FromEnvironment()); // the variable reached the client: its scheme is refused

                var streamOptions = new TradersPost.Streaming.StreamOptions();
                streamOptions.Subscriptions.Add(TradersPost.Streaming.StreamSubscription.Quotes(new[] { "AAPL" }));
                using var plainClient = new TradersPostClient(new TradersPostClientOptions());
                await using var ignored = plainClient.OpenStream(streamOptions); // the plain constructor never read it
                Environment.SetEnvironmentVariable("TRADERSPOST_GATEWAY_URL", "wss://stream.dev.example.test");
            }

            Assert.Equal("https://api.dev.example.test/v1/account", handler.Requests[1].Uri);
            Assert.Equal("Bearer env-token", handler.Requests[1].Headers["Authorization"]);

            // An explicit option wins over the variable, and an empty variable counts as unset.
            Environment.SetEnvironmentVariable("TRADERSPOST_BASE_URL", "");
            using (var explicitClient = TradersPostClient.FromEnvironment(new TradersPostClientOptions { Token = "mine", HttpClient = new HttpClient(handler), GatewayUrl = "wss://mine.example.test" }))
            {
                await explicitClient.Account.GetAsync();
            }

            Assert.Equal("https://api.traderspost.io/v1/account", handler.Requests[2].Uri);
            Assert.Equal("Bearer mine", handler.Requests[2].Headers["Authorization"]);

            Environment.SetEnvironmentVariable("TRADERSPOST_TOKEN", "");
            Assert.Throws<TradersPostConfigurationException>(() => TradersPostClient.FromEnvironment());
        }
        finally
        {
            for (var index = 0; index < names.Length; index++)
            {
                Environment.SetEnvironmentVariable(names[index], previous[index]);
            }
        }
    }

    private static void SameJson(string expected, string actual) =>
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(expected), System.Text.Json.Nodes.JsonNode.Parse(actual)), actual);

    private TradersPostClient Stubbed(StubHandler handler, TimeSpan? timeout = null) =>
        new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler), Timeout = timeout ?? TimeSpan.FromSeconds(30) });

    // read: a GET; write: an ordinary write; order: a call that reaches the broker.
    private static Task Call(TradersPostClient client, string kind, string? key = null) => kind switch
    {
        "read" => client.Account.GetAsync(),
        "write" => client.Strategies.EnableAsync(StrategyId, idempotencyKey: key),
        _ => client.Positions.CloseAllAsync(StrategyId, idempotencyKey: key),
    };

    [Theory]
    [InlineData("read", 429, null, true)]
    [InlineData("read", 502, null, true)]
    [InlineData("read", 503, null, true)]
    [InlineData("read", 504, null, true)]
    [InlineData("read", 404, null, false)]
    [InlineData("write", 429, null, true)]
    [InlineData("write", 502, null, false)]
    [InlineData("write", 503, null, false)]
    [InlineData("write", 504, null, false)]
    [InlineData("write", 503, "0", true)]
    [InlineData("write", 503, "0 outcome_unknown", false)]
    [InlineData("write", 503, "0 kept", false)]
    [InlineData("write", 404, null, false)]
    [InlineData("order", 429, null, true)]
    [InlineData("order", 502, null, false)]
    [InlineData("order", 503, "0", false)]
    [InlineData("order", 504, null, false)]
    [InlineData("order", 404, null, false)]
    public async Task RetryableIsTheAdviceOfTheOneRuleAndTheCallIsSentOnce(string kind, int status, string? special, bool expected)
    {
        var handler = new StubHandler(request =>
        {
            var body = special != null && special.Contains("outcome_unknown") ? """{"status":503,"title":"x","code":"outcome_unknown","outcome_unknown":true}""" : """{"status":503,"title":"x","code":"unavailable"}""";
            var response = Json((HttpStatusCode)status, body);
            if (special != null) response.Headers.Add("Retry-After", "0");
            if (special == "0 kept") response.Headers.Add("Idempotency-Key-Kept", "true");

            return response;
        });
        using var client = this.Stubbed(handler);

        var error = await Assert.ThrowsAnyAsync<TradersPostException>(() => Call(client, kind));

        Assert.Equal(expected, error.Retryable);
        Assert.Single(handler.Requests); // the SDK never repeats a call: the flag is advice
        Assert.Equal(kind == "read" ? null : handler.Requests[0].Headers["Idempotency-Key"], error.IdempotencyKey);
    }

    [Theory]
    [InlineData("read", "reset", true)]
    [InlineData("read", "timeout", true)]
    [InlineData("write", "reset", false)]
    [InlineData("write", "timeout", false)]
    [InlineData("write", "never-sent", false)] // the caller's own client may have repeated it
    [InlineData("order", "reset", false)]
    [InlineData("order", "timeout", false)]
    [InlineData("order", "never-sent", false)]
    public async Task ARepeatAfterNoAnswerIsRetryableOnlyForAReadOrAConnectionThatWasNeverMade(string kind, string failure, bool expected)
    {
        var handler = new StubHandler(async (request, token) =>
        {
            switch (failure)
            {
                case "reset":
                    throw new HttpRequestException("connection reset");
                case "never-sent":
                    throw new HttpRequestException(HttpRequestError.ConnectionError, "refused");
                default:
                    await Task.Delay(TimeSpan.FromSeconds(10), token);

                    return Json(HttpStatusCode.OK, "{}");
            }
        });
        using var client = this.Stubbed(handler, timeout: TimeSpan.FromMilliseconds(50));

        var error = await Assert.ThrowsAnyAsync<TradersPostConnectionException>(() => Call(client, kind));

        Assert.Equal(failure == "timeout", error is TradersPostTimeoutException);
        Assert.Equal(expected, error.Retryable);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ListAllIsLazyOnePageForEachDemandWithNoPrefetchAndEndsOnACursorThatRepeats()
    {
        var strategy = JsonSerializer.Serialize(JsonDocument.Parse(Fixture("GET /v1/strategies")).RootElement.GetProperty("data")[0]);
        var handler = new StubHandler(request =>
        {
            var next = request.Uri.Contains("cursor=c1") ? "c2" : "c1";
            var more = !request.Uri.Contains("cursor=c2");

            return Json(HttpStatusCode.OK, "{\"data\":[" + strategy + "," + strategy + "],\"pagination\":{\"has_more\":" + (more ? "true" : "false") + ",\"next_cursor\":" + (more ? "\"" + next + "\"" : "null") + "}}");
        });
        using var client = this.Stubbed(handler);

        await using var items = client.Strategies.ListAllAsync(limit: 2).GetAsyncEnumerator();
        Assert.Empty(handler.Requests); // nothing is requested until the caller asks for an item

        Assert.True(await items.MoveNextAsync());
        Assert.True(await items.MoveNextAsync());
        Assert.Single(handler.Requests); // the second item of the page costs nothing: no prefetch of the next page

        Assert.True(await items.MoveNextAsync());
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("cursor=c1", handler.Requests[1].Uri);

        var same = new StubHandler(request => Json(HttpStatusCode.OK, "{\"data\":[" + strategy + "],\"pagination\":{\"has_more\":true,\"next_cursor\":\"same\"}}"));
        using var stuck = this.Stubbed(same);
        var count = 0;
        await foreach (var item in stuck.Strategies.ListAllAsync())
        {
            count++;
        }

        Assert.Equal(2, count); // the page answered the cursor it was asked with: the walk ends instead of asking for ever
        Assert.Equal(2, same.Requests.Count);
    }

    private sealed class StalledBody : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken); // the headers came, the body never does

            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static HttpResponseMessage Stalled() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledBody()) };

    [Fact]
    public async Task ABodyThatStallsIsCutByTheTimeoutAndIsSentOnce()
    {
        var handler = new StubHandler(request => Stalled());
        using var client = this.Stubbed(handler, timeout: TimeSpan.FromMilliseconds(100));

        var call = Assert.ThrowsAsync<TradersPostTimeoutException>(() => client.Strategies.EnableAsync(StrategyId, "enable-1"));
        Assert.Same(call, await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(5))));
        var error = await call;

        Assert.Single(handler.Requests);
        Assert.False(error.Retryable);
        Assert.Equal("enable-1", error.IdempotencyKey); // the way to repeat it safely: the same key

        var reads = new StubHandler(request => Stalled());
        using var reader = this.Stubbed(reads, timeout: TimeSpan.FromMilliseconds(100));
        var readError = await Assert.ThrowsAsync<TradersPostTimeoutException>(() => reader.Account.GetAsync());
        Assert.Single(reads.Requests);
        Assert.True(readError.Retryable);
    }

    [Theory]
    [InlineData("read", false)]
    [InlineData("write", false)]
    [InlineData("order", false)]
    [InlineData("read", true)]
    [InlineData("write", true)]
    public async Task ACallerCancelledTokenIsAnOperationCanceledExceptionNeverATimeout(string kind, bool whileTheBodyStalls)
    {
        var handler = new StubHandler(async (request, token) =>
        {
            if (whileTheBodyStalls)
            {
                return Stalled();
            }

            await Task.Delay(TimeSpan.FromSeconds(10), token);

            return Json(HttpStatusCode.OK, "{}");
        });
        using var client = this.Stubbed(handler, timeout: TimeSpan.FromSeconds(30));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        Task Cancelled() => kind switch
        {
            "read" => client.Account.GetAsync(cancel.Token),
            "write" => client.Strategies.EnableAsync(StrategyId, cancellationToken: cancel.Token),
            _ => client.Positions.CloseAllAsync(StrategyId, cancellationToken: cancel.Token),
        };

        var error = await Assert.ThrowsAnyAsync<Exception>(Cancelled);

        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.IsNotAssignableFrom<TradersPostException>(error);
        Assert.Single(handler.Requests);

        if (kind == "read")
        {
            Assert.IsNotType<TradersPostCanceledException>(error);
        }
        else
        {
            var write = Assert.IsType<TradersPostCanceledException>(error);
            Assert.True(write.OutcomeUnknown);
            Assert.False(write.Retryable);
            Assert.Equal(handler.Requests[0].Headers["Idempotency-Key"], write.IdempotencyKey);
        }
    }

    [Fact]
    public async Task AWriteCancelledBeforeItIsSentIsAPlainCancellation()
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.OK, "{}"));
        using var client = this.Stubbed(handler);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.Strategies.EnableAsync(StrategyId, cancellationToken: cancel.Token));

        Assert.IsNotType<TradersPostCanceledException>(error);
        Assert.Empty(handler.Requests);
    }

    /// <summary>A real write answered as a dry run is well formed and still says nothing about what was done.</summary>
    [Fact]
    public async Task AWriteAnsweredAsADryRunIsAnUnknownOutcomeWithItsKey()
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.OK, """{"dry_run":true,"result":null,"preview":{"would_change":[],"unchanged":[],"not_found":[]}}"""));
        using var client = this.Stubbed(handler);

        foreach (var call in new Func<Task>[] { () => client.Strategies.EnableAsync(StrategyId, "k-1"), () => client.Strategies.EnableWithResponseAsync(StrategyId, "k-1"), () => client.Strategies.EnableAsync(StrategyId) })
        {
            var error = await Assert.ThrowsAsync<TradersPostApiException>(call);

            Assert.Equal("unexpected_response", error.Code);
            Assert.True(error.OutcomeUnknown);
            Assert.False(error.Retryable);
            Assert.Equal(handler.Requests[^1].Headers["Idempotency-Key"], error.IdempotencyKey);
        }
    }

    [Fact]
    public async Task AnEmptySuccessOfAWriteIsAnUnknownOutcomeWithItsKey()
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.OK, ""));
        using var client = this.Stubbed(handler);

        var error = await Assert.ThrowsAsync<TradersPostApiException>(() => Call(client, "write", "k-1"));

        Assert.Equal("invalid_response", error.Code);
        Assert.True(error.OutcomeUnknown);
        Assert.Equal("k-1", error.IdempotencyKey);
    }

    /// <summary>A 2xx that cannot be read (a proxy's HTML page, cut off JSON) says the API may have done the write.</summary>
    [Theory]
    [InlineData("<html>Sign in</html>")]
    [InlineData("{\"dry_run\":")]
    public async Task AnUnreadableSuccessOfAWriteIsAnUnknownOutcomeWithItsKey(string body)
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.OK, body));
        using var client = this.Stubbed(handler);

        foreach (var kind in new[] { "write", "order" })
        {
            var error = await Assert.ThrowsAsync<TradersPostApiException>(() => Call(client, kind, "k-" + kind));

            Assert.Equal("invalid_response", error.Code);
            Assert.True(error.OutcomeUnknown);
            Assert.False(error.Retryable);
            Assert.Equal("k-" + kind, error.IdempotencyKey);
        }

        var read = await Assert.ThrowsAsync<TradersPostApiException>(() => Call(client, "read"));
        Assert.False(read.OutcomeUnknown);
    }

    [Fact]
    public async Task ACallerRepeatWithTheKeyOfTheFailureIsTheSameCall()
    {
        var calls = 0;
        var handler = new StubHandler(request => ++calls == 1 ? throw new HttpRequestException("connection reset") : Json(HttpStatusCode.OK, """{"dry_run":false,"result":{"id":"8f0c2b6e-4a1d-4f7e-9c35-2d1e7a9b0c11","enabled":true,"changed":true},"preview":null}"""));
        using var client = this.Stubbed(handler);

        var error = await Assert.ThrowsAsync<TradersPostConnectionException>(() => client.Strategies.EnableAsync(StrategyId));
        Assert.False(error.Retryable); // the same call again is only safe with its key
        await client.Strategies.EnableAsync(StrategyId, idempotencyKey: error.IdempotencyKey);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(handler.Requests[0].Headers["Idempotency-Key"], handler.Requests[1].Headers["Idempotency-Key"]);
    }

    [Fact]
    public async Task AFailedCallExposesEverythingTheCallerNeedsToDecideAndIsNeverSentAgain()
    {
        var body = """{"type":"about:blank","title":"Too many","status":429,"code":"rate_limited","detail":"Slow down.","request_id":"req-9","extra":"kept"}""";
        var handler = new StubHandler(request =>
        {
            var response = Json(HttpStatusCode.TooManyRequests, body);
            response.Headers.Add("Retry-After", "7");
            response.Headers.Add("X-RateLimit-Remaining", "0");

            return response;
        });
        using var client = this.Stubbed(handler);

        var error = await Assert.ThrowsAsync<TradersPostRateLimitException>(() => client.Strategies.EnableAsync(StrategyId, idempotencyKey: "enable-9"));

        Assert.Single(handler.Requests); // a 429 is advice to repeat, the SDK does not
        Assert.Equal(429, error.Status);
        Assert.Equal("rate_limited", error.Code);
        Assert.Equal("req-9", error.RequestId);
        Assert.Equal("Slow down.", error.Problem!.Detail);
        Assert.Equal(body, error.Body);
        Assert.Equal(TimeSpan.FromSeconds(7), error.RetryAfter);
        Assert.Equal("0", error.Headers["x-ratelimit-remaining"][0]);
        Assert.Contains("application/json", error.Headers["Content-Type"][0]);
        Assert.Equal("enable-9", error.IdempotencyKey);
        Assert.True(error.Retryable);
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("120", 120)]
    [InlineData(null, -1)]
    [InlineData("soon", -1)]
    public async Task RetryAfterIsReadAsDeltaSecondsOrNullWhenAbsentOrNotADate(string? header, double seconds)
    {
        var handler = new StubHandler(request =>
        {
            var response = Json(HttpStatusCode.ServiceUnavailable, """{"status":503,"title":"x","code":"unavailable"}""");
            if (header != null) response.Headers.TryAddWithoutValidation("Retry-After", header);

            return response;
        });
        using var client = this.Stubbed(handler);

        var error = await Assert.ThrowsAsync<TradersPostServerException>(() => client.Account.GetAsync());

        Assert.Equal(seconds < 0 ? (TimeSpan?)null : TimeSpan.FromSeconds(seconds), error.RetryAfter);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RetryAfterIsReadFromAnHttpDate()
    {
        var handler = new StubHandler(request =>
        {
            var response = Json(HttpStatusCode.TooManyRequests, """{"status":429,"title":"x","code":"rate_limited"}""");
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(90));

            return response;
        });
        using var client = this.Stubbed(handler);

        var error = await Assert.ThrowsAsync<TradersPostRateLimitException>(() => client.Account.GetAsync());

        Assert.InRange(error.RetryAfter!.Value.TotalSeconds, 60, 91);
    }

    [Fact]
    public async Task AMistakeOfTheCallerIsAnSdkErrorOutsideTheApiBranchThatIsNeverRetryable()
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.OK, "{}"));
        using var client = this.Stubbed(handler);

        var argument = await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => client.Strategies.GetAsync("not-an-id"));
        var configuration = Assert.Throws<TradersPostConfigurationException>(() => new TradersPostClient(new TradersPostClientOptions { Token = "t", Timeout = TimeSpan.FromSeconds(-5) }));
        var perCall = await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => client.Account.GetAsync(options: new TradersPostRequestOptions { Timeout = TimeSpan.FromSeconds(-1) }));
        var missing = await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => client.Strategies.CreateAsync(null!));

        foreach (TradersPostException error in new TradersPostException[] { argument, configuration, perCall, missing })
        {
            Assert.IsNotAssignableFrom<TradersPostApiException>(error);
            Assert.IsNotAssignableFrom<TradersPostConnectionException>(error);
            Assert.False(error.Retryable);
            Assert.False(error.OutcomeUnknown);
            Assert.Null(error.IdempotencyKey);
        }

        Assert.Empty(handler.Requests);
        Assert.Equal("body", missing.ParameterName);
        Assert.Throws<TradersPostConfigurationException>(() => new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler), CaCertificateFile = "ca.pem" }));
        Assert.Throws<TradersPostInvalidArgumentException>(() => new TradersPostClient(options: null!));
    }

    [Theory]
    [InlineData("Authorization")]
    [InlineData("authorization")]
    [InlineData("User-Agent")]
    [InlineData("Accept")]
    [InlineData("Idempotency-Key")]
    [InlineData("Content-Type")]
    public async Task AHeaderTheSdkOwnsIsRefusedOnAReadAndOnAWriteBeforeAnythingIsSent(string name)
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.OK, "{}"));
        using var client = this.Stubbed(handler);
        var options = new TradersPostRequestOptions { Headers = { [name] = "other" } };

        var read = await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => client.Account.GetAsync(options: options));
        var write = await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => client.Strategies.EnableAsync(StrategyId, options: options));
        var preview = await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => client.Strategies.PreviewEnableAsync(StrategyId, options: options));

        Assert.Empty(handler.Requests);
        Assert.All(new[] { read, write, preview }, error => Assert.Contains(name, error.Message, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ContentLengthStaysTheHttpStacksAndCannotCorruptTheRequest()
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.OK, Fixture("GET /v1/account")));
        using var client = this.Stubbed(handler);

        await client.Account.GetAsync(options: new TradersPostRequestOptions { Headers = { ["Content-Length"] = "999", ["X-Trace"] = "abc" } });

        Assert.Single(handler.Requests);
        Assert.Equal("abc", handler.Requests[0].Headers["X-Trace"]);
        Assert.StartsWith("https://api.traderspost.io/v1/account", handler.Requests[0].Uri);
    }

    [Fact]
    public async Task AnIdempotencyKeyOnAReadOrOnAPreviewIsRefusedAndAPreviewIsSentWithNoKeyAtAll()
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.OK, "{}"));
        using var client = this.Stubbed(handler);
        var keyed = new TradersPostRequestOptions { IdempotencyKey = "signal-1" };

        await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => client.Account.GetAsync(options: keyed));
        await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => client.Strategies.ListAsync(options: keyed));
        await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => client.Strategies.PreviewEnableAsync(StrategyId, options: keyed));
        await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => client.Orders.PreviewCreateAsync(StrategyId, new CreateOrderInput(symbol: "AAPL", side: OrderSide.Buy, orderType: OrderType.Market), options: keyed));
        Assert.Empty(handler.Requests);

        // A preview that is allowed goes out without an Idempotency-Key header (and a client that requires keys still previews).
        using var strict = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler), RequireIdempotencyKey = true });

        foreach (var preview in new Func<Task>[] { () => client.Strategies.PreviewEnableAsync(StrategyId), () => strict.Strategies.PreviewEnableAsync(StrategyId) })
        {
            await Assert.ThrowsAsync<TradersPostApiException>(preview); // the stub's {} is not a preview: the answer does not matter, the request does
        }

        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, seen =>
        {
            Assert.Contains("dry_run=true", seen.Uri);
            Assert.DoesNotContain(seen.Headers.Keys, name => string.Equals(name, "Idempotency-Key", StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public void ThereIsNoWayToPassAnIdempotencyKeyToAPreviewMethod()
    {
        var previews = typeof(ITradersPostClient).GetProperties()
            .SelectMany(property => property.PropertyType.GetMethods())
            .Where(method => method.Name.StartsWith("Preview", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(previews);
        Assert.All(previews, method => Assert.DoesNotContain(method.GetParameters(), parameter => string.Equals(parameter.Name, "idempotencyKey", StringComparison.OrdinalIgnoreCase)));
    }

    [Theory]
    [InlineData("https://proxy.example/tp", "https://proxy.example/tp/v1/account")]
    [InlineData("https://proxy.example/tp/", "https://proxy.example/tp/v1/account")]
    [InlineData("https://proxy.example/", "https://proxy.example/v1/account")]
    public async Task ThePathOfTheBaseUrlIsAPrefixOfEveryRestPathWithoutADoubleSlash(string baseUrl, string expected)
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.OK, "{}"));
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", BaseUrl = baseUrl, HttpClient = new HttpClient(handler) });

        try
        {
            await client.Account.GetAsync();
        }
        catch (TradersPostApiException)
        {
            // the stub's {} is not an account: the address is what is asserted
        }

        Assert.Equal(expected, handler.Requests[0].Uri);
    }

    // The one rule of outcome_unknown (sdks/README.md), pinned the same way in every SDK.
    [Fact]
    public async Task OutcomeUnknownFollowsTheOneRuleForOrderWritesOtherWritesAndReads()
    {
        async Task<TradersPostException> Failure(string kind, int status, bool retryAfter)
        {
            var handler = new StubHandler(request =>
            {
                var response = Json((HttpStatusCode)status, "{\"status\":" + status + ",\"title\":\"x\",\"code\":\"failed\"}");
                if (retryAfter) response.Headers.Add("Retry-After", "1");

                return response;
            });
            using var client = this.Stubbed(handler);

            return await Assert.ThrowsAnyAsync<TradersPostException>(() => Call(client, kind));
        }

        var orderFiveHundred = await Failure("order", 500, false);
        Assert.True(orderFiveHundred.OutcomeUnknown); // a plain 500 on an order write: it may have reached the broker
        Assert.False(orderFiveHundred.Retryable);

        var otherFiveHundred = await Failure("write", 500, false);
        Assert.False(otherFiveHundred.OutcomeUnknown); // a plain 500 on a write that is not at a broker: not unknown
        Assert.False(otherFiveHundred.Retryable);

        var bare = await Failure("write", 503, false);
        Assert.True(bare.OutcomeUnknown); // a bare 503 on a write
        Assert.False(bare.Retryable);

        var waiting = await Failure("write", 503, true);
        Assert.True(waiting.Retryable); // a 503 that says when to come back, on a write that is not at a broker
        Assert.False(waiting.OutcomeUnknown);

        foreach (var status in new[] { 429, 500, 502, 503, 504 })
        {
            Assert.False((await Failure("read", status, status == 503)).OutcomeUnknown, "a read is never unknown: " + status);
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<Seen, CancellationToken, Task<HttpResponseMessage>> answer;

        public StubHandler(Func<Seen, HttpResponseMessage> answer) => this.answer = (seen, _) => Task.FromResult(answer(seen));

        public StubHandler(Func<Seen, CancellationToken, Task<HttpResponseMessage>> answer) => this.answer = answer;

        public List<Seen> Requests { get; } = new List<Seen>();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.ToDictionary(header => header.Key, header => string.Join(",", header.Value));
            headers["User-Agent"] = request.Headers.UserAgent.ToString();
            var seen = new Seen(request.Method.Method, request.RequestUri!.ToString(), headers, request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            this.Requests.Add(seen);

            return await this.answer(seen, cancellationToken);
        }
    }
}
