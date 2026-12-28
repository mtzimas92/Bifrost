using System.Security.Cryptography;

namespace Bifrost.Core.ServerFiles
{
    /// <summary>
    /// Downloads over HTTPS. Plain HTTP is only accepted for a server on this computer.
    /// </summary>
    internal static class ServerFilesSource
    {
        private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);
        private static readonly HttpClient Client = new(new SocketsHttpHandler() { ConnectTimeout = TimeSpan.FromSeconds(8) })
        {
            Timeout = TimeSpan.FromSeconds(20)      // until the response starts; the body has its own stall timeout
        };

        public static Uri ParseAddress(string address)
        {
            if (Uri.TryCreate(address, UriKind.Absolute, out Uri uri) == false)
                return null;

            return uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback) ? uri : null;
        }

        public static byte[] Get(Uri uri, int maxBytes)
        {
            using MemoryStream output = new();
            Download(uri, output, maxBytes, null);
            return output.ToArray();
        }

        /// <summary>
        /// Writes the response to the output and returns its SHA-256. Fails if there is more than maxBytes.
        /// </summary>
        public static string Download(Uri uri, Stream output, long maxBytes, Action<long> progress)
        {
            return DownloadAsync(uri, output, maxBytes, progress).GetAwaiter().GetResult();
        }

        private static async Task<string> DownloadAsync(Uri uri, Stream output, long maxBytes, Action<long> progress)
        {
            using HttpRequestMessage request = new(HttpMethod.Get, uri);
            request.Headers.CacheControl = new() { NoCache = true };

            using HttpResponseMessage response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            using CancellationTokenSource stall = new();
            using Stream stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[81920];
            long total = 0;

            while (true)
            {
                stall.CancelAfter(StallTimeout);
                int read = await stream.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                if (read == 0)
                    break;

                total += read;
                if (total > maxBytes)
                    throw new IOException("The download was larger than expected.");

                hash.AppendData(buffer, 0, read);
                output.Write(buffer, 0, read);
                progress?.Invoke(total);
            }

            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
    }
}
