using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using TradersPost.OAuth;
using Xunit;

namespace TradersPost.Contract.Tests;

// The behaviour tables every SDK drives from oauth-vectors.json: no case is copied here, so the nine SDKs cannot drift.
public partial class OAuthTests
{
    private static readonly JsonElement Root = Vectors();

    private static double Cap => Root.GetProperty("capSeconds").GetDouble();

    private static IEnumerable<JsonElement> Cases(string table) => Root.GetProperty(table).GetProperty("cases").EnumerateArray();

    private static string Name(JsonElement item) => item.GetProperty("name").GetString()!;

    private static Task<TokenSet> Exchange(OAuthClient helpers) => helpers.ExchangeAsync("c", "https://app.example/cb", Verifier());

    private static void AssertRefusedWithoutTheSecret(Exception error, string name, string url)
    {
        Assert.DoesNotContain("pw", error.Message);

        var info = Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed.UserInfo : string.Empty;

        // The password part of the userinfo (the user part of "user:pw" is no secret, and "localhost" is also in the text of the error).
        if (info.Contains(':'))
        {
            Assert.False(error.Message.Contains(info.Substring(info.IndexOf(':') + 1)), name);
        }
    }

    [Fact]
    public void AnAddressIsAcceptedOrRefusedAsTheTableSaysAsABaseUrl()
    {
        var count = 0;

        foreach (var item in Cases("addresses"))
        {
            var url = item.GetProperty("url").GetString()!;

            if (item.GetProperty("ok").GetBoolean())
            {
                new OAuthClient(new OAuthOptions { BaseUrl = url }).Dispose();
            }
            else
            {
                var refusal = Record.Exception(() => new OAuthClient(new OAuthOptions { BaseUrl = url }));

                Assert.True(refusal is TradersPostConfigurationException, Name(item));
                AssertRefusedWithoutTheSecret(refusal!, Name(item), url);
            }

            count++;
        }

        Assert.Equal(Cases("addresses").Count(), count);
    }

    [Fact]
    public void AnAddressIsAcceptedOrRefusedAsTheTableSaysAsAnEndpoint()
    {
        foreach (var item in Cases("addresses"))
        {
            var url = item.GetProperty("url").GetString()!;
            var setters = new (string What, Func<string, OAuthOptions> Make)[]
            {
                ("token endpoint", value => new OAuthOptions { TokenEndpoint = value }),
                ("authorization endpoint", value => new OAuthOptions { AuthorizationEndpoint = value }),
                ("registration endpoint", value => new OAuthOptions { RegistrationEndpoint = value }),
                ("metadata endpoint", value => new OAuthOptions().WithMetadata(new OAuthMetadata { TokenEndpoint = value })),
            };

            foreach (var setter in setters)
            {
                var label = Name(item) + " as " + setter.What;

                if (item.GetProperty("ok").GetBoolean())
                {
                    new OAuthClient(setter.Make(url)).Dispose();
                }
                else if (url.Length == 0 && setter.What == "metadata endpoint")
                {
                    // A blank field of the server's document keeps the configured endpoint (the rule of WithMetadata).
                    new OAuthClient(setter.Make(url)).Dispose();
                }
                else
                {
                    var refusal = Record.Exception(() => new OAuthClient(setter.Make(url)).Dispose());

                    Assert.True(refusal is TradersPostConfigurationException, label);
                    AssertRefusedWithoutTheSecret(refusal!, label, url);
                }
            }
        }
    }

    [Fact]
    public async Task AnAddressIsAcceptedOrRefusedAsTheTableSaysAsTheProtectedResourceMetadata()
    {
        foreach (var item in Cases("addresses"))
        {
            var url = item.GetProperty("url").GetString()!;
            var stub = new Stub(200, "{\"resource\":\"https://api.example/\",\"authorization_servers\":[\"https://api.example\"]}");
            using var helpers = Helpers(stub);

            if (item.GetProperty("ok").GetBoolean())
            {
                await helpers.ProtectedResourceAtAsync(url);
                Assert.NotNull(stub.Last);
            }
            else
            {
                var refusal = await Assert.ThrowsAsync<TradersPostInvalidArgumentException>(() => helpers.ProtectedResourceAtAsync(url));

                AssertRefusedWithoutTheSecret(refusal, Name(item), url);
                Assert.Null(stub.Last);
            }
        }
    }

