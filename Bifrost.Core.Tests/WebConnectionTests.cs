using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace Bifrost.Core.Tests
{
    public sealed class WebConnectionTests : IDisposable
    {
        private readonly TcpListener _server = new(IPAddress.Loopback, 0);
        private int Port => ((IPEndPoint)_server.LocalEndpoint).Port;

        public WebConnectionTests() => _server.Start();

        public void Dispose() => _server.Stop();

        [Theory]
        [InlineData("192.0.2.1")]               // never answers
        [InlineData("64:ff9b::a2f9:ae03")]      // what a DNS for NAT64 networks adds to a website's addresses
        public async Task SkipsAnAddressThatDoesNotAnswer(string dead)
        {
            Stopwatch time = Stopwatch.StartNew();
            using CancellationTokenSource limit = new(TimeSpan.FromSeconds(8));
            using Stream stream = await WebConnection.ConnectToAny([IPAddress.Parse(dead), IPAddress.Loopback], Port, limit.Token);
            Assert.True(stream.CanWrite);
            Assert.True(time.Elapsed < TimeSpan.FromSeconds(3), $"took {time.Elapsed}");
        }

        [Fact]
        public async Task UsesTheNextAddressWhenOneRefuses()
        {
            using Stream stream = await WebConnection.ConnectToAny([IPAddress.Parse("127.0.0.2"), IPAddress.Loopback], Port, default);
            Assert.True(stream.CanWrite);
        }

        [Fact]
        public async Task FailsWhenNoAddressWorks()
        {
            int port = Port;
            _server.Stop();
            await Assert.ThrowsAsync<SocketException>(() => WebConnection.ConnectToAny([IPAddress.Loopback, IPAddress.Parse("127.0.0.2")], port, default));
            await Assert.ThrowsAsync<SocketException>(() => WebConnection.ConnectToAny([], port, default));

            using CancellationTokenSource limit = new(TimeSpan.FromSeconds(1));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WebConnection.ConnectToAny([IPAddress.Parse("192.0.2.1")], port, limit.Token));
        }
    }
}
