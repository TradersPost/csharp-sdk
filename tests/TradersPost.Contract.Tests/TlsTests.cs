using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TradersPost.Streaming;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace TradersPost.Contract.Tests;

public class TlsTests
{
    [Fact]
    public void ACertificateAuthorityOfYourOwnIsTrustedForItsChainsButNotForAWrongHostOrAnotherAuthority()
    {
        using var authority = Authority("CN=Dev CA");
        using var other = Authority("CN=Other CA");
        using var leaf = Leaf("CN=stream.dev.example.test", authority);
        using var stranger = Leaf("CN=stream.dev.example.test", other);
        var pem = Path.GetTempFileName();

        try
        {
            File.WriteAllText(pem, authority.ExportCertificatePem());
            var callback = TradersPostTls.TrustCertificateAuthority(pem);
            var chainError = SslPolicyErrors.RemoteCertificateChainErrors;

            Assert.True(callback(this, leaf, null, SslPolicyErrors.None));
            Assert.True(callback(this, leaf, null, chainError));
            Assert.False(callback(this, stranger, null, chainError));
            Assert.False(callback(this, leaf, null, chainError | SslPolicyErrors.RemoteCertificateNameMismatch));
            Assert.False(callback(this, null, null, chainError));
        }
        finally
        {
            File.Delete(pem);
        }
    }

    [Fact]
    public void AFileWithoutACertificateIsRefused()
    {
        var pem = Path.GetTempFileName();

        try
        {
            File.WriteAllText(pem, "not a certificate");

            Assert.Throws<TradersPostConfigurationException>(() => TradersPostTls.TrustCertificateAuthority(pem));
        }
        finally
        {
            File.Delete(pem);
        }
    }

    private const string Hello = """{"type":"hello","ts":"2026-01-02T15:04:06Z","protocol":"traderspost.stream.v1","session_id":"ses_1","expires_at":"2026-01-02T15:19:06Z","heartbeat_interval_ms":25000,"limits":{"max_subscriptions":25,"max_symbols":100,"max_message_bytes":16384},"accounts":[],"sources":[]}""";

