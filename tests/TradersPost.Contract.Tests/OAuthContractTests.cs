using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using TradersPost.OAuth;
using Xunit;

namespace TradersPost.Contract.Tests;

// The OAuth helpers against the mock TradersPost API (contract/server.js): see ContractTests for CONTRACT_BASE_URL.
[Collection("contract")]
public class OAuthContractTests
{
    private static readonly HttpClient Http = new HttpClient();

    private static string BaseUrl()
    {
        var url = Environment.GetEnvironmentVariable("CONTRACT_BASE_URL");
        Skip.If(string.IsNullOrEmpty(url), "CONTRACT_BASE_URL is not set: start `node contract/server.js 8089` and set it to run the contract tests");

        return url!.TrimEnd('/');
    }

    private static OAuthClient Helpers(string baseUrl, OAuthOptions options)
    {
        options.BaseUrl = baseUrl;

        return new OAuthClient(options);
    }

    private static void Reset(string baseUrl) => Http.GetStringAsync(baseUrl + "/__reset").GetAwaiter().GetResult();

    private static List<string> BodiesTo(string baseUrl, string path)
    {
        var all = JsonDocument.Parse(Http.GetStringAsync(baseUrl + "/__requests").GetAwaiter().GetResult()).RootElement;

        return all.EnumerateArray().Where(item => item.GetProperty("path").GetString() == path).Select(item => item.GetProperty("body").GetString()!).ToList();
    }

    [SkippableFact]
    public async Task SigningInFromTheAuthorizationRequestToARefreshedToken()
    {
        var baseUrl = BaseUrl();
        Reset(baseUrl);

        using var bare = Helpers(baseUrl, new OAuthOptions { ClientId = "contract-public" });
        var meta = await bare.DiscoverAsync();

        Assert.True(meta.AuthorizationResponseIssParameterSupported);
        Assert.EndsWith("/oauth/token", meta.TokenEndpoint);

        using var helpers = new OAuthClient(new OAuthOptions { ClientId = "contract-public", BaseUrl = baseUrl }.WithMetadata(meta));
        var request = helpers.NewAuthorizationRequest("https://app.example/cb", Scope.Defaults);

        Assert.StartsWith(meta.AuthorizationEndpoint + "?", request.Url);

        var code = OAuthClient.ParseCallback("https://app.example/cb?code=contract-code&state=" + Uri.EscapeDataString(request.State) + "&iss=" + Uri.EscapeDataString(meta.Issuer), request.State, meta.Issuer);
        var set = await helpers.ExchangeAsync(code, "https://app.example/cb", request.CodeVerifier);

        Assert.Equal("contract-access-1", set.AccessToken);
        Assert.Equal("contract-refresh", set.RefreshToken);
        Assert.False(set.Expired(TimeSpan.Zero));

        var sent = BodiesTo(baseUrl, "/oauth/token")[0].Split('&').Select(part => part.Split('=', 2)).ToDictionary(pair => pair[0], pair => Uri.UnescapeDataString(pair[1].Replace('+', ' ')));

        var challenge = request.Url.Substring(request.Url.IndexOf('?') + 1).Split('&').Select(part => part.Split('=', 2)).Single(pair => pair[0] == "code_challenge")[1];

        Assert.Equal(request.CodeVerifier, sent["code_verifier"]);
        Assert.Equal(challenge, OAuthClient.CodeChallenge(sent["code_verifier"]));

        var renewed = await helpers.RefreshAsync(set.RefreshToken, new[] { Scope.ReadAccount });

        Assert.Equal("contract-access-2", renewed.AccessToken);
        Assert.Equal("contract-refresh-2", renewed.RefreshToken);
        Assert.Single(renewed.Scopes);
    }

