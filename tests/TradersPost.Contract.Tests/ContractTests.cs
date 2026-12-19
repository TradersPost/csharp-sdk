using System;
using System.Net.Http;
using System.Text.Json;
using TradersPost.Api;
using TradersPost.Client;
using TradersPost.Model;
using Xunit;

namespace TradersPost.Contract.Tests;

// Runs the generated client against the mock TradersPost API (contract/server.js). Set CONTRACT_BASE_URL to its address;
// without it the tests are skipped, so a plain local test run stays green. CI sets it and fails if it is missing.
[Collection("contract")]
public class ContractTests
{
    private const string Token = "contract-test-token";
    private static readonly HttpClient Http = new HttpClient();

    private static string BaseUrl()
    {
        var url = Environment.GetEnvironmentVariable("CONTRACT_BASE_URL");
        Skip.If(string.IsNullOrEmpty(url), "CONTRACT_BASE_URL is not set: start `node contract/server.js 8089` and set it to run the contract tests");
        return url!.TrimEnd('/');
    }

    private static Configuration Config(string baseUrl, string token) =>
        new Configuration { BasePath = baseUrl, AccessToken = token };

    private static JsonElement Get(string baseUrl, string path)
    {
        var body = Http.GetStringAsync(baseUrl + path).GetAwaiter().GetResult();
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    [SkippableFact]
    public void AccountGetWithTheRightTokenParsesTheAccount()
    {
        var baseUrl = BaseUrl();
        Get(baseUrl, "/__reset");

        var account = new AccountApi(Config(baseUrl, Token)).AccountGet();

        Assert.Equal("9a4c2e17-3d58-4b60-a1f9-7c0e5d8b3a26", account.Id);
        Assert.Equal("Wage Capital", account.Name);
        Assert.True(account.IsActive);
        Assert.Equal("America/New_York", account.Timezone);

        var seen = Get(baseUrl, "/__requests");
        Assert.Equal(1, seen.GetArrayLength());
        Assert.Equal("Bearer " + Token, seen[0].GetProperty("headers").GetProperty("authorization").GetString());
        Assert.StartsWith("traderspost-dotnet/", seen[0].GetProperty("headers").GetProperty("user-agent").GetString());
    }

    [SkippableFact]
    public void AccountGetWithAWrongTokenRaisesTheTypedApiException()
    {
        var baseUrl = BaseUrl();
        Get(baseUrl, "/__reset");

        var error = Assert.Throws<ApiException>(() => new AccountApi(Config(baseUrl, "wrong-token")).AccountGet());

        Assert.Equal(401, error.ErrorCode);
        var problem = JsonDocument.Parse(error.ErrorContent.ToString()!).RootElement;
        Assert.Equal("invalid_token", problem.GetProperty("code").GetString());
    }

    [SkippableFact]
    public void StrategiesEnableSendsTheIdempotencyKeyAndParsesTheResult()
    {
        var baseUrl = BaseUrl();
        Get(baseUrl, "/__reset");
        // The id parameter of the generated method is a Guid, so "strat-1" cannot be used here; the mock accepts any id.
        var id = Guid.Parse("5b1f0c3e-6d2a-4e8b-9a47-0c1d2e3f4a5b");

        var outcome = new StrategiesApi(Config(baseUrl, Token)).StrategiesEnable(id, "key-123");

        var written = outcome.GetStrategiesEnableWritten();
        Assert.False(written.DryRun);
        Assert.True(written.Result.VarEnabled); // the generator renames `enabled` to VarEnabled
        Assert.True(written.Result.Changed);

        var seen = Get(baseUrl, "/__requests");
        Assert.Equal(1, seen.GetArrayLength());
        var request = seen[0];
        Assert.Equal("POST", request.GetProperty("method").GetString());
        Assert.Equal("/v1/strategies/" + id + "/enable", request.GetProperty("path").GetString());
        Assert.Equal("key-123", request.GetProperty("headers").GetProperty("idempotency-key").GetString());
        Assert.Equal("Bearer " + Token, request.GetProperty("headers").GetProperty("authorization").GetString());
    }

    [SkippableFact]
    public void StrategiesEnableWithDryRunPicksThePreviewedBranch()
    {
        var baseUrl = BaseUrl();
        Get(baseUrl, "/__reset");
        var id = Guid.Parse("5b1f0c3e-6d2a-4e8b-9a47-0c1d2e3f4a5b");

        var outcome = new StrategiesApi(Config(baseUrl, Token)).StrategiesEnable(id, dryRun: true);

        Assert.IsType<StrategiesEnablePreviewed>(outcome.ActualInstance);
        var previewed = outcome.GetStrategiesEnablePreviewed();
        Assert.True(previewed.DryRun);
        Assert.Null(previewed.Result);
        Assert.Single(previewed.Preview.WouldChange);
        Assert.Equal("b80bb774-0288-4fda-81f2-01890375a60c", previewed.Preview.WouldChange[0].Id.ToString());
        Assert.Equal("Momentum", previewed.Preview.WouldChange[0].Name);

        var seen = Get(baseUrl, "/__requests");
        Assert.Equal(1, seen.GetArrayLength());
        Assert.Equal("POST", seen[0].GetProperty("method").GetString());
        Assert.Equal("/v1/strategies/" + id + "/enable", seen[0].GetProperty("path").GetString());
        Assert.Equal("true", seen[0].GetProperty("query").GetProperty("dry_run").GetString());
    }
}
