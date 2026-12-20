using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute;
using TradersPost.Model;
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

    private static TradersPostClient NewClient(string baseUrl, string token = Token, int maxRetries = 2) =>
        new TradersPostClient(new TradersPostClientOptions { Token = token, BaseUrl = baseUrl, MaxRetries = maxRetries });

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

        Assert.True(enabled.VarEnabled); // the generator renames `enabled` to VarEnabled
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
            (402, typeof(TradersPostPermissionException)),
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

            var error = await Assert.ThrowsAnyAsync<TradersPostException>(() => NewClient(baseUrl, maxRetries: 0).Strategies.GetAsync(Scenario(status)));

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

        var limited = await Assert.ThrowsAsync<TradersPostRateLimitException>(() => NewClient(baseUrl, maxRetries: 0).Strategies.GetAsync(Scenario(429)));
        Assert.Equal(TimeSpan.FromSeconds(1), limited.RetryAfter);
        Assert.Equal("1", limited.Headers["retry-after"][0]);
    }

    [SkippableFact]
    public async Task ANotFoundIsNotRetried()
    {
        var baseUrl = BaseUrl();
        Get(baseUrl, "/__reset");

        await Assert.ThrowsAsync<TradersPostNotFoundException>(() => NewClient(baseUrl).Strategies.GetAsync(Scenario(404)));

        Assert.Equal(1, Get(baseUrl, "/__requests").GetArrayLength());
    }

    [SkippableFact]
    public async Task AWriteRetriedAfterA503CarriesTheSameIdempotencyKeyBothTimes()
    {
        var baseUrl = BaseUrl();
        Get(baseUrl, "/__reset");

        var enabled = await NewClient(baseUrl).Strategies.EnableAsync("00000000-0000-0000-0000-00000000f503");

        Assert.True(enabled.Changed);
        var seen = Get(baseUrl, "/__requests");
        Assert.Equal(2, seen.GetArrayLength());
        var key = seen[0].GetProperty("headers").GetProperty("idempotency-key").GetString();
        Assert.True(Guid.TryParse(key, out _));
        Assert.Equal(key, seen[1].GetProperty("headers").GetProperty("idempotency-key").GetString());
    }

    [SkippableFact]
    public async Task A429IsRetriedAfterTheWaitTheApiAsksFor()
    {
        var baseUrl = BaseUrl();
        Get(baseUrl, "/__reset");
        var started = DateTime.UtcNow;

        await NewClient(baseUrl).Strategies.EnableAsync("00000000-0000-0000-0000-00000000f429", "key-429");

        Assert.True(DateTime.UtcNow - started >= TimeSpan.FromSeconds(0.9), "Retry-After: 1 is waited for");
        var seen = Get(baseUrl, "/__requests");
        Assert.Equal(2, seen.GetArrayLength());
        Assert.Equal("key-429", seen[1].GetProperty("headers").GetProperty("idempotency-key").GetString());
    }

    [Fact]
    public void ThereIsNoClientWithoutAToken()
    {
        var previous = Environment.GetEnvironmentVariable("TRADERSPOST_TOKEN");
        Environment.SetEnvironmentVariable("TRADERSPOST_TOKEN", null);

        try
        {
            Assert.Throws<ArgumentException>(() => new TradersPostClient());
            Assert.Throws<ArgumentException>(() => new TradersPostClient(""));
            Assert.Throws<ArgumentException>(() => new TradersPostClient(new TradersPostClientOptions { Token = "  " }));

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
    public async Task AReadThatGotNoAnswerIsSentAgainAndThenReported()
    {
        var calls = 0;
        var handler = new StubHandler(request =>
        {
            calls++;
            return calls < 3 ? throw new HttpRequestException("connection reset") : Json(HttpStatusCode.OK, Fixture("GET /v1/account"));
        });
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler) });

        await client.Account.GetAsync();

        Assert.Equal(3, handler.Requests.Count);

        calls = -10;
        var error = await Assert.ThrowsAsync<TradersPostConnectionException>(() => client.Account.GetAsync());
        Assert.True(error.Retryable);
        Assert.Equal(0, error.Status);
        Assert.IsType<HttpRequestException>(error.InnerException);
    }

    [Fact]
    public async Task AWriteIsNotSentAgainAfterAConnectionResetOrATimeoutButIsWhenTheConnectionWasNeverMade()
    {
        var reset = new StubHandler(request => throw new HttpRequestException("connection reset"));
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(reset) });
        await Assert.ThrowsAsync<TradersPostConnectionException>(() => client.Strategies.EnableAsync(StrategyId));
        Assert.Single(reset.Requests);

        var slow = new StubHandler(async (request, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), token);
            return Json(HttpStatusCode.OK, "{}");
        });
        using var slowClient = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(slow), Timeout = TimeSpan.FromMilliseconds(100) });
        await Assert.ThrowsAsync<TradersPostTimeoutException>(() => slowClient.Strategies.EnableAsync(StrategyId));
        Assert.Single(slow.Requests);

        var refused = new StubHandler(request => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused"));
        using var refusedClient = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(refused), MaxRetries = 1 });
        await Assert.ThrowsAsync<TradersPostConnectionException>(() => refusedClient.Strategies.EnableAsync(StrategyId));
        Assert.Equal(2, refused.Requests.Count);
        Assert.Single(refused.Requests.Select(request => request.Headers["Idempotency-Key"]).Distinct());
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

        var refused = await Assert.ThrowsAsync<ArgumentException>(() => client.Strategies.EnableAsync(StrategyId));
        Assert.Equal("idempotencyKey", refused.ParamName);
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
    [InlineData(502, null, null)]
    [InlineData(504, "1", null)]
    [InlineData(503, null, null)]
    [InlineData(503, "0", "true")]
    public async Task AWriteIsNotSentAgainAfterAnAnswerThatMayHaveRunIt(int status, string? retryAfter, string? kept)
    {
        var handler = new StubHandler(request =>
        {
            var response = Json((HttpStatusCode)status, """{"status":503,"title":"x","code":"unavailable","type":"about:blank"}""");
            if (retryAfter != null) response.Headers.Add("Retry-After", retryAfter);
            if (kept != null) response.Headers.Add("Idempotency-Key-Kept", kept);
            return response;
        });
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler) });

        await Assert.ThrowsAsync<TradersPostServerException>(() => client.Strategies.EnableAsync(StrategyId));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AWriteIsNotSentAgainAfterA503ThatSaysTheOutcomeIsUnknown()
    {
        var handler = new StubHandler(request =>
        {
            var response = Json(HttpStatusCode.ServiceUnavailable, """{"status":503,"title":"x","code":"outcome_unknown","type":"about:blank","outcome_unknown":true}""");
            response.Headers.Add("Retry-After", "0");
            return response;
        });
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler) });

        await Assert.ThrowsAsync<TradersPostServerException>(() => client.Strategies.EnableAsync(StrategyId));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AWriteIsSentAgainWithTheSameKeyAfterA503WithRetryAfter()
    {
        var calls = 0;
        var handler = new StubHandler(request =>
        {
            if (++calls == 1)
            {
                var busy = Json(HttpStatusCode.ServiceUnavailable, """{"status":503,"title":"x","code":"idempotency_unavailable","type":"about:blank"}""");
                busy.Headers.Add("Retry-After", "0");
                return busy;
            }

            return Json(HttpStatusCode.OK, """{"dry_run":false,"result":{"id":"8f0c2b6e-4a1d-4f7e-9c35-2d1e7a9b0c11","enabled":true,"changed":true},"preview":null}""");
        });
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler) });

        await client.Strategies.EnableAsync(StrategyId);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Single(handler.Requests.Select(request => request.Headers["Idempotency-Key"]).Distinct());
    }

    [Theory]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task AReadIsSentAgainAfterA502A503Or504(int status)
    {
        var calls = 0;
        var handler = new StubHandler(request => ++calls < 3 ? Json((HttpStatusCode)status, """{"status":502,"title":"x","code":"bad_gateway","type":"about:blank"}""") : Json(HttpStatusCode.OK, Fixture("GET /v1/account")));
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler) });

        await client.Account.GetAsync();

        Assert.Equal(3, handler.Requests.Count);
    }

    [SkippableFact]
    public async Task AReadIsSentAgainAfterTheMocksFirst503()
    {
        var baseUrl = BaseUrl();
        Get(baseUrl, "/__reset");

        // The retry gets the normal answer, which for this operation the mock has no example of: a 404 after the 503.
        await Assert.ThrowsAsync<TradersPostNotFoundException>(() => NewClient(baseUrl).Strategies.GetAsync("00000000-0000-0000-0000-00000000f503"));

        Assert.Equal(2, Get(baseUrl, "/__requests").GetArrayLength());
    }

    [Fact]
    public async Task AnAttemptThatTakesLongerThanTheTimeoutIsATimeoutException()
    {
        var handler = new StubHandler(async (request, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), token);
            return Json(HttpStatusCode.OK, "{}");
        });
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler), Timeout = TimeSpan.FromMilliseconds(100), MaxRetries = 0 });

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
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler), MaxRetries = 0 });

        await client.Strategies.UpdateAsync(StrategyId, body: new UpdateStrategyInput { Name = "y" });
        await client.Strategies.UpdateAsync(StrategyId, body: new UpdateStrategyInput { AllowAnyTicker = false, IgnoreExits = true });

        SameJson("{\"name\":\"y\"}", handler.Requests[0].Body);
        await client.Strategies.UpdateAsync(StrategyId, body: new UpdateStrategyInput { StrikeCount = null, Name = "z" });
        SameJson("{\"strike_count\":null,\"name\":\"z\"}", handler.Requests[2].Body);
        Assert.Equal("PATCH", handler.Requests[0].Method);
        SameJson("{\"ignore_exits\":true,\"allow_any_ticker\":false}", handler.Requests[1].Body);

        var created = new StubHandler(request => Json(HttpStatusCode.Created, """{"dry_run":false,"result":""" + strategy + ""","preview":null}"""));
        using var other = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(created), MaxRetries = 0 });
        await other.Strategies.CreateAsync(new CreateStrategyInput(name: "x") { AllowAnyTicker = true });
        SameJson("{\"name\":\"x\",\"allow_any_ticker\":true}", created.Requests[0].Body);
    }

    [Fact]
    public async Task AValueTheSdkDoesNotKnowIsKeptAndASparseAnswerReads()
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.OK, """{"data":[{"id":"5b1f0c3e-6d2a-4e8b-9a47-0c1d2e3f4a5b","name":"A","style":"holographic","asset_class":"spaceship"}],"pagination":{"has_more":false,"next_cursor":null}}"""));
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler), MaxRetries = 0 });

        var page = await client.Strategies.ListAsync(fields: "id,name,style");
        var strategy = Assert.Single(page.Data);

        Assert.Equal("A", strategy.Name);
        Assert.Equal("holographic", strategy.Style.Value);
        Assert.False(strategy.Style.IsKnown);
        Assert.Equal("spaceship", strategy.AssetClass.ToString());
        Assert.Null(strategy.Description);
        Assert.Contains("holographic", strategy.ToString());
    }

    [Fact]
    public async Task AnAnswerThatCannotBeReadReportsTheStatusTheApiSent()
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.OK, "<html>maintenance</html>"));
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler), MaxRetries = 0 });

        var error = await Assert.ThrowsAsync<TradersPostException>(() => client.Strategies.ListAsync());

        Assert.Equal(200, error.Status);
        Assert.Equal("invalid_response", error.Code);
        Assert.False(error.Retryable);
    }

    [Fact]
    public async Task ABadRequestIsABadRequestException()
    {
        var handler = new StubHandler(request => Json(HttpStatusCode.BadRequest, """{"type":"about:blank","title":"Bad request","status":400,"code":"invalid_cursor","detail":"The cursor is not valid."}"""));
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler), MaxRetries = 0 });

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
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler), MaxRetries = 0 });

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

        var error = await Assert.ThrowsAsync<ArgumentException>(() => client.Strategies.GetAsync("not-an-id"));

        Assert.Equal("id", error.ParamName);
        Assert.Equal("token", Assert.Throws<ArgumentException>(() => new TradersPostClient("")).ParamName);
        Assert.False(string.IsNullOrEmpty(TradersPostClient.Version));
    }

    [Fact]
    public async Task TheBaseUrlComesFromTheEnvironmentWhenNotSet()
    {
        var previous = Environment.GetEnvironmentVariable("TRADERSPOST_BASE_URL");
        Environment.SetEnvironmentVariable("TRADERSPOST_BASE_URL", "https://staging.example.test/");

        try
        {
            var handler = new StubHandler(request => Json(HttpStatusCode.OK, Fixture("GET /v1/account")));
            using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler) });
            await client.Account.GetAsync();

            Assert.Equal("https://staging.example.test/v1/account", handler.Requests[0].Uri);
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
        using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(handler), MaxRetries = 0 });

        await client.Orders.ListAsync(StrategyId, symbols: new[] { "AAPL", "MSFT" });
        await client.Signals.ListAsync(dateRange: DateRange.Custom, start: new DateTimeOffset(2026, 1, 31, 9, 30, 0, TimeSpan.FromHours(-5)));

        Assert.True(System.Text.RegularExpressions.Regex.IsMatch(handler.Requests[0].Uri, "symbols=AAPL(,|%2C)MSFT", System.Text.RegularExpressions.RegexOptions.IgnoreCase), handler.Requests[0].Uri);
        Assert.True(System.Text.RegularExpressions.Regex.IsMatch(handler.Requests[1].Uri, "start=2026-01-31T09(:|%3A)30(:|%3A)00-05(:|%3A)00", System.Text.RegularExpressions.RegexOptions.IgnoreCase), handler.Requests[1].Uri);
    }

    private static void SameJson(string expected, string actual) =>
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(expected), System.Text.Json.Nodes.JsonNode.Parse(actual)), actual);

    [Fact]
    public async Task ACallThatReachesTheBrokerIsSentAgainAfterA429AndNothingElse()
    {
        HttpResponseMessage Answer(HttpStatusCode status)
        {
            var response = Json(status, """{"type":"about:blank","title":"x","status":0,"code":"x"}""");
            response.Headers.Add("Retry-After", "0");

            return response;
        }

        var unavailable = new StubHandler(request => Answer(HttpStatusCode.ServiceUnavailable));
        using var first = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(unavailable), MaxRetries = 2 });
        await Assert.ThrowsAsync<TradersPostServerException>(() => first.Positions.CloseAllAsync(StrategyId));
        Assert.Single(unavailable.Requests); // a 503 may hide a close that ran: not sent again, Retry-After or not

        var limited = new StubHandler(request => Answer(HttpStatusCode.TooManyRequests));
        using var second = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(limited), MaxRetries = 2 });
        await Assert.ThrowsAsync<TradersPostRateLimitException>(() => second.Positions.CloseAsync(StrategyId, "AAPL"));
        Assert.Equal(3, limited.Requests.Count);
        Assert.Single(limited.Requests.Select(request => request.Headers["Idempotency-Key"]).Distinct());

        // an ordinary write keeps the rule: a 503 that says when to come back is sent again
        var ordinary = new StubHandler(request => Answer(HttpStatusCode.ServiceUnavailable));
        using var third = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(ordinary), MaxRetries = 2 });
        await Assert.ThrowsAsync<TradersPostServerException>(() => third.Strategies.EnableAsync(StrategyId));
        Assert.Equal(3, ordinary.Requests.Count);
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
