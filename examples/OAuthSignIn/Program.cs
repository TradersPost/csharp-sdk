using System.Net;
using System.Text;
using TradersPost;
using TradersPost.OAuth;

// 1. Make the helpers. They need an app (a client id you registered) and no token; a confidential app adds ClientSecret. The stand-in below answers the token
//    endpoint, so this program sends nothing to a real server: leave HttpClient out in your app.
using var oauth = new OAuthClient(new OAuthOptions { ClientId = "example-app", HttpClient = new HttpClient(new FakeServer()) });
const string redirectUri = "https://app.example/callback";

try
{
    // 2. Build the authorization request: send the person to Url, and keep State and CodeVerifier in their session on your server.
    var request = oauth.NewAuthorizationRequest(redirectUri, Scope.Defaults);

    Console.WriteLine("send the person to " + request.Url);

    // 3. The person approves and the server sends them back to your redirect address. Here is what that address looks like (made up for this example).
    const string issuer = "https://api.traderspost.io";
    var callback = redirectUri + "?code=example-code&state=" + Uri.EscapeDataString(request.State) + "&iss=" + Uri.EscapeDataString(issuer);

    // 4. Read the redirect: the state and the issuer must match, or the code is not used.
    var code = OAuthClient.ParseCallback(callback, request.State, issuer);

    // 5. Trade the code for tokens. The code works once.
    var tokens = await oauth.ExchangeAsync(code, redirectUri, request.CodeVerifier);

    // 6. Use the access token as the token of the client. Keep the tokens like passwords: print the scopes, never a token.
    using var client = new TradersPostClient(tokens.AccessToken);

    Console.WriteLine("signed in for " + string.Join(" ", tokens.Scopes));

    // 7. Renew it when it is, or is nearly, expired. The margin here is two hours so that the fake token of one hour takes the refresh path;
    //    use a minute or so in your app. The refresh token changes at each renewal, so store the new one.
    if (tokens.Expired(TimeSpan.FromHours(2)))
    {
        tokens = await oauth.RefreshAsync(tokens.RefreshToken);

        Console.WriteLine("renewed for " + string.Join(" ", tokens.Scopes));
    }
}
catch (OAuthException exception)
{
    // The server refused a step (invalid_grant, access_denied, state_mismatch...).
    Console.Error.WriteLine(exception.Code + " " + exception.Description);
    Environment.Exit(1);
}
catch (TradersPostConnectionException exception)
{
    // The server could not be reached, or took too long (a TradersPostTimeoutException).
    Console.Error.WriteLine(exception.Message);
    Environment.Exit(1);
}

// A stand-in for the token endpoint.
internal sealed class FakeServer : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"access_token\":\"example-access-token\",\"token_type\":\"Bearer\",\"expires_in\":3600,\"refresh_token\":\"example-refresh-token\",\"scope\":\"read:account read:trading\"}",
                Encoding.UTF8,
                "application/json"),
        });
}
