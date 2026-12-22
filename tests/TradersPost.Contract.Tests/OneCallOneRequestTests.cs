using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TradersPost;
using TradersPost.Model;
using Xunit;

namespace TradersPost.Contract.Tests;

/// <summary>One call is one request, and a token is sent as a header or refused without being shown.</summary>
public class OneCallOneRequestTests
{
    private const string Id = "00000000-0000-4000-8000-000000000001";

    /// <summary>Answers the first request of a connection, then reads the next one and closes without a word; counts every request.</summary>
    private sealed class DropsTheSecondRequest : IDisposable
    {
        private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        private int received;

        public DropsTheSecondRequest()
        {
            this.listener.Start();
            _ = this.AcceptAsync();
        }

        public int Received => Volatile.Read(ref this.received);

        public List<string> Heads { get; } = new List<string>();

        public string Address => "http://127.0.0.1:" + ((IPEndPoint)this.listener.LocalEndpoint).Port;

        public void Dispose() => this.listener.Stop();

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    _ = this.ServeAsync(await this.listener.AcceptTcpClientAsync());
                }
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
            {
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();

                while (await this.ReadRequestAsync(stream))
                {
                    if (Interlocked.Increment(ref this.received) == 2)
                    {
                        return;
                    }

                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 500 Internal Server Error\r\nContent-Type: application/problem+json\r\nContent-Length: 2\r\n\r\n{}"));
                }
            }
        }

        private async Task<bool> ReadRequestAsync(Stream stream)
        {
            var head = new StringBuilder();
            var one = new byte[1];

            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await stream.ReadAsync(one) == 0)
                {
                    return false;
                }

                head.Append((char)one[0]);
            }

            this.Heads.Add(head.ToString());

            foreach (var line in head.ToString().Split("\r\n"))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    var body = new byte[int.Parse(line.Substring(15))];

                    if (body.Length > 0)
                    {
                        await stream.ReadExactlyAsync(body);
                    }
                }
            }

            return true;
        }
    }

    [Theory]
    [InlineData("create")]
    [InlineData("cancel")]
    [InlineData("strategy")]
    public async Task AWriteOnAReusedConnectionThatDiesIsNotSentAgain(string write)
    {
        using var server = new DropsTheSecondRequest();
        using var client = new TradersPostClient("t", server.Address);

        Func<Task> call = write switch
        {
            "create" => () => client.Orders.CreateAsync(Id, new CreateOrderInput(symbol: "AAPL", side: OrderSide.Buy, orderType: OrderType.Market)),
            "cancel" => () => client.Orders.CancelAsync(Id, "order-1"),
            _ => () => client.Strategies.CreateAsync(new CreateStrategyInput(name: "x")),
        };

        await Assert.ThrowsAnyAsync<TradersPostException>(call);
        var dropped = await Assert.ThrowsAnyAsync<TradersPostException>(call);

        Assert.Equal(2, server.Received);
        Assert.True(dropped.OutcomeUnknown);
        Assert.False(dropped.Retryable);
    }

    [Fact]
    public async Task AFixedTokenIsSentWithoutTheLineBreakAroundIt()
    {
        using var server = new DropsTheSecondRequest();
        using var client = new TradersPostClient("secret-token\n", server.Address);

        await Assert.ThrowsAsync<TradersPostServerException>(() => client.Account.GetAsync());

        Assert.Contains("Authorization: Bearer secret-token\r\n", server.Heads[0]);
    }

    [Fact]
    public async Task AFixedTokenThatCannotBeSentInAHeaderIsRefusedWithoutShowingIt()
    {
        using var server = new DropsTheSecondRequest();
        using var client = new TradersPostClient("secret\nvalue", server.Address);

        var error = await Assert.ThrowsAsync<TradersPostConfigurationException>(() => client.Account.GetAsync());

        Assert.DoesNotContain("secret", error.ToString());
        Assert.Equal(0, server.Received);
    }
}
