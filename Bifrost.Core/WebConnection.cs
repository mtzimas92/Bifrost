using System.Net;
using System.Net.Sockets;

namespace Bifrost.Core
{
    /// <summary>
    /// Connects to a web server by the first of its addresses that answers, like browsers do. By default .NET waits for the first address
    /// before it tries the next one, so a website with a working IPv4 address looks offline on a network where IPv6 does not work.
    /// </summary>
    internal static class WebConnection
    {
        private static readonly TimeSpan NextAddressDelay = TimeSpan.FromMilliseconds(300);

        public static HttpClient CreateClient(TimeSpan connectTimeout, TimeSpan timeout)
        {
            return new(new SocketsHttpHandler() { ConnectTimeout = connectTimeout, ConnectCallback = Connect }) { Timeout = timeout };
        }

        private static async ValueTask<Stream> Connect(SocketsHttpConnectionContext context, CancellationToken cancellation)
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellation).ConfigureAwait(false);
            return await ConnectToAny(addresses, context.DnsEndPoint.Port, cancellation).ConfigureAwait(false);
        }

        internal static async Task<Stream> ConnectToAny(IReadOnlyList<IPAddress> addresses, int port, CancellationToken cancellation)
        {
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            List<Task<Socket>> attempts = new();
            Exception error = null;
            int next = 0;

            try
            {
                while (true)
                {
                    if (next < addresses.Count)
                        attempts.Add(ConnectTo(addresses[next++], port, stop.Token));
                    else if (attempts.Count == 0)
                        throw error ?? new SocketException((int)SocketError.HostNotFound);

                    // The next address starts when this one fails or takes too long. The earlier ones keep trying.
                    Task delay = Task.Delay(next < addresses.Count ? NextAddressDelay : Timeout.InfiniteTimeSpan, stop.Token);
                    Task finished = await Task.WhenAny(attempts.Append(delay)).ConfigureAwait(false);
                    cancellation.ThrowIfCancellationRequested();

                    if (finished is not Task<Socket> attempt)
                        continue;

                    attempts.Remove(attempt);
                    if (attempt.IsCompletedSuccessfully)
                        return new NetworkStream(attempt.Result, true);

                    error = attempt.Exception?.InnerException ?? error;
                }
            }
            finally
            {
                stop.Cancel();
                foreach (Task<Socket> attempt in attempts)
                    _ = attempt.ContinueWith(Discard, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        private static async Task<Socket> ConnectTo(IPAddress address, int port, CancellationToken cancellation)
        {
            Socket socket = new(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };

            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), cancellation).ConfigureAwait(false);
                return socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        private static void Discard(Task<Socket> attempt)
        {
            if (attempt.IsCompletedSuccessfully)
                attempt.Result.Dispose();
            else
                _ = attempt.Exception;      // marks it as seen
        }
    }
}