    [SkippableFact]
    public async Task AConfidentialAppProvesItselfAsPostOrBasicAndAWrongSecretIsRefused()
    {
        var baseUrl = BaseUrl();

        foreach (var method in new[] { ClientAuthMethod.ClientSecretPost, ClientAuthMethod.ClientSecretBasic })
        {
            using var good = Helpers(baseUrl, new OAuthOptions { ClientId = "contract-confidential", ClientSecret = "contract-secret", ClientAuth = method });
            await good.RefreshAsync("contract-refresh");

            using var wrong = Helpers(baseUrl, new OAuthOptions { ClientId = "contract-confidential", ClientSecret = "wrong", ClientAuth = method });
            var refusal = await Assert.ThrowsAsync<OAuthException>(() => wrong.RefreshAsync("contract-refresh"));

            Assert.Equal("invalid_client", refusal.Code);
            Assert.Equal(401, refusal.Status);
            Assert.Equal(method == ClientAuthMethod.ClientSecretBasic, refusal.Challenge != null && refusal.Challenge.StartsWith("Basic", StringComparison.Ordinal));
        }
    }

    [SkippableFact]
    public async Task TheErrorsOfTheTokenEndpointAreOAuthExceptions()
    {
        var baseUrl = BaseUrl();
        using var helpers = Helpers(baseUrl, new OAuthOptions { ClientId = "contract-public" });
        var verifier = OAuthClient.NewCodeVerifier();
        var cases = new (string Name, Func<Task> Call, string Code)[]
        {
            ("a used code", () => helpers.ExchangeAsync("contract-used-code", "https://a/cb", verifier), "invalid_grant"),
            ("a revoked refresh token", () => helpers.RefreshAsync("contract-revoked"), "invalid_grant"),
            ("a scope the grant never had", () => helpers.RefreshAsync("contract-refresh", new[] { new Scope("read:everything") }), "invalid_scope"),
            ("another resource", () => helpers.RefreshAsync("contract-refresh", resource: "https://other.example/"), "invalid_target"),
        };

        foreach (var item in cases)
        {
            var refusal = await Assert.ThrowsAsync<OAuthException>(item.Call);

            Assert.True(item.Code == refusal.Code && refusal.Status == 400, item.Name);
        }

        using var limited = Helpers(baseUrl, new OAuthOptions { ClientId = "contract-limited" });
        var rate = await Assert.ThrowsAsync<OAuthException>(() => limited.RefreshAsync("contract-refresh"));

        Assert.Equal("temporarily_unavailable", rate.Code);
        Assert.Equal(429, rate.Status);
        Assert.Equal(TimeSpan.FromSeconds(1), rate.RetryAfter);
    }

    [SkippableFact]
    public async Task TheRefreshTokenRotatesAndAnOldOneRevokesTheChain()
    {
        var baseUrl = BaseUrl();
        using var helpers = Helpers(baseUrl, new OAuthOptions { ClientId = "contract-public" });
        const string chain = "contract-rot-csharp";

        var first = await helpers.RefreshAsync(chain + ".0");
        Assert.Equal(chain + ".1", first.RefreshToken);
        var second = await helpers.RefreshAsync(first.RefreshToken);
        Assert.Equal(chain + ".2", second.RefreshToken);

        foreach (var token in new[] { chain + ".0", chain + ".2" })
        {
            var refusal = await Assert.ThrowsAsync<OAuthException>(() => helpers.RefreshAsync(token));

            Assert.True(refusal.Code == "invalid_grant" && refusal.Status == 400, token);
        }
    }

    [SkippableFact]
    public async Task RegisteringAnAppAndReadingTheProtectedResource()
    {
        var baseUrl = BaseUrl();
        using var helpers = Helpers(baseUrl, new OAuthOptions());

        var publicApp = await helpers.RegisterAsync("My app", new[] { "https://app.example/cb" });

        Assert.Equal("contract-public", publicApp.ClientId);
        Assert.Equal(string.Empty, publicApp.ClientSecret);

        var confidential = await helpers.RegisterAsync(null, new[] { "https://app.example/cb" }, ClientAuthMethod.ClientSecretPost);

        Assert.Equal("contract-secret", confidential.ClientSecret);

        var refusal = await Assert.ThrowsAsync<OAuthException>(() => helpers.RegisterAsync(null, Enumerable.Repeat("https://app.example/cb", 21).ToList()));

        Assert.Equal("invalid_redirect_uri", refusal.Code);

        var resource = await helpers.ProtectedResourceAsync();

        Assert.Single(resource.AuthorizationServers);
    }
}
