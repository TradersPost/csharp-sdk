using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TradersPost.OAuth;
using Xunit;

namespace TradersPost.Contract.Tests;

// The OAuth helpers against a stub transport (no network): what is put on the wire and how each answer is read.
public partial class OAuthTests
{
    private const string GoodToken = "{\"access_token\":\"a1\",\"token_type\":\"Bearer\",\"expires_in\":3600,\"refresh_token\":\"r2\",\"scope\":\"read:account read:trading\"}";

    private static JsonElement Vectors() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "oauth-vectors.json"))).RootElement.Clone();

    private static string Verifier() => Vectors().GetProperty("pkce").GetProperty("verifier").GetString()!;

    private static OAuthClient Helpers(Stub stub, OAuthOptions? options = null)
    {
        options ??= new OAuthOptions();
        options.BaseUrl ??= "https://api.example";
        options.HttpClient = new HttpClient(stub);

        return new OAuthClient(options);
    }

    [Fact]
    public void TheCodeChallengeIsTheOneOfTheRfc7636Example()
    {
        var pkce = Vectors().GetProperty("pkce");

        Assert.Equal(pkce.GetProperty("challenge").GetString(), OAuthClient.CodeChallenge(pkce.GetProperty("verifier").GetString()!));
    }

    [Fact]
    public void ACodeVerifierIsRandomAndAllowedByTheStandard()
    {
        var first = OAuthClient.NewCodeVerifier();

        Assert.Matches(@"^[A-Za-z0-9\-._~]{43}$", first);
        Assert.NotEqual(first, OAuthClient.NewCodeVerifier());
    }

    [Fact]
    public void TheScopesAndTheDefaultsAreTheOnesOfTheApi()
    {
        var vectors = Vectors();
        var all = new[] { Scope.ReadAccount, Scope.ReadTrading, Scope.WriteConfig, Scope.WriteTradingPaper, Scope.WriteTradingLive, Scope.StreamMarket, Scope.StreamTrading };

        Assert.Equal(vectors.GetProperty("scopes").EnumerateArray().Select(item => item.GetString()), all.Select(scope => scope.Value));
        Assert.Equal(vectors.GetProperty("defaultScopes").EnumerateArray().Select(item => item.GetString()), Scope.Defaults.Select(scope => scope.Value));
        Assert.DoesNotContain(Scope.WriteTradingLive, Scope.Defaults);
        Assert.Equal(new Scope("read:account"), Scope.ReadAccount);
    }

    [Fact]
    public void AnAuthorizationRequestCarriesPkceAndAState()
    {
        using var helpers = new OAuthClient(new OAuthOptions { ClientId = "app-1" });

        var request = helpers.NewAuthorizationRequest("https://app.example/cb", new[] { Scope.ReadAccount, Scope.WriteTradingLive }, resource: "https://api.traderspost.io/");

        Assert.StartsWith(OAuthClient.DefaultAuthorizationUrl + "?", request.Url);
        var query = Query(request.Url);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal("app-1", query["client_id"]);
        Assert.Equal("https://app.example/cb", query["redirect_uri"]);
        Assert.Equal("read:account write:trading:live", query["scope"]);
        Assert.Equal(request.State, query["state"]);
        Assert.Equal(OAuthClient.CodeChallenge(request.CodeVerifier), query["code_challenge"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal("https://api.traderspost.io/", query["resource"]);
        Assert.True(request.State.Length >= 32, "24 random bytes make 32 characters");
        Assert.Matches(@"^[A-Za-z0-9\-._~]{43}$", request.CodeVerifier);
        Assert.DoesNotContain(request.CodeVerifier, request.ToString());
    }

    [Fact]
    public void AnAuthorizationRequestWithoutScopesLeavesThemOutSoTheServerAsksForTheReadOnes()
    {
        using var helpers = new OAuthClient(new OAuthOptions { ClientId = "app-1" });

        var request = helpers.NewAuthorizationRequest("https://app.example/cb", state: "mine");
        var query = Query(request.Url);

        Assert.False(query.ContainsKey("scope"));
        Assert.Equal("mine", query["state"]);
        Assert.Equal("mine", request.State);
    }

    [Fact]
    public void AnAuthorizationRequestRefusesAnEmptyClientIdAndAnEmptyRedirectUri()
    {
        using var noApp = new OAuthClient(new OAuthOptions());

        Assert.Throws<TradersPostInvalidArgumentException>(() => noApp.NewAuthorizationRequest("https://app.example/cb"));

        using var app = new OAuthClient(new OAuthOptions { ClientId = "app-1" });

        Assert.Throws<TradersPostInvalidArgumentException>(() => app.NewAuthorizationRequest(string.Empty));
        Assert.Throws<TradersPostInvalidArgumentException>(() => app.NewAuthorizationRequest(null!));
    }

    [Fact]
    public void AnAuthorizationRequestForAnotherServerNeedsItsSignInPage()
    {
        using var bare = new OAuthClient(new OAuthOptions { ClientId = "app-1", BaseUrl = "http://127.0.0.1:9" });

        Assert.Throws<TradersPostInvalidArgumentException>(() => bare.NewAuthorizationRequest("https://app.example/cb"));

        var options = new OAuthOptions { ClientId = "app-1", BaseUrl = "http://127.0.0.1:9" }.WithMetadata(new OAuthMetadata { AuthorizationEndpoint = "http://127.0.0.1:9/oauth/authorize" });
        using var informed = new OAuthClient(options);

        Assert.StartsWith("http://127.0.0.1:9/oauth/authorize?", informed.NewAuthorizationRequest("https://app.example/cb").Url);
    }

    [Fact]
    public void TheRedirectIsReadAsTheVectorsSay()
    {
        var callbacks = Vectors().GetProperty("callbacks");
        var state = callbacks.GetProperty("state").GetString()!;
        var issuer = callbacks.GetProperty("issuer").GetString()!;

        foreach (var item in callbacks.GetProperty("cases").EnumerateArray())
        {
            var name = item.GetProperty("name").GetString();
            var url = item.GetProperty("url").GetString()!;

            if (item.TryGetProperty("code", out var code))
            {
                Assert.True(code.GetString() == OAuthClient.ParseCallback(url, state, issuer), name);
            }
            else if (item.TryGetProperty("error", out var error))
            {
                var refusal = Assert.Throws<OAuthException>(() => OAuthClient.ParseCallback(url, state, issuer));

                Assert.True(error.GetString() == refusal.Code && (!item.TryGetProperty("description", out var description) || description.GetString() == refusal.Description) && refusal.Status == 0, name);
            }
            else
            {
                var expected = item.GetProperty("failure").GetString() switch
                {
                    "state" => OAuthException.StateMismatch,
                    "issuer" => OAuthException.IssuerMismatch,
                    _ => OAuthException.MissingCode,
                };

                var failure = Assert.Throws<OAuthException>(() => OAuthClient.ParseCallback(url, state, issuer));

                Assert.True(expected == failure.Code && failure.Status == 0 && !failure.Retryable, name);
            }
        }
    }

    [Fact]
    public void ACallbackThatIsNotAnAbsoluteAddressIsAnInvalidArgumentNotAStateMismatch()
    {
        foreach (var url in new[] { string.Empty, "   ", "/cb?code=x&state=s&iss=i", "cb?code=x&state=s&iss=i", "http://[bad" })
        {
            Assert.Throws<TradersPostInvalidArgumentException>(() => OAuthClient.ParseCallback(url, "s", "i"));
        }
    }

    [Fact]
    public void ACallbackNeedsTheStateAndTheIssuerToCompareWith()
    {
        Assert.Throws<TradersPostInvalidArgumentException>(() => OAuthClient.ParseCallback("https://a.example/cb?code=x", string.Empty, "https://api.example"));
        Assert.Throws<TradersPostInvalidArgumentException>(() => OAuthClient.ParseCallback("https://a.example/cb?code=x&state=s", "s", string.Empty));
    }

    [Fact]
    public void ACallbackWithEscapesIsDecodedAsUtf8AndAPlusIsASpace()
    {
        var refusal = Assert.Throws<OAuthException>(() => OAuthClient.ParseCallback("com.example.app:/cb?error=access_denied&error_description=caf%C3%A9+au+lait&state=s&iss=i", "s", "i"));

        Assert.Equal("café au lait", refusal.Description);
    }

    [Fact]
    public async Task APublicAppExchangesTheCodeWithItsClientIdAndTheVerifierAndNoSecret()
    {
        var stub = new Stub(200, GoodToken);
        using var helpers = Helpers(stub, new OAuthOptions { ClientId = "app-1" });
        var before = DateTimeOffset.UtcNow;

        var set = await helpers.ExchangeAsync("c1", "https://app.example/cb", Verifier(), "https://api.traderspost.io/");

        Assert.Equal("authorization_code", stub.Form["grant_type"]);
        Assert.Equal("c1", stub.Form["code"]);
        Assert.Equal("https://app.example/cb", stub.Form["redirect_uri"]);
        Assert.Equal(Verifier(), stub.Form["code_verifier"]);
        Assert.Equal("app-1", stub.Form["client_id"]);
        Assert.Equal("https://api.traderspost.io/", stub.Form["resource"]);
        Assert.False(stub.Form.ContainsKey("client_secret"));
        Assert.Null(stub.Last!.Headers.Authorization);
        Assert.Equal("/oauth/token", stub.Last.RequestUri!.AbsolutePath);
        Assert.Equal("application/x-www-form-urlencoded", stub.ContentType);
        Assert.Equal("application/json", stub.Last.Headers.Accept.ToString());
        Assert.StartsWith("traderspost-dotnet/", stub.Last.Headers.UserAgent.ToString());
        Assert.Equal("a1", set.AccessToken);
        Assert.Equal("r2", set.RefreshToken);
        Assert.Equal("Bearer", set.TokenType);
        Assert.Equal(new[] { Scope.ReadAccount, Scope.ReadTrading }, set.Scopes);
        Assert.True(set.ExpiresAt > before.AddMinutes(59));
        Assert.False(set.Expired(TimeSpan.Zero));
        Assert.True(set.Expired(TimeSpan.FromHours(2)));
    }

    [Fact]
    public async Task AConfidentialAppSendsItsSecretInTheBodyOrAsBasicNeverBoth()
    {
        var stub = new Stub(200, GoodToken);

        using (var post = Helpers(stub, new OAuthOptions { ClientId = "app 1", ClientSecret = "s:3cret" }))
        {
            await post.ExchangeAsync("c", "https://a/cb", Verifier());
        }

        Assert.Equal("s:3cret", stub.Form["client_secret"]);
        Assert.Equal("app 1", stub.Form["client_id"]);
        Assert.Null(stub.Last!.Headers.Authorization);

        using (var basic = Helpers(stub, new OAuthOptions { ClientId = "app 1", ClientSecret = "s:3cret", ClientAuth = ClientAuthMethod.ClientSecretBasic }))
        {
            await basic.ExchangeAsync("c", "https://a/cb", Verifier());
        }

        Assert.Equal("Basic", stub.Last!.Headers.Authorization!.Scheme);
        Assert.Equal("app+1:s%3A3cret", Encoding.UTF8.GetString(Convert.FromBase64String(stub.Last.Headers.Authorization.Parameter!)));
        Assert.False(stub.Form.ContainsKey("client_secret"));
        Assert.False(stub.Form.ContainsKey("client_id"));
    }

    [Fact]
    public async Task TheBasicHeaderIsTheOneOfTheVector()
    {
        var basic = Vectors().GetProperty("basic");
        var stub = new Stub(200, GoodToken);

        using var helpers = Helpers(stub, new OAuthOptions { ClientId = basic.GetProperty("clientId").GetString(), ClientSecret = basic.GetProperty("clientSecret").GetString(), ClientAuth = ClientAuthMethod.ClientSecretBasic });
        await helpers.ExchangeAsync("c", "https://a/cb", Verifier());

        Assert.Equal(basic.GetProperty("authorization").GetString(), stub.Last!.Headers.Authorization!.ToString());
        Assert.Equal(basic.GetProperty("encoded").GetString(), Encoding.UTF8.GetString(Convert.FromBase64String(stub.Last.Headers.Authorization.Parameter!)));
    }

    [Fact]
    public async Task ARefreshKeepsTheOldRefreshTokenWhenTheAnswerHasNoNewOneAndCanAskForFewerScopes()
    {
        var stub = new Stub(200, "{\"access_token\":\"a9\",\"token_type\":\"Bearer\",\"expires_in\":60,\"scope\":\"read:account\"}");
        using var helpers = Helpers(stub, new OAuthOptions { ClientId = "app-1" });

        var set = await helpers.RefreshAsync("r1", new[] { Scope.ReadAccount });

        Assert.Equal("refresh_token", stub.Form["grant_type"]);
        Assert.Equal("r1", stub.Form["refresh_token"]);
        Assert.Equal("read:account", stub.Form["scope"]);
        Assert.Equal("app-1", stub.Form["client_id"]);
        Assert.Equal("a9", set.AccessToken);
        Assert.Equal("r1", set.RefreshToken);
    }

    [Fact]
    public async Task AnErrorOfTheTokenEndpointIsAnOAuthExceptionWithTheStatusTheChallengeAndTheWait()
    {
        var stub = new Stub(429, "{\"error\":\"temporarily_unavailable\",\"error_description\":\"Too many requests.\"}");
        stub.Headers["Retry-After"] = "7";
        stub.Headers["WWW-Authenticate"] = "Basic realm=\"oauth\"";
        using var helpers = Helpers(stub, new OAuthOptions { ClientId = "app-1" });

        var refusal = await Assert.ThrowsAsync<OAuthException>(() => helpers.RefreshAsync("r1"));

        Assert.Equal("temporarily_unavailable", refusal.Code);
        Assert.Equal(429, refusal.Status);
        Assert.Equal(TimeSpan.FromSeconds(7), refusal.RetryAfter);
        Assert.Equal("Basic realm=\"oauth\"", refusal.Challenge);
        Assert.Equal("Too many requests.", refusal.Description);
        Assert.Contains("temporarily_unavailable", refusal.Message);
        Assert.DoesNotContain("r1", refusal.Message);
        Assert.IsNotType<TradersPostApiException>(refusal);
    }

    [Fact]
    public async Task AnAnswerThatIsNotOAuthIsABadResponse()
    {
        var stub = new Stub(307, string.Empty);
        using var helpers = Helpers(stub, new OAuthOptions { ClientId = "app-1" });

        var refusal = await Assert.ThrowsAsync<OAuthException>(() => helpers.RefreshAsync("r1"));

        Assert.Equal(OAuthException.BadResponse, refusal.Code);
        Assert.Equal(307, refusal.Status);

        var html = new Stub(502, "<html>Bad gateway</html>");
        using var behind = Helpers(html, new OAuthOptions { ClientId = "app-1" });

        Assert.Equal(OAuthException.BadResponse, (await Assert.ThrowsAsync<OAuthException>(() => behind.DiscoverAsync())).Code);

        var notJson = new Stub(200, "nope");
        using var broken = Helpers(notJson, new OAuthOptions { ClientId = "app-1" });

        Assert.Equal(OAuthException.BadResponse, (await Assert.ThrowsAsync<OAuthException>(() => broken.DiscoverAsync())).Code);
    }

    [Fact]
    public async Task EveryAnswerThatIsNotAnOAuthAnswerIsABadResponse()
    {
        var cases = new (string Name, int Status, string Body)[]
        {
            ("500 with an HTML body", 500, "<html>Internal error</html>"),
            ("200 with a body that is not JSON", 200, "nope"),
            ("200 with a JSON array", 200, "[]"),
            ("200 with no access_token", 200, "{\"token_type\":\"Bearer\"}"),
            ("200 with an access_token that is not a string", 200, "{\"access_token\":42}"),
            ("200 with an empty access_token", 200, "{\"access_token\":\"\"}"),
            ("200 with a token type that is not bearer", 200, "{\"access_token\":\"a\",\"token_type\":\"mac\"}"),
            ("200 with a body over 1 MiB", 200, "{\"access_token\":\"a\",\"scope\":\"" + new string('x', (1 << 20) + 10) + "\"}"),
            ("400 with a body over 1 MiB", 400, "{\"error\":\"invalid_grant\",\"error_description\":\"" + new string('x', (1 << 20) + 10) + "\"}"),
        };

        foreach (var item in cases)
        {
            using var helpers = Helpers(new Stub(item.Status, item.Body), new OAuthOptions { ClientId = "app-1" });
            var refusal = await Assert.ThrowsAsync<OAuthException>(() => helpers.RefreshAsync("r1"));

            Assert.True(refusal.Code == OAuthException.BadResponse && refusal.Status == item.Status, item.Name);
        }
    }

    [Fact]
    public async Task ABearerTokenTypeIsAcceptedInAnyCaseOrAbsentOrNull()
    {
        foreach (var type in new[] { "\"token_type\":\"bearer\"", "\"token_type\":\"BEARER\"", "\"token_type\":null", "\"token_type\":\"\"", "\"token_type\":5", "\"x\":1" })
        {
            using var helpers = Helpers(new Stub(200, "{\"access_token\":\"a\"," + type + "}"), new OAuthOptions { ClientId = "app-1" });

            var set = await helpers.RefreshAsync("r1");

            Assert.True("a" == set.AccessToken && set.TokenType.Equals("bearer", StringComparison.OrdinalIgnoreCase), type);
        }
    }

    [Fact]
    public async Task AQuirkOfASecondaryFieldNeverLosesTheTokens()
    {
        var stub = new Stub(200, "{\"access_token\":\"a1\",\"token_type\":null,\"expires_in\":\"3600\",\"scope\":null,\"refresh_token\":7}");
        using var helpers = Helpers(stub, new OAuthOptions { ClientId = "app-1" });

        var set = await helpers.RefreshAsync("r1");

        Assert.Equal("a1", set.AccessToken);
        Assert.Equal("Bearer", set.TokenType);
        Assert.Empty(set.Scopes);
        Assert.Equal("r1", set.RefreshToken);
        Assert.True(set.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(59) && set.ExpiresAt < DateTimeOffset.UtcNow.AddMinutes(61));

        stub.Reply = "{\"access_token\":\"a1\",\"expires_in\":1800.5,\"scope\":[\"read:account\"]}";

        var floating = await helpers.RefreshAsync("r1");

        Assert.True(floating.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(29) && floating.ExpiresAt < DateTimeOffset.UtcNow.AddMinutes(31));
    }

    [Fact]
    public async Task AHostileLifetimeIsClampedOrMeansNoExpiryAndNeverThrows()
    {
        var cases = new (string Value, bool Expires)[]
        {
            ("1e30", true),
            ("9223372036854775807", true),
            ("\"1e30\"", true),
            ("\"Infinity\"", true),
            ("\"NaN\"", false),
            ("-5", true),
            ("0", true),
            ("\"-1\"", true),
            ("-1e30", true),
            ("null", false),
            ("\"abc\"", false),
        };

        foreach (var item in cases)
        {
            using var helpers = Helpers(new Stub(200, "{\"access_token\":\"a\",\"expires_in\":" + item.Value + "}"), new OAuthOptions { ClientId = "app-1" });

            var set = await helpers.RefreshAsync("r1");

            Assert.True(item.Expires == set.ExpiresAt.HasValue, item.Value);

            if (item.Expires && (item.Value == "0" || item.Value.Contains('-')))
            {
                Assert.True(set.Expired(TimeSpan.Zero), item.Value);
            }
            else if (item.Expires)
            {
                Assert.True(set.ExpiresAt <= DateTimeOffset.UtcNow.AddSeconds(315360000 + 5) && set.ExpiresAt > DateTimeOffset.UtcNow.AddSeconds(315360000 - 5), item.Value);
            }
        }
    }

    [Fact]
    public async Task ARetryAfterIsReadAsSecondsOrAnHttpDateAndAHostileOneIsClamped()
    {
        var future = DateTimeOffset.UtcNow.AddSeconds(90).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        var cases = new (string Header, double? Min, double? Max)[]
        {
            ("7", 7, 7),
            ("2.5", 2.5, 2.5),
            (future, 80, 91),
            ("Mon, 01 Jan 1990 00:00:00 GMT", 0, 0),
            ("1e30", 315360000, 315360000),
            ("9223372036854775807", 315360000, 315360000),
            ("Infinity", 315360000, 315360000),
            ("NaN", null, null),
            ("-5", null, null),
            ("soon", null, null),
        };

        foreach (var item in cases)
        {
            var stub = new Stub(429, "{\"error\":\"temporarily_unavailable\"}");
            stub.Headers["Retry-After"] = item.Header;
            using var helpers = Helpers(stub, new OAuthOptions { ClientId = "app-1" });

            var refusal = await Assert.ThrowsAsync<OAuthException>(() => helpers.RefreshAsync("r1"));

            Assert.True(item.Min.HasValue == refusal.RetryAfter.HasValue, item.Header);

            if (item.Min.HasValue)
            {
                Assert.True(refusal.RetryAfter!.Value.TotalSeconds >= item.Min && refusal.RetryAfter.Value.TotalSeconds <= item.Max, item.Header);
            }

            Assert.True(refusal.Retryable);
        }
    }

    [Fact]
    public async Task OnlyA429IsRetryable()
    {
        foreach (var status in new[] { 400, 401, 500, 502, 503 })
        {
            using var helpers = Helpers(new Stub(status, "{\"error\":\"server_error\"}"), new OAuthOptions { ClientId = "app-1" });

            Assert.False((await Assert.ThrowsAsync<OAuthException>(() => helpers.RefreshAsync("r1"))).Retryable, status.ToString());
        }

        using var limited = Helpers(new Stub(429, "{\"error\":\"temporarily_unavailable\"}"), new OAuthOptions { ClientId = "app-1" });

        Assert.True((await Assert.ThrowsAsync<OAuthException>(() => limited.RefreshAsync("r1"))).Retryable);
        Assert.False(new OAuthException(OAuthException.StateMismatch).Retryable);
    }

    [Fact]
    public async Task DiscoveryRefusesAnIssuerThatIsNotTheAddressItWasReadFrom()
    {
        foreach (var issuer in new[] { "\"issuer\":\"https://evil.example\"", "\"issuer\":\"\"", "\"issuer\":null", "\"x\":1" })
        {
            using var helpers = Helpers(new Stub(200, "{" + issuer + ",\"token_endpoint\":\"https://api.example/oauth/token\"}"));

            Assert.Equal(OAuthException.BadResponse, (await Assert.ThrowsAsync<OAuthException>(() => helpers.DiscoverAsync())).Code);
        }

        // The issuer is compared exactly: a trailing slash is a difference. The base URL is used without its own trailing slash.
        using var slash = Helpers(new Stub(200, "{\"issuer\":\"https://api.example/\"}"));

        var refusal = await Assert.ThrowsAsync<OAuthException>(() => slash.DiscoverAsync());

        Assert.Equal(OAuthException.BadResponse, refusal.Code);
        Assert.Contains("without a trailing slash", refusal.Description);

        using var base_ = Helpers(new Stub(200, "{\"issuer\":\"https://api.example\"}"), new OAuthOptions { BaseUrl = "https://api.example/" });

        Assert.Equal("https://api.example", (await base_.DiscoverAsync()).Issuer);
    }

    [Fact]
    public void EveryAddressIsHttpsExceptOnTheMachineYouAreOn()
    {
        foreach (var loopback in new[] { "http://localhost:8089", "http://127.0.0.1:8089", "http://[::1]:8089", "https://api.example" })
        {
            using var helpers = new OAuthClient(new OAuthOptions { ClientId = "a", BaseUrl = loopback, AuthorizationEndpoint = loopback + "/a", TokenEndpoint = loopback + "/t", RegistrationEndpoint = loopback + "/r" });
        }

        foreach (var bad in new[] { "http://api.example", "http://localhostile.example", "http://127.0.0.2", "http://app.localhost", "ftp://api.example", "api.example", "https://", "https://user:pw@api.example", "https://user@api.example", "https://api.example\\@evil.example", "https://api.example/a b", "https://api.example/\u0001", "https://api.example/\u007f", "https://api.example/a\\b" })
        {
            Assert.Throws<TradersPostConfigurationException>(() => new OAuthClient(new OAuthOptions { ClientId = "a", BaseUrl = bad }));
            Assert.Throws<TradersPostConfigurationException>(() => new OAuthClient(new OAuthOptions { ClientId = "a", AuthorizationEndpoint = bad }));
            Assert.Throws<TradersPostConfigurationException>(() => new OAuthClient(new OAuthOptions { ClientId = "a", TokenEndpoint = bad }));
            Assert.Throws<TradersPostConfigurationException>(() => new OAuthClient(new OAuthOptions { ClientId = "a", RegistrationEndpoint = bad }));
        }
    }

    [Fact]
    public void TheMetadataGivenToWithMetadataIsHttpsToo()
    {
        var options = new OAuthOptions { ClientId = "a" };

        Assert.Equal("https://api.example/t", options.WithMetadata(new OAuthMetadata { Issuer = "https://api.example", TokenEndpoint = "https://api.example/t" }).TokenEndpoint);
        Assert.Equal("http://127.0.0.1:1/t", options.WithMetadata(new OAuthMetadata { TokenEndpoint = "http://127.0.0.1:1/t" }).TokenEndpoint);

        foreach (var bad in new[]
        {
            new OAuthMetadata { Issuer = "http://api.example" },
            new OAuthMetadata { AuthorizationEndpoint = "http://api.example/a" },
            new OAuthMetadata { TokenEndpoint = "http://api.example/t" },
            new OAuthMetadata { RegistrationEndpoint = "http://api.example/r" },
        })
        {
            Assert.Throws<TradersPostConfigurationException>(() => options.WithMetadata(bad));
        }
    }

    [Fact]
    public async Task AProtectedResourceIsNotReadFromAnAddressThatIsNotHttps()
    {
        var stub = new Stub(200, "{}");
        using var helpers = Helpers(stub);

        await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => helpers.ProtectedResourceAtAsync("http://evil.example/meta"));
        Assert.Null(stub.Last);
    }

    [Fact]
    public async Task NoRedirectIsFollowedByTheHandlerTheHelpersMake()
    {
        var port = FreePort();
        var target = new Stub(200, GoodToken);
        var seenTarget = 0;

        using var listener = new HttpListener();
        listener.Prefixes.Add("http://127.0.0.1:" + port + "/");
        listener.Start();

        var serving = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            context.Response.StatusCode = 307;
            context.Response.Headers["Location"] = "http://127.0.0.1:" + port + "/elsewhere";
            context.Response.Close();

            try
            {
                var second = await listener.GetContextAsync().WaitAsync(TimeSpan.FromMilliseconds(500));
                seenTarget++;
                second.Response.Close();
            }
            catch (TimeoutException)
            {
            }
        });

        using var helpers = new OAuthClient(new OAuthOptions { ClientId = "app-1", ClientSecret = "s3", BaseUrl = "http://127.0.0.1:" + port });

        var refusal = await Assert.ThrowsAsync<OAuthException>(() => helpers.RefreshAsync("r1"));
        await serving;

        Assert.Equal(OAuthException.BadResponse, refusal.Code);
        Assert.Equal(307, refusal.Status);
        Assert.Equal(0, seenTarget);
        Assert.Null(target.Last);
    }

    [Fact]
    public async Task AConnectionFailureIsTheClientsExceptionNotAnOAuthException()
    {
        using var helpers = new OAuthClient(new OAuthOptions { ClientId = "app-1", BaseUrl = "http://127.0.0.1:" + FreePort() });

        var exception = await Record.ExceptionAsync(() => helpers.DiscoverAsync());

        Assert.IsType<TradersPostConnectionException>(exception);
        Assert.IsNotType<OAuthException>(exception);
    }

    [Fact]
    public async Task ATimeoutIsATimeoutException()
    {
        var stub = new Stub(200, GoodToken) { Delay = TimeSpan.FromSeconds(10) };
        using var helpers = Helpers(stub, new OAuthOptions { ClientId = "app-1", Timeout = TimeSpan.FromMilliseconds(100) });

        await Assert.ThrowsAsync<TradersPostTimeoutException>(() => helpers.DiscoverAsync());
    }

    [Fact]
    public async Task TheArgumentsOfAnExchangeAndARefreshAreCheckedBeforeAnythingIsSent()
    {
        var stub = new Stub(200, GoodToken);
        using var helpers = Helpers(stub, new OAuthOptions { ClientId = "app-1" });

        await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => helpers.ExchangeAsync(string.Empty, "https://a/cb", Verifier()));
        await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => helpers.ExchangeAsync("c", "https://a/cb", "short"));
        await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => helpers.ExchangeAsync("c", "https://a/cb", Verifier() + "\n"));
        await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => helpers.RefreshAsync(string.Empty));
        Assert.Null(stub.Last);
    }

    [Fact]
    public void TheConfigurationIsCheckedWhenTheHelpersAreMade()
    {
        Assert.Throws<TradersPostConfigurationException>(() => new OAuthClient(new OAuthOptions { BaseUrl = "api.example" }));
        Assert.Throws<TradersPostConfigurationException>(() => new OAuthClient(new OAuthOptions { ClientId = "a", ClientAuth = ClientAuthMethod.ClientSecretBasic }));
        Assert.Throws<TradersPostConfigurationException>(() => new OAuthClient(new OAuthOptions { ClientId = "a", ClientAuth = ClientAuthMethod.ClientSecretPost }));
        Assert.Throws<TradersPostConfigurationException>(() => new OAuthClient(new OAuthOptions { ClientId = "a", Timeout = TimeSpan.Zero }));
        Assert.Throws<TradersPostConfigurationException>(() => new OAuthClient(new OAuthOptions { ClientId = "a", Timeout = TimeSpan.FromSeconds(-1) }));
        Assert.Throws<TradersPostConfigurationException>(() => new OAuthClient(new OAuthOptions { ClientId = "a", Timeout = Timeout.InfiniteTimeSpan }));

        // A huge timeout is lowered to an hour, not refused and not overflowed.
        using var capped = new OAuthClient(new OAuthOptions { ClientId = "a", Timeout = TimeSpan.MaxValue });
    }

    [Fact]
    public void ARepeatedStateIssuerOrCodeIsRefusedAndTheRepeatedErrorIsNot()
    {
        const string Iss = "&iss=https%3A%2F%2Fapi.example";

        Assert.Equal(OAuthException.StateMismatch, Assert.Throws<OAuthException>(() => OAuthClient.ParseCallback("https://a.example/cb?code=c&state=s&state=s" + Iss, "s", "https://api.example")).Code);
        Assert.Equal(OAuthException.IssuerMismatch, Assert.Throws<OAuthException>(() => OAuthClient.ParseCallback("https://a.example/cb?code=c&state=s" + Iss + Iss, "s", "https://api.example")).Code);
        Assert.Equal(OAuthException.MissingCode, Assert.Throws<OAuthException>(() => OAuthClient.ParseCallback("https://a.example/cb?code=c&code=c&state=s" + Iss, "s", "https://api.example")).Code);
        Assert.Equal("access_denied", Assert.Throws<OAuthException>(() => OAuthClient.ParseCallback("https://a.example/cb?error=access_denied&error=other&state=s" + Iss, "s", "https://api.example")).Code);
    }

    [Fact]
    public void ExpiredNeverThrowsForAHugeMargin()
    {
        var soon = new TokenSet("a", "Bearer", "r", new Scope[0], DateTimeOffset.UtcNow.AddHours(1));

        Assert.True(soon.Expired(TimeSpan.MaxValue));
        Assert.False(soon.Expired(TimeSpan.MinValue));
        Assert.False(new TokenSet("a", "Bearer", "r", new Scope[0], null).Expired(TimeSpan.MaxValue));
        Assert.True(new TokenSet("a", "Bearer", "r", new Scope[0], DateTimeOffset.MinValue).Expired(TimeSpan.Zero));
        Assert.False(new TokenSet("a", "Bearer", "r", new Scope[0], DateTimeOffset.MaxValue).Expired(TimeSpan.FromDays(1)));
    }

    [Fact]
    public async Task NoErrorTextPrintsTheUserInformationOfAnAddress()
    {
        var options = new OAuthOptions { ClientId = "a", BaseUrl = "https://user:hunter2@api.example" };

        Assert.DoesNotContain("hunter2", options.ToString());

        var failure = Assert.Throws<TradersPostConfigurationException>(() => new OAuthClient(options));

        Assert.DoesNotContain("hunter2", failure.ToString());

        using var helpers = Helpers(new Stub(200, "{}"));
        var argument = await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => helpers.ProtectedResourceAtAsync("https://user:hunter2@api.example/meta"));

        Assert.DoesNotContain("hunter2", argument.ToString());

        using var wrong = Helpers(new Stub(200, "{\"issuer\":\"https://other.example\"}"));
        var refusal = await Assert.ThrowsAsync<OAuthException>(() => wrong.DiscoverAsync());

        Assert.Contains("api.example", refusal.Description);
    }

    [Fact]
    public void ABlankFieldOfTheMetadataKeepsTheEndpointSetByHand()
    {
        var options = new OAuthOptions { ClientId = "a", AuthorizationEndpoint = "https://api.example/a", TokenEndpoint = "https://api.example/t", RegistrationEndpoint = "https://api.example/r" };

        var merged = options.WithMetadata(new OAuthMetadata { TokenEndpoint = "https://other.example/token" });

        Assert.Equal("https://api.example/a", merged.AuthorizationEndpoint);
        Assert.Equal("https://other.example/token", merged.TokenEndpoint);
        Assert.Equal("https://api.example/r", merged.RegistrationEndpoint);
    }

    [Fact]
    public async Task ARegistrationWithAFloatTimestampStillKeepsTheSecret()
    {
        using var helpers = Helpers(new Stub(200, "{\"client_id\":\"new-1\",\"client_secret\":\"s3\",\"client_id_issued_at\":1.7e9,\"client_secret_expires_at\":\"never\",\"redirect_uris\":7}"));

        var registered = await helpers.RegisterAsync("x", new[] { "https://a/cb" }, ClientAuthMethod.ClientSecretPost);

        Assert.Equal("new-1", registered.ClientId);
        Assert.Equal("s3", registered.ClientSecret);
        Assert.Equal(0, registered.ClientIdIssuedAt);
    }

    [Fact]
    public async Task ATokenSetStoredAsItsFourFieldsAndRebuiltCanRefresh()
    {
        var stub = new Stub(200, GoodToken);
        using var helpers = Helpers(stub, new OAuthOptions { ClientId = "app-1" });
        var first = await helpers.RefreshAsync("r1");

        var stored = new { first.AccessToken, first.RefreshToken, first.ExpiresAt, Scopes = first.Scopes.Select(scope => scope.Value).ToArray() };
        var rebuilt = new TokenSet(stored.AccessToken, "Bearer", stored.RefreshToken, stored.Scopes.Select(value => new Scope(value)).ToList(), stored.ExpiresAt);
        var renewed = await helpers.RefreshAsync(rebuilt.RefreshToken);

        Assert.Equal(first.AccessToken, rebuilt.AccessToken);
        Assert.Equal(first.Scopes, rebuilt.Scopes);
        Assert.Equal("r2", stub.Form["refresh_token"]);
        Assert.Equal("a1", renewed.AccessToken);
    }

    [Fact]
    public async Task ASecretMeansClientSecretPost()
    {
        var stub = new Stub(200, GoodToken);
        using var helpers = Helpers(stub, new OAuthOptions { ClientId = "a", ClientSecret = "s" });

        await helpers.RefreshAsync("r");

        Assert.Equal("s", stub.Form["client_secret"]);
        Assert.Equal("a", stub.Form["client_id"]);
        Assert.Null(stub.Last!.Headers.Authorization);
    }

    [Fact]
    public async Task DiscoveryAndRegistrationReadAndSendWhatTheStandardsSay()
    {
        var stub = new Stub(200, "{\"issuer\":\"https://api.example\",\"authorization_endpoint\":\"https://app.example/oauth/authorize\",\"token_endpoint\":\"https://api.example/oauth/token\",\"registration_endpoint\":\"https://api.example/oauth/register\",\"scopes_supported\":[\"read:account\"],\"authorization_response_iss_parameter_supported\":true,\"client_id_metadata_document_supported\":true}");
        using var helpers = Helpers(stub);

        var meta = await helpers.DiscoverAsync();

        Assert.Equal("/.well-known/oauth-authorization-server", stub.Last!.RequestUri!.AbsolutePath);
        Assert.Equal("https://api.example", meta.Issuer);
        Assert.True(meta.AuthorizationResponseIssParameterSupported);
        Assert.True(meta.ClientIdMetadataDocumentSupported);
        Assert.Single(meta.ScopesSupported);
        Assert.Null(stub.Last.Headers.Authorization);

        stub.Status = 201;
        stub.Reply = "{\"client_id\":\"new-1\",\"client_secret\":\"s3\",\"client_secret_expires_at\":0,\"redirect_uris\":[\"https://app.example/cb\"],\"token_endpoint_auth_method\":\"client_secret_post\"}";

        var registered = await helpers.RegisterAsync("My app", new[] { "https://app.example/cb" }, ClientAuthMethod.ClientSecretPost);

        Assert.Equal("new-1", registered.ClientId);
        Assert.Equal("s3", registered.ClientSecret);
        Assert.DoesNotContain("s3", registered.ToString());
        Assert.Equal(HttpMethod.Post, stub.Last.Method);
        Assert.Equal("/oauth/register", stub.Last.RequestUri!.AbsolutePath);
        Assert.Equal("application/json", stub.ContentType);

        var sent = JsonDocument.Parse(stub.Body).RootElement;

        Assert.Equal("client_secret_post", sent.GetProperty("token_endpoint_auth_method").GetString());
        Assert.Equal("My app", sent.GetProperty("client_name").GetString());
        Assert.Equal("https://app.example/cb", sent.GetProperty("redirect_uris")[0].GetString());
        Assert.Equal(3, sent.EnumerateObject().Count());

        await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => helpers.RegisterAsync(null, new string[0]));
        var before = stub.Body;

        await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => helpers.RegisterAsync(null, new[] { "https://a/cb" }, ClientAuthMethod.ClientSecretBasic));
        Assert.Equal(before, stub.Body);
    }

    [Fact]
    public async Task TheProtectedResourceIsReadFromTheDefaultAddressOrTheOneAChallengeNames()
    {
        var stub = new Stub(200, "{\"resource\":\"https://api.example/\",\"authorization_servers\":[\"https://api.example\"],\"bearer_methods_supported\":[\"header\"]}");
        using var helpers = Helpers(stub);

        var meta = await helpers.ProtectedResourceAsync();

        Assert.Equal("https://api.example", meta.AuthorizationServers[0]);
        Assert.Equal("/.well-known/oauth-protected-resource", stub.Last!.RequestUri!.AbsolutePath);

        var named = OAuthClient.ResourceMetadataUrl("Bearer realm=\"api\", error=\"invalid_token\", resource_metadata=\"https://api.example/custom\"");

        Assert.Equal("https://api.example/custom", named);

        await helpers.ProtectedResourceAtAsync(named!);

        Assert.Equal("/custom", stub.Last.RequestUri!.AbsolutePath);
        Assert.Null(OAuthClient.ResourceMetadataUrl("Bearer realm=\"api\""));
        Assert.Null(OAuthClient.ResourceMetadataUrl(null));
    }

    [Fact]
    public void AClientMetadataDocumentIsValidatedAndWrittenAsAPublicApp()
    {
        var document = new ClientMetadataDocument { ClientId = "https://app.example/oauth/client.json", ClientName = "My app", RedirectUris = new[] { "https://app.example/cb" } };

        var decoded = JsonDocument.Parse(document.ToJson()).RootElement;

        Assert.Equal(document.ClientId, decoded.GetProperty("client_id").GetString());
        Assert.Equal("none", decoded.GetProperty("token_endpoint_auth_method").GetString());
        Assert.Equal("My app", decoded.GetProperty("client_name").GetString());
        Assert.Equal(new[] { "authorization_code", "refresh_token" }, decoded.GetProperty("grant_types").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(new[] { "code" }, decoded.GetProperty("response_types").EnumerateArray().Select(item => item.GetString()));

        var bad = new[]
        {
            new ClientMetadataDocument { ClientId = "http://app.example/c.json", ClientName = "x", RedirectUris = new[] { "https://a/cb" } },
            new ClientMetadataDocument { ClientId = "https://app.example", ClientName = "x", RedirectUris = new[] { "https://a/cb" } },
            new ClientMetadataDocument { ClientId = "https://app.example/c.json#frag", ClientName = "x", RedirectUris = new[] { "https://a/cb" } },
            new ClientMetadataDocument { ClientId = "https://app.example/c.json#", ClientName = "x", RedirectUris = new[] { "https://a/cb" } },
            new ClientMetadataDocument { ClientId = "https://app.example/c.json", RedirectUris = new[] { "https://a/cb" } },
            new ClientMetadataDocument { ClientId = "https://app.example/c.json", ClientName = "x" },
            new ClientMetadataDocument { ClientId = "https://app.example/c.json", ClientName = "x", RedirectUris = new string[21] },
            new ClientMetadataDocument { ClientId = "https://app.example/c.json?x=1", ClientName = "x", RedirectUris = new[] { "https://a/cb" } },
            new ClientMetadataDocument { ClientId = "https://user:pw@app.example/c.json", ClientName = "x", RedirectUris = new[] { "https://a/cb" } },
            new ClientMetadataDocument { ClientId = "https://user@app.example/c.json", ClientName = "x", RedirectUris = new[] { "https://a/cb" } },
            new ClientMetadataDocument { ClientId = "https://app.example/a/./c.json", ClientName = "x", RedirectUris = new[] { "https://a/cb" } },
            new ClientMetadataDocument { ClientId = "https://app.example/a/../c.json", ClientName = "x", RedirectUris = new[] { "https://a/cb" } },
            new ClientMetadataDocument { ClientId = "https://app.example/a/%2e%2e/c.json", ClientName = "x", RedirectUris = new[] { "https://a/cb" } },
            new ClientMetadataDocument { ClientId = "https://app.example/" + new string('a', 90), ClientName = "x", RedirectUris = new[] { "https://a/cb" } },
            new ClientMetadataDocument { ClientId = "https://app.example/c.json", ClientName = new string('n', 101), RedirectUris = new[] { "https://a/cb" } },
            new ClientMetadataDocument { ClientId = "https://app.example/c.json", ClientName = "x", RedirectUris = new[] { "http://a.example/cb" } },
            new ClientMetadataDocument { ClientId = "https://app.example/c.json", ClientName = "x", RedirectUris = new[] { "javascript:alert(1)" } },
            new ClientMetadataDocument { ClientId = "https://app.example/c.json", ClientName = "x", RedirectUris = new[] { "https://a/cb#frag" } },
            new ClientMetadataDocument { ClientId = "https://app.example/c.json", ClientName = "x", RedirectUris = new[] { "https://user@a/cb" } },
            new ClientMetadataDocument { ClientId = "https://app.example/c.json", ClientName = "x", RedirectUris = new[] { "myapp:/cb" } },
            new ClientMetadataDocument { ClientId = "https://app.example/c.json", ClientName = "x", RedirectUris = new[] { "ftp.example.app://host/cb", "file:///x" } },
            new ClientMetadataDocument { ClientId = "https://app.example/c.json", ClientName = "x", RedirectUris = new[] { string.Empty } },
        };

        foreach (var invalid in bad)
        {
            Assert.Throws<TradersPostInvalidArgumentException>(() => invalid.ToJson());
        }
    }

    [Fact]
    public void AClientMetadataDocumentAcceptsAPathOfJustASlashAsTheServerDoes()
    {
        var document = new ClientMetadataDocument { ClientId = "https://app.example/", ClientName = "x", RedirectUris = new[] { "https://a/cb" } };

        Assert.Contains("\"client_id\":\"https://app.example/\"", document.ToJson());
        Assert.Throws<TradersPostInvalidArgumentException>(() => new ClientMetadataDocument { ClientId = "https://app.example", ClientName = "x", RedirectUris = new[] { "https://a/cb" } }.ToJson());
    }

    [Fact]
    public void AClientMetadataDocumentAcceptsTheRedirectsTheServerAccepts()
    {
        var document = new ClientMetadataDocument
        {
            ClientId = "https://app.example/" + new string('a', 79),
            ClientName = new string('n', 100),
            RedirectUris = new[] { "https://a.example/cb", "http://localhost:8080/cb", "http://127.0.0.1/cb", "http://[::1]:9/cb", "com.example.app:/oauth2redirect", "com.example.app:oauth2" },
        };

        Assert.Equal(6, JsonDocument.Parse(document.ToJson()).RootElement.GetProperty("redirect_uris").GetArrayLength());
    }

    [Fact]
    public void AClientMetadataDocumentLeavesOutTheOptionalTextWhenItIsEmpty()
    {
        var empty = new ClientMetadataDocument { ClientId = "https://app.example/c.json", ClientName = "x", RedirectUris = new[] { "https://a/cb" }, ClientUri = string.Empty, LogoUri = string.Empty };
        var decoded = JsonDocument.Parse(empty.ToJson()).RootElement;

        Assert.False(decoded.TryGetProperty("client_uri", out _));
        Assert.False(decoded.TryGetProperty("logo_uri", out _));

        empty.ClientUri = "https://app.example";
        decoded = JsonDocument.Parse(empty.ToJson()).RootElement;

        Assert.Equal("https://app.example", decoded.GetProperty("client_uri").GetString());
    }

    [Fact]
    public async Task NoSecretIsInTheTextOfAnyTypeThatCouldCarryOne()
    {
        var options = new OAuthOptions { ClientId = "app-1", ClientSecret = "secret-value", BaseUrl = "https://api.example", AuthorizationEndpoint = "https://api.example/oauth/authorize" };
        var stub = new Stub(200, "{\"client_id\":\"new-1\",\"client_secret\":\"secret-registered\"}");
        using var helpers = Helpers(stub, options);
        var registered = await helpers.RegisterAsync("x", new[] { "https://a/cb" }, ClientAuthMethod.ClientSecretPost);
        var request = helpers.NewAuthorizationRequest("https://a/cb");
        var set = new TokenSet("secret-access", "Bearer", "secret-refresh", new[] { Scope.ReadAccount }, null);
        var refused = new Stub(400, "{\"error\":\"invalid_grant\"}");
        using var other = Helpers(refused, new OAuthOptions { ClientId = "app-1", ClientSecret = "secret-value" });
        var error = await Assert.ThrowsAsync<OAuthException>(() => other.ExchangeAsync("secret-code", "https://a/cb", Verifier()));

        foreach (var text in new[] { options.ToString(), registered.ToString(), request.ToString(), set.ToString(), error.ToString(), error.Message })
        {
            Assert.DoesNotContain("secret", text);
            Assert.DoesNotContain(request.CodeVerifier, text);
            Assert.DoesNotContain(Verifier(), text);
        }

        // Turned into JSON, by either serializer, a token set and a registration keep their secrets to themselves.
        foreach (var json in new[] { System.Text.Json.JsonSerializer.Serialize(set), Newtonsoft.Json.JsonConvert.SerializeObject(set), System.Text.Json.JsonSerializer.Serialize(registered), Newtonsoft.Json.JsonConvert.SerializeObject(registered) })
        {
            Assert.DoesNotContain("secret", json);
        }

        Assert.Equal("secret-registered", registered.ClientSecret);
        Assert.Contains("app-1", options.ToString());
    }

    [Fact]
    public void ATokenSetRebuiltFromWhatWasStoredAnswersExpiredCorrectly()
    {
        var soon = new TokenSet("a", "Bearer", "r", new[] { Scope.ReadAccount }, DateTimeOffset.UtcNow.AddSeconds(30));

        Assert.False(soon.Expired(TimeSpan.Zero));
        Assert.True(soon.Expired(TimeSpan.FromMinutes(1)));
        Assert.True(new TokenSet("a", "Bearer", "r", new Scope[0], DateTimeOffset.UtcNow.AddSeconds(-1)).Expired(TimeSpan.Zero));
        Assert.False(new TokenSet("a", "Bearer", "r", new Scope[0], null).Expired(TimeSpan.FromDays(1)));
    }

    private static Dictionary<string, string> Query(string url)
    {
        var result = new Dictionary<string, string>();

        foreach (var part in url.Substring(url.IndexOf('?') + 1).Split('&'))
        {
            var pair = part.Split('=', 2);
            result[Uri.UnescapeDataString(pair[0])] = Uri.UnescapeDataString(pair[1]);
        }

        return result;
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        return port;
    }

    private sealed class Stub : HttpMessageHandler
    {
        internal Stub(int status, string reply)
        {
            this.Status = status;
            this.Reply = reply;
        }

        internal int Status { get; set; }

        internal string Reply { get; set; }

        internal Dictionary<string, string> Headers { get; } = new Dictionary<string, string>();

        internal TimeSpan Delay { get; set; }

        internal HttpRequestMessage? Last { get; private set; }

        internal string Body { get; private set; } = string.Empty;

        internal string? ContentType { get; private set; }

        internal Dictionary<string, string> Form { get; private set; } = new Dictionary<string, string>();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.Last = request;
            this.Body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            this.ContentType = request.Content?.Headers.ContentType?.MediaType;
            this.Form = new Dictionary<string, string>();

            if (this.ContentType == "application/x-www-form-urlencoded")
            {
                foreach (var part in this.Body.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var pair = part.Split('=', 2);
                    this.Form[Uri.UnescapeDataString(pair[0].Replace('+', ' '))] = Uri.UnescapeDataString(pair[1].Replace('+', ' '));
                }
            }

            if (this.Delay > TimeSpan.Zero)
            {
                await Task.Delay(this.Delay, cancellationToken);
            }

            var response = new HttpResponseMessage((HttpStatusCode)this.Status) { Content = new StringContent(this.Reply, Encoding.UTF8, "application/json") };

            foreach (var header in this.Headers)
            {
                response.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            return response;
        }
    }

    [Theory]
    [InlineData("https://api.example.test?a=b")]
    [InlineData("https://api.example.test#a")]
    public void ABaseUrlWithAQueryOrAFragmentIsRefused(string baseUrl)
    {
        Assert.Throws<TradersPostConfigurationException>(() => new OAuthClient(new OAuthOptions { BaseUrl = baseUrl }));
    }
}
