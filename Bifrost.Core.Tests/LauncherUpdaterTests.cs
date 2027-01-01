using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Bifrost.Core.SelfUpdate;
using Bifrost.Core.Serialization;
using Xunit;

namespace Bifrost.Core.Tests
{
    public sealed class LauncherUpdaterTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "bifrost-update-" + Guid.NewGuid().ToString("N"));
        private readonly HttpListener _host = new();
        private readonly string _address;
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        private string App => Path.Combine(_root, "app");
        private string Web => Path.Combine(_root, "web");
        private string Exe => Path.Combine(App, "Bifrost.exe");

        public LauncherUpdaterTests()
        {
            using (System.Net.Sockets.TcpListener probe = new(IPAddress.Loopback, 0))
            {
                probe.Start();
                _address = $"http://localhost:{((IPEndPoint)probe.LocalEndpoint).Port}/";
            }

            _host.Prefixes.Add(_address);
            _host.Start();
            _ = Task.Run(() =>
            {
                try
                {
                    while (true)
                    {
                        HttpListenerContext context = _host.GetContext();
                        string path = Path.Combine(Web, Path.GetFileName(context.Request.Url.AbsolutePath));
                        if (File.Exists(path))
                            context.Response.OutputStream.Write(File.ReadAllBytes(path));
                        else
                            context.Response.StatusCode = 404;
                        context.Response.Close();
                    }
                }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
            });

            Directory.CreateDirectory(Web);
            Directory.CreateDirectory(App);
            File.WriteAllText(Exe, "old program");
            File.WriteAllText(Path.Combine(App, "libSkiaSharp.dll"), "old library");
            File.WriteAllText(Path.Combine(App, "Bifrost.LaunchConfig.json"), "my login");
            File.WriteAllText(Path.Combine(App, "Bifrost.Themes.zip"), "my themes");
        }

        public void Dispose()
        {
            _host.Close();
            _key.Dispose();
            Directory.Delete(_root, true);
        }

        private LauncherUpdater Updater() => new(new(_address), Exe, new(0, 5, 0, 0), _key.ExportSubjectPublicKeyInfoPem());

        private void Publish(string version, ECDsa key = null)
        {
            string zipPath = Path.Combine(Web, "new.zip");
            File.Delete(zipPath);
            using (ZipArchive zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                foreach (string name in new[] { "Bifrost.exe", "libSkiaSharp.dll", "added.dll", "Bifrost.LaunchConfig.json", "Bifrost.Themes.zip", "../evil.dll" })
                {
                    using StreamWriter writer = new(zip.CreateEntry(name).Open());
                    writer.Write("new " + name);
                }
            }

            LauncherRelease release = new()
            {
                LauncherReleaseFormat = 1, Version = version, FileName = "new.zip", Size = new FileInfo(zipPath).Length,
                Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(zipPath))).ToLowerInvariant(),
            };
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(release, JsonContext.Default.LauncherRelease);
            File.WriteAllBytes(Path.Combine(Web, LauncherUpdater.ReleaseFileName), data);
            File.WriteAllBytes(Path.Combine(Web, LauncherUpdater.ReleaseFileName + ".sig"), (key ?? _key).SignData(data, HashAlgorithmName.SHA256));
        }

        private void AssertUnchanged()
        {
            Assert.Equal("old program", File.ReadAllText(Exe));
            Assert.Equal("old library", File.ReadAllText(Path.Combine(App, "libSkiaSharp.dll")));
            Assert.Equal(["Bifrost.LaunchConfig.json", "Bifrost.Themes.zip", "Bifrost.exe", "libSkiaSharp.dll"], Directory.GetFiles(App).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        }

        [Fact]
        public void ReplacesTheProgramAndKeepsSettings()
        {
            File.WriteAllText(Path.Combine(App, "libSkiaSharp.dll.old"), "somebody's own copy");
            Publish("0.5.1");
            LauncherRelease release = Updater().FindUpdate();
            Assert.Equal("0.5.1", release.Version);
            Updater().Install(release);

            Assert.Equal("new Bifrost.exe", File.ReadAllText(Exe));
            Assert.Equal("new libSkiaSharp.dll", File.ReadAllText(Path.Combine(App, "libSkiaSharp.dll")));
            Assert.Equal("my login", File.ReadAllText(Path.Combine(App, "Bifrost.LaunchConfig.json")));
            Assert.Equal("my themes", File.ReadAllText(Path.Combine(App, "Bifrost.Themes.zip")));
            Assert.False(File.Exists(Path.Combine(_root, "evil.dll")));

            Updater().DeleteOldFiles();
            Assert.Empty(Directory.GetFiles(App, "*.bifrost-*"));
            Assert.True(File.Exists(Path.Combine(App, "libSkiaSharp.dll.old")));
        }

        [Fact]
        public void ReplacesAProgramThatIsRunning()
        {
            File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), Exe, true);
            using Process running = Process.Start(new ProcessStartInfo(Exe, "-n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false });
            try
            {
                Publish("0.6.0");
                Updater().Install(Updater().FindUpdate());
                Assert.False(running.HasExited);
                Assert.Equal("new Bifrost.exe", File.ReadAllText(Exe));
                Updater().DeleteOldFiles();             // still in use: left for later
                Assert.True(File.Exists(Exe + ".bifrost-old"));
            }
            finally
            {
                running.Kill();
                running.WaitForExit();
            }
        }

        [Theory]
        [InlineData("0.5.0")]
        [InlineData("0.4.9")]
        [InlineData("nonsense")]
        public void IgnoresReleasesThatAreNotNewer(string version)
        {
            Publish(version);
            Assert.Null(Updater().FindUpdate());
        }

        [Fact]
        public void IgnoresReleasesSignedBySomeoneElseAndMissingOnes()
        {
            Assert.Null(Updater().FindUpdate());
            using ECDsa other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            Publish("9.0.0", other);
            Assert.Null(Updater().FindUpdate());
        }

        [Fact]
        public void ChangedDownloadOrLockedFileLeavesTheOldVersion()
        {
            Publish("0.5.1");
            LauncherRelease release = Updater().FindUpdate();
            using (File.Open(Path.Combine(App, "libSkiaSharp.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.ThrowsAny<IOException>(() => Updater().Install(release));
            AssertUnchanged();

            byte[] data = File.ReadAllBytes(Path.Combine(Web, "new.zip"));
            data[40] ^= 1;
            File.WriteAllBytes(Path.Combine(Web, "new.zip"), data);
            Assert.Throws<InvalidDataException>(() => Updater().Install(release));
            AssertUnchanged();
        }

        [Fact]
        public void FailedRestartPutsTheOldVersionBack()
        {
            Publish("0.5.1");
            LauncherUpdater updater = Updater();
            updater.Install(updater.FindUpdate());
            Assert.ThrowsAny<Exception>(updater.Restart);       // the new file is not a real program
            Assert.Equal("old program", File.ReadAllText(Exe));
            Assert.Equal("old library", File.ReadAllText(Path.Combine(App, "libSkiaSharp.dll")));
        }
    }
}