    [Fact]
    public async Task ALifetimeGivesTheExpiryTheTableSays()
    {
        foreach (var item in Cases("lifetimes"))
        {
            var body = "{\"access_token\":\"at\"" + (item.TryGetProperty("expiresIn", out var lifetime) ? ",\"expires_in\":" + lifetime.GetRawText() : string.Empty) + "}";
            using var helpers = Helpers(new Stub(200, body));
            var before = DateTimeOffset.UtcNow;
            var set = await Exchange(helpers);
            var name = Name(item);
            var expect = item.GetProperty("expect");

            if (expect.ValueKind == JsonValueKind.Number || expect.ValueKind == JsonValueKind.String && expect.GetString() == "capped")
            {
                var seconds = expect.ValueKind == JsonValueKind.Number ? expect.GetDouble() : Cap;

                Assert.True(set.ExpiresAt.HasValue, name);
                Assert.InRange((set.ExpiresAt!.Value - before).TotalSeconds, seconds - 2, seconds + 2);
                Assert.False(set.Expired(TimeSpan.Zero), name);
                Assert.True(set.Expired(TimeSpan.FromSeconds(seconds + 60)), name);
            }
            else if (expect.GetString() == "now")
            {
                Assert.True(set.Expired(TimeSpan.Zero), name);
            }
            else
            {
                Assert.Equal("none", expect.GetString());
                Assert.Null(set.ExpiresAt);
                Assert.False(set.Expired(TimeSpan.FromDays(365 * 1000)), name);
            }
        }
    }

    [Fact]
    public async Task ARetryAfterGivesTheWaitTheTableSaysOnTheOAuthEndpointsAndOnTheMainClient()
    {
        foreach (var item in Cases("retryAfter"))
        {
            var header = item.GetProperty("header").GetString()!;
            var expect = item.GetProperty("expect");
            var name = Name(item);

            var oauthStub = new Stub(429, "{\"error\":\"temporarily_unavailable\"}");
            oauthStub.Headers["Retry-After"] = header;
            using var helpers = Helpers(oauthStub);
            var oauth = await Assert.ThrowsAsync<OAuthException>(() => helpers.RefreshAsync("r1"));

            var apiStub = new Stub(429, "{\"title\":\"Too many requests\",\"status\":429,\"code\":\"rate_limited\"}");
            apiStub.Headers["Retry-After"] = header;
            using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = new HttpClient(apiStub) });
            var api = await Assert.ThrowsAsync<TradersPostRateLimitException>(() => client.Account.GetAsync());