    [Fact]
    public async Task TheRestClientAndTheStreamSocketTrustACertificateAuthorityOfYourOwnAndRefuseAnyOther()
    {
        using var authority = Authority("CN=Dev CA");
        using var other = Authority("CN=Other CA");
        var pem = Path.GetTempFileName();
        var otherPem = Path.GetTempFileName();

        try
        {
            File.WriteAllText(pem, authority.ExportCertificatePem());
            File.WriteAllText(otherPem, other.ExportCertificatePem());
            await using var server = new TlsServer(authority);
            var baseUrl = "https://localhost:" + server.Port;

            // REST: the server answers 404, which proves the handshake passed and the HTTP layer answered.
            using (var trusting = new TradersPostClient(new TradersPostClientOptions { Token = "t", BaseUrl = baseUrl, CaCertificateFile = pem }))
            {
                await Assert.ThrowsAsync<TradersPostNotFoundException>(() => trusting.Account.GetAsync());
            }

            using (var plain = new TradersPostClient(new TradersPostClientOptions { Token = "t", BaseUrl = baseUrl }))
            {
                await Assert.ThrowsAsync<TradersPostConnectionException>(() => plain.Account.GetAsync());
            }

            using (var wrong = new TradersPostClient(new TradersPostClientOptions { Token = "t", BaseUrl = baseUrl, CaCertificateFile = otherPem }))
            {
                await Assert.ThrowsAsync<TradersPostConnectionException>(() => wrong.Account.GetAsync());
            }

            // The stream: the session comes over REST and names another host; the gateway of the client moves the socket to the server.
            using var client = new TradersPostClient(new TradersPostClientOptions { Token = "t", BaseUrl = baseUrl, CaCertificateFile = pem, GatewayUrl = "wss://localhost:" + server.Port });
            var options = new StreamOptions();
            options.Subscriptions.Add(StreamSubscription.Quotes(new[] { "AAPL" }));
            await using var stream = client.OpenStream(options);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            StreamMessage? first = null;

            await foreach (var message in stream.ReadAllAsync(timeout.Token))
            {
                first = message;

                break;
            }

            Assert.IsType<HelloMessage>(first);
            Assert.Equal("Bearer market-ticket", server.SocketAuthorization);

            // The same stream against a client that does not trust the authority never connects and ends with an error, not a hello.
            using var untrusting = new TradersPostClient(new TradersPostClientOptions { Token = "t", BaseUrl = baseUrl, CaCertificateFile = pem });
            var refused = new StreamOptions { GatewayUri = new Uri("wss://localhost:" + server.Port), ConfigureWebSocket = socket => socket.RemoteCertificateValidationCallback = TradersPostTls.TrustCertificateAuthority(otherPem) };
            refused.Subscriptions.Add(StreamSubscription.Quotes(new[] { "AAPL" }));
            await using var refusedStream = untrusting.OpenStream(refused);
            // Stopped by the report of the first attempt that failed; the time limit only ends a run where none comes.
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var failed = false;

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await foreach (var message in refusedStream.ReadAllAsync(stop.Token))
                {
                    Assert.IsNotType<HelloMessage>(message);
                    if (message is ClosedMessage)
                    {
                        failed = true;
                        stop.Cancel();
                    }
                }
            });
            Assert.True(failed, "no attempt was reported as failed");
        }
        finally
        {
            File.Delete(pem);
            File.Delete(otherPem);
        }
    }

    [Fact]
    public async Task AServerThatSendsAnIntermediateCertificateIsTrustedByTheRootAlone()
    {
        using var root = Authority("CN=Corporate Root CA");
        using var intermediate = Intermediate("CN=Corporate Issuing CA", root);
        using var other = Authority("CN=Other CA");
        var pem = Path.GetTempFileName();
        var otherPem = Path.GetTempFileName();

        try
        {
            File.WriteAllText(pem, root.ExportCertificatePem());
            File.WriteAllText(otherPem, other.ExportCertificatePem());
            await using var server = new TlsServer(intermediate, sendIssuer: true);
            var baseUrl = "https://localhost:" + server.Port;

            using (var trusting = new TradersPostClient(new TradersPostClientOptions { Token = "t", BaseUrl = baseUrl, CaCertificateFile = pem }))
            {
                await Assert.ThrowsAsync<TradersPostNotFoundException>(() => trusting.Account.GetAsync());
            }

            using (var wrong = new TradersPostClient(new TradersPostClientOptions { Token = "t", BaseUrl = baseUrl, CaCertificateFile = otherPem }))
            {
                await Assert.ThrowsAsync<TradersPostConnectionException>(() => wrong.Account.GetAsync());
            }
        }
        finally
        {
            File.Delete(pem);
            File.Delete(otherPem);
        }
    }

    [Fact]
    public void ACertificateAuthorityFileCannotBeCombinedWithAnHttpClientOfYourOwn()
    {
        using var httpClient = new System.Net.Http.HttpClient();

        Assert.Throws<TradersPostConfigurationException>(() => new TradersPostClient(new TradersPostClientOptions { Token = "t", HttpClient = httpClient, CaCertificateFile = "ca.pem" }));
    }

    private sealed class TlsServer : IAsyncDisposable
    {
        private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        private readonly X509Certificate2 certificate;
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private readonly Task loop;

        private readonly SslStreamCertificateContext context;

        public TlsServer(X509Certificate2 authority, bool sendIssuer = false)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("localhost");
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
            using var signed = request.Create(authority, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10), RandomNumberGenerator.GetBytes(8));
            using var withKey = signed.CopyWithPrivateKey(key);
            this.certificate = new X509Certificate2(withKey.Export(X509ContentType.Pfx));
            var issuers = new X509Certificate2Collection();

            if (sendIssuer)
            {
                issuers.Add(new X509Certificate2(authority.RawData));
            }

            this.context = SslStreamCertificateContext.Create(this.certificate, issuers, offline: true);

            this.listener.Start();
            this.Port = ((IPEndPoint)this.listener.LocalEndpoint).Port;
            this.loop = Task.Run(this.AcceptAsync);
        }

        public int Port { get; }

        public string? SocketAuthorization { get; private set; }

        public async ValueTask DisposeAsync()
        {
            this.stop.Cancel();
            this.listener.Stop();

            try
            {
                await this.loop;
            }
            catch (Exception)
            {
                // the listener was stopped
            }

            this.certificate.Dispose();
        }

        private async Task AcceptAsync()
        {
            while (!this.stop.IsCancellationRequested)
            {
                var client = await this.listener.AcceptTcpClientAsync(this.stop.Token);
                _ = Task.Run(() => this.ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    await using var ssl = new SslStream(client.GetStream());
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificateContext = this.context });
                    var head = await ReadHeadAsync(ssl);
                    var lines = head.Split("\r\n");

                    if (head.Contains("Upgrade: websocket", StringComparison.OrdinalIgnoreCase))
                    {
                        this.SocketAuthorization = lines.First(line => line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)).Substring("Authorization:".Length).Trim();
                        var key = lines.First(line => line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)).Substring("Sec-WebSocket-Key:".Length).Trim();
                        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                        await ssl.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\nSec-WebSocket-Protocol: traderspost.v1\r\n\r\n"));
                        var payload = Encoding.UTF8.GetBytes(Hello);
                        var frame = new byte[] { 0x81, 126, (byte)(payload.Length >> 8), (byte)(payload.Length & 0xff) }.Concat(payload).ToArray();
                        await ssl.WriteAsync(frame);
                        await ssl.FlushAsync();
                        var sink = new byte[1024];

                        while (await ssl.ReadAsync(sink) > 0)
                        {
                        }

                        return;
                    }

                    var body = lines[0].StartsWith("POST /v1/streaming/sessions", StringComparison.Ordinal)
                        ? """{"subprotocol":"traderspost.v1","endpoints":{"market":{"url":"wss://stream.example.test/stream/market","ticket":"market-ticket","expires_at":"2099-01-02T15:05:05Z"}},"accounts":[],"limits":{"max_connections":2,"max_subscriptions":25,"max_symbols":100,"max_message_bytes":16384}}"""
                        : """{"status":404,"title":"Not found","code":"not_found"}""";
                    var status = lines[0].StartsWith("POST /v1/streaming/sessions", StringComparison.Ordinal) ? "200 OK" : "404 Not Found";
                    var bytes = Encoding.UTF8.GetBytes(body);
                    await ssl.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nContent-Type: application/json\r\nContent-Length: " + bytes.Length + "\r\nConnection: close\r\n\r\n"));
                    await ssl.WriteAsync(bytes);
                    await ssl.FlushAsync();
                }
                catch (Exception)
                {
                    // a client that refused the certificate closes the connection mid-handshake
                }
            }
        }

        private static async Task<string> ReadHeadAsync(Stream stream)
        {
            var text = new StringBuilder();
            var one = new byte[1];

            while (!text.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await stream.ReadAsync(one) == 0)
                {
                    break;
                }

                text.Append((char)one[0]);
            }

            return text.ToString();
        }
    }

    private static X509Certificate2 Authority(string name)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));

        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    private static X509Certificate2 Intermediate(string name, X509Certificate2 root)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var signed = request.Create(root, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(20), RandomNumberGenerator.GetBytes(8));
        using var withKey = signed.CopyWithPrivateKey(key);

        return new X509Certificate2(withKey.Export(X509ContentType.Pfx));
    }

    private static X509Certificate2 Leaf(string name, X509Certificate2 authority)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        using var signed = request.Create(authority, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10), RandomNumberGenerator.GetBytes(8));

        return new X509Certificate2(signed.RawData);
    }
}