            foreach (var wait in new[] { oauth.RetryAfter, api.RetryAfter })
            {
                if (expect.ValueKind == JsonValueKind.Number)
                {
                    Assert.True(wait.HasValue, name);
                    Assert.Equal(expect.GetDouble(), wait!.Value.TotalSeconds);
                }
                else if (expect.GetString() == "capped")
                {
                    Assert.True(wait.HasValue, name);
                    Assert.Equal(Cap, wait!.Value.TotalSeconds);
                }
                else
                {
                    Assert.Equal("none", expect.GetString());
                    Assert.False(wait.HasValue, name);
                }
            }
        }
    }

    [Fact]
    public async Task ATokenAnswerIsReadAsTheTableSays()
    {
        foreach (var item in Cases("tokens"))
        {
            var name = Name(item);
            using var helpers = Helpers(new Stub(200, item.GetProperty("body").GetRawText()));

            if (item.TryGetProperty("failure", out var failure))
            {
                Assert.Equal("bad_response", failure.GetString());
                var refusal = await Assert.ThrowsAsync<OAuthException>(() => Exchange(helpers));

                Assert.True(OAuthException.BadResponse == refusal.Code, name);

                continue;
            }

            var expect = item.GetProperty("expect");
            var set = await Exchange(helpers);

            Assert.True(expect.GetProperty("accessToken").GetString() == set.AccessToken, name);
            Assert.True(expect.GetProperty("tokenType").GetString() == set.TokenType, name);
            Assert.True((expect.GetProperty("refreshToken").GetString() ?? string.Empty) == set.RefreshToken, name);
            Assert.True(expect.GetProperty("scopes").EnumerateArray().Select(scope => scope.GetString()).SequenceEqual(set.Scopes.Select(scope => scope.Value)), name);
            Assert.True(expect.GetProperty("expires").GetString() == "set" == set.ExpiresAt.HasValue, name);
        }
    }

    [Fact]
    public async Task ARegistrationAnswerIsReadAsTheTableSays()
    {
        foreach (var item in Cases("registrations"))
        {
            var name = Name(item);
            using var helpers = Helpers(new Stub(201, item.GetProperty("body").GetRawText()), new OAuthOptions());

            if (item.TryGetProperty("failure", out var failure))
            {
                Assert.Equal("bad_response", failure.GetString());
                var refusal = await Assert.ThrowsAsync<OAuthException>(() => helpers.RegisterAsync(null, new[] { "https://app.example/cb" }));

                Assert.True(OAuthException.BadResponse == refusal.Code, name);

                continue;
            }

            var expect = item.GetProperty("expect");
            var client = await helpers.RegisterAsync(null, new[] { "https://app.example/cb" });

            Assert.True(expect.GetProperty("clientId").GetString() == client.ClientId, name);
            Assert.True((expect.GetProperty("clientSecret").GetString() ?? string.Empty) == client.ClientSecret, name);
        }
    }

    [Fact]
    public void AClientMetadataDocumentIsWrittenOrRefusedAsTheTableSays()
    {
        foreach (var item in Cases("clientMetadata"))
        {
            var name = Name(item);
            var document = new ClientMetadataDocument
            {
                ClientId = item.GetProperty("clientId").GetString()!,
                ClientName = item.GetProperty("clientName").GetString()!,
                RedirectUris = item.GetProperty("redirectUris").EnumerateArray().Select(uri => uri.GetString()!).ToList(),
            };

            if (item.GetProperty("ok").GetBoolean())
            {
                var error = Record.Exception(() => document.ToJson());

                Assert.True(error == null, name + ": " + error?.Message);
            }
            else
            {
                Assert.True(Record.Exception(() => document.ToJson()) is TradersPostInvalidArgumentException, name);
            }
        }
    }

    // What the manifest names for C#, as a literal map: a manifest edit forces an edit here, and the references below break the build when a name goes.
    private static readonly Dictionary<string, string> Operations = new Dictionary<string, string>
    {
        ["construct"] = "OAuthClient",
        ["withMetadata"] = "WithMetadata",
        ["discover"] = "DiscoverAsync",
        ["protectedResource"] = "ProtectedResourceAsync",
        ["protectedResourceAt"] = "ProtectedResourceAtAsync",
        ["resourceMetadataUrl"] = "ResourceMetadataUrl",
        ["newCodeVerifier"] = "NewCodeVerifier",
        ["codeChallenge"] = "CodeChallenge",
        ["newAuthorizationRequest"] = "NewAuthorizationRequest",
        ["parseCallback"] = "ParseCallback",
        ["exchange"] = "ExchangeAsync",
        ["refresh"] = "RefreshAsync",
        ["register"] = "RegisterAsync",
        ["clientMetadataDocumentJson"] = "ToJson",
        ["defaultScopes"] = "Defaults",
        ["tokenSet.expired"] = "Expired",
    };

    private static readonly Dictionary<string, string?> Types = new Dictionary<string, string?>
    {
        ["oauth"] = "OAuthClient",
        ["asyncOauth"] = null,
        ["config"] = "OAuthOptions",
        ["error"] = "OAuthException",
        ["oauthMetadata"] = "OAuthMetadata",
        ["protectedResourceMetadata"] = "ProtectedResourceMetadata",
        ["registeredClient"] = "RegisteredClient",
        ["clientMetadataDocument"] = "ClientMetadataDocument",
        ["authorizationRequest"] = "AuthorizationRequest",
        ["tokenSet"] = "TokenSet",
        ["scope"] = "Scope",
        ["clientAuthMethod"] = "ClientAuthMethod",
    };

    private static readonly Dictionary<string, string> ErrorCodeNames = new Dictionary<string, string>
    {
        ["state_mismatch"] = "StateMismatch",
        ["issuer_mismatch"] = "IssuerMismatch",
        ["missing_code"] = "MissingCode",
        ["bad_response"] = "BadResponse",
    };

    private static readonly Dictionary<string, string> ErrorFields = new Dictionary<string, string>
    {
        ["code"] = "Code",
        ["description"] = "Description",
        ["status"] = "Status",
        ["retryAfter"] = "RetryAfter",
        ["challenge"] = "Challenge",
    };

    private static readonly Dictionary<string, string> TokenSetFields = new Dictionary<string, string>
    {
        ["accessToken"] = "AccessToken",
        ["tokenType"] = "TokenType",
        ["refreshToken"] = "RefreshToken",
        ["scopes"] = "Scopes",
        ["expiresAt"] = "ExpiresAt",
    };

    private static readonly Dictionary<string, string> AuthorizationRequestFields = new Dictionary<string, string>
    {
        ["url"] = "Url",
        ["state"] = "State",
        ["codeVerifier"] = "CodeVerifier",
    };

    private static readonly Dictionary<string, string> RegisteredClientFields = new Dictionary<string, string>
    {
        ["clientId"] = "ClientId",
        ["clientSecret"] = "ClientSecret",
        ["clientIdIssuedAt"] = "ClientIdIssuedAt",
        ["clientSecretExpiresAt"] = "ClientSecretExpiresAt",
        ["clientName"] = "ClientName",
        ["redirectUris"] = "RedirectUris",
        ["grantTypes"] = "GrantTypes",
        ["responseTypes"] = "ResponseTypes",
        ["tokenEndpointAuthMethod"] = "TokenEndpointAuthMethod",
    };

    private static readonly Dictionary<string, string> Scopes = new Dictionary<string, string>
    {
        ["read:account"] = "ReadAccount",
        ["read:trading"] = "ReadTrading",
        ["write:config"] = "WriteConfig",
        ["write:trading:paper"] = "WriteTradingPaper",
        ["write:trading:live"] = "WriteTradingLive",
        ["stream:market"] = "StreamMarket",
        ["stream:trading"] = "StreamTrading",
        ["defaults"] = "Defaults",
    };

    private static Dictionary<string, string?> Manifest(string key, JsonElement? from = null)
    {
        var node = from ?? Root.GetProperty("api").GetProperty(key);

        return node.EnumerateObject().ToDictionary(entry => entry.Name, entry => entry.Value.ValueKind == JsonValueKind.Object ? entry.Value.GetProperty("csharp").GetString() : entry.Value.GetString());
    }

    private static Dictionary<string, string?> Widen(Dictionary<string, string> map) => map.ToDictionary(entry => entry.Key, entry => (string?)entry.Value);

    [Fact]
    public void TheManifestNamesForCSharpAreTheOnesThisTestMirrors()
    {
        Assert.Equal(Widen(Operations), Manifest("operations"));
        Assert.Equal(Types, Manifest("types"));
        Assert.Equal(Widen(ErrorCodeNames), Manifest("errorCodeNames"));
        Assert.Equal(Widen(ErrorFields), Manifest("errorFields"));
        Assert.Equal(Widen(TokenSetFields), Manifest("tokenSetFields"));
        Assert.Equal(Widen(AuthorizationRequestFields), Manifest("authorizationRequestFields"));
        Assert.Equal(Widen(RegisteredClientFields), Manifest("registeredClientFields"));
        Assert.Equal(Widen(Scopes), Manifest("scopes"));
        Assert.Equal(Root.GetProperty("api").GetProperty("errorCodes").EnumerateArray().Select(code => code.GetString()), ErrorCodeNames.Keys);
    }

    [Fact]
    public void EveryManifestNameForCSharpExistsInThePublicApi()
    {
        var assembly = typeof(OAuthClient).Assembly;
        Type Public(string name) => assembly.GetTypes().Single(type => type.IsPublic && type.Namespace == "TradersPost.OAuth" && type.Name == name);

        foreach (var name in Types.Values.Where(name => name != null))
        {
            Assert.NotNull(Public(name!));
        }

        var client = Public(Types["oauth"]!);
        var all = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;

        foreach (var entry in Operations)
        {
            var owner = entry.Key == "tokenSet.expired" ? Public("TokenSet") : entry.Key == "clientMetadataDocumentJson" ? Public("ClientMetadataDocument") : entry.Key == "defaultScopes" ? Public("Scope") : entry.Key == "withMetadata" ? Public("OAuthOptions") : client;
            var exists = entry.Key == "construct" ? owner.GetConstructors().Length > 0 : owner.GetMember(entry.Value, all).Length > 0;

            Assert.True(exists, entry.Key);
        }

        void Members(string owner, Dictionary<string, string> names)
        {
            foreach (var entry in names)
            {
                Assert.True(Public(owner).GetMember(entry.Value, all).Length > 0, owner + "." + entry.Value);
            }
        }

        Members("OAuthException", ErrorFields);
        Members("TokenSet", TokenSetFields);
        Members("AuthorizationRequest", AuthorizationRequestFields);
        Members("RegisteredClient", RegisteredClientFields);
        Members("Scope", Scopes);
        Members("OAuthException", ErrorCodeNames);

        var codes = new Dictionary<string, string>
        {
            [OAuthException.StateMismatch] = "StateMismatch",
            [OAuthException.IssuerMismatch] = "IssuerMismatch",
            [OAuthException.MissingCode] = "MissingCode",
            [OAuthException.BadResponse] = "BadResponse",
        };

        Assert.Equal(ErrorCodeNames, codes);

        // The values of the scope members, and the defaults, by reference so a rename breaks the build.
        var scopes = new Dictionary<string, Scope>
        {
            ["read:account"] = Scope.ReadAccount,
            ["read:trading"] = Scope.ReadTrading,
            ["write:config"] = Scope.WriteConfig,
            ["write:trading:paper"] = Scope.WriteTradingPaper,
            ["write:trading:live"] = Scope.WriteTradingLive,
            ["stream:market"] = Scope.StreamMarket,
            ["stream:trading"] = Scope.StreamTrading,
        };

        foreach (var entry in scopes)
        {
            Assert.Equal(entry.Key, entry.Value.Value);
            Assert.Equal(entry.Key, ((Scope)Public("Scope").GetField(Scopes[entry.Key], all)!.GetValue(null)!).Value);
        }

        Assert.Equal(Root.GetProperty("defaultScopes").EnumerateArray().Select(scope => scope.GetString()), Scope.Defaults.Select(scope => scope.Value));

        // The members the manifest names, referenced directly.
        var set = new TokenSet("a", "Bearer", "r", Scope.Defaults, null);
        var request = new AuthorizationRequest("u", "s", "v");
        var registered = new RegisteredClient();
        var error = new OAuthException("c", "d", 1, TimeSpan.Zero, "x");

        _ = (set.AccessToken, set.TokenType, set.RefreshToken, set.Scopes, set.ExpiresAt, set.Expired(TimeSpan.Zero));
        _ = (request.Url, request.State, request.CodeVerifier);
        _ = (registered.ClientId, registered.ClientSecret, registered.ClientIdIssuedAt, registered.ClientSecretExpiresAt, registered.ClientName, registered.RedirectUris, registered.GrantTypes, registered.ResponseTypes, registered.TokenEndpointAuthMethod);
        _ = (error.Code, error.Description, error.Status, error.RetryAfter, error.Challenge);
        _ = (OAuthClient.NewCodeVerifier(), OAuthClient.CodeChallenge("v"), OAuthClient.ResourceMetadataUrl(null));
        Assert.Throws<OAuthException>(() => OAuthClient.ParseCallback("https://a.example/cb?code=x&state=s&iss=i", "other", "i"));
        _ = (typeof(OAuthClient).GetMethod(nameof(OAuthClient.DiscoverAsync)), typeof(OAuthClient).GetMethod(nameof(OAuthClient.ProtectedResourceAsync)), typeof(OAuthClient).GetMethod(nameof(OAuthClient.ProtectedResourceAtAsync)), typeof(OAuthClient).GetMethod(nameof(OAuthClient.NewAuthorizationRequest)), typeof(OAuthClient).GetMethod(nameof(OAuthClient.ExchangeAsync)), typeof(OAuthClient).GetMethod(nameof(OAuthClient.RefreshAsync)), typeof(OAuthClient).GetMethod(nameof(OAuthClient.RegisterAsync)), typeof(OAuthOptions).GetMethod(nameof(OAuthOptions.WithMetadata)), typeof(ClientMetadataDocument).GetMethod(nameof(ClientMetadataDocument.ToJson)));
    }
}
