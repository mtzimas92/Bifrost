using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bifrost.Core.Helpers;
using Bifrost.Core.Models;
using Bifrost.Core.Serialization;
using Bifrost.Core.ServerFiles;
using Xunit;

namespace Bifrost.Core.Tests
{
    /// <summary>
    /// A made-up game folder, a local web host and a release published with the real tool.
    /// </summary>
    public sealed partial class ServerFilesTests : IDisposable
    {
        private const string Win64 = "UnrealEngine3/Binaries/Win64/";

        private readonly string _root = Path.Combine(Path.GetTempPath(), "bifrost-tests-" + Guid.NewGuid().ToString("N"));
        private readonly HttpListener _host = new();
        private readonly string _address;
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly List<string> _requests = new();
        private long _release = 1;

        private string Game => Path.Combine(_root, "game");
        private string Web => Path.Combine(_root, "web");
        private string ManifestUrl => _address + ServerFilesUpdater.ManifestFileName;

        public ServerFilesTests()
        {
            using (System.Net.Sockets.TcpListener probe = new(IPAddress.Loopback, 0))
            {
                probe.Start();
                _address = $"http://localhost:{((IPEndPoint)probe.LocalEndpoint).Port}/pak/";
            }

            _host.Prefixes.Add(_address);
            _host.Start();
            _ = Task.Run(Serve);

            WriteGame("Data/Game/Calligraphy.sip", "stock calligraphy");
            WriteGame("Data/Game/mu_cdata.sip", "stock cdata");
            WriteGame(Win64 + "MarvelHeroesOmega.exe", "game");
            WriteGame(Win64 + "bink2w64.dll", "bink");
            WriteGame(Win64 + "GazillionWebHelper/libcef.dll", "cef");
            Assert.Equal(0, ServerFilesPublisher.GameList(Game, Path.Combine(_root, "game-files.json")));

            Write("source/patch.sip", "patch one");
            Write("source/dinput8.dll", "jarvis");
            Write("source/TbuePlugin.dll", "plugin");
            File.WriteAllText(Path.Combine(_root, "key.pem"), _key.ExportPkcs8PrivateKeyPem());
            Publish();

            WriteGame(Win64 + "dinput8.dll", "jarvis");
            WriteGame(Win64 + "Plugins/TbuePlugin.dll", "plugin");
        }

        public void Dispose()
        {
            _host.Close();
            _key.Dispose();
            Directory.Delete(_root, true);
        }

        private void Serve()
        {
            try
            {
                while (true)
                {
                    HttpListenerContext context = _host.GetContext();
                    string name = Path.GetFileName(context.Request.Url.AbsolutePath);
                    lock (_requests) _requests.Add(name);
                    string path = Path.Combine(Web, context.Request.Url.AbsolutePath.Contains("/content/") ? "content/" + name : name);
                    if (File.Exists(path))
                        context.Response.OutputStream.Write(File.ReadAllBytes(path));
                    else
                        context.Response.StatusCode = 404;
                    context.Response.Close();
                }
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
        }

        private void Write(string path, string text)
        {
            path = Path.Combine(_root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text);
        }

        private void WriteGame(string path, string text) => Write("game/" + path, text);
        private string ReadPatch() => File.ReadAllText(Path.Combine(Game, "Data/Game/patch.sip"));
        private bool PatchExists() => File.Exists(Path.Combine(Game, "Data/Game/patch.sip"));

        private Action<PublishSettings> _change = _ => { };

        private void Publish(string cdnHost = null)
        {
            PublishSettings settings = new()
            {
                CdnHost = cdnHost ?? _address,
                PrivateKey = "key.pem",
                Output = "web",
                PakFiles = ["source/patch.sip"],
                Jarvis = ["source/dinput8.dll"],
                Plugins = ["source/TbuePlugin.dll"],
            };

            _change(settings);
            string path = Path.Combine(_root, "settings.json");
            File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(settings));
            Assert.Equal(0, ServerFilesPublisher.Publish(path, _release++));
        }

        // Signed with the right key, for lists the publishing tool would refuse to make
        private void PublishByHand(PakManifest manifest)
        {
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonContext.Default.PakManifest);
            string path = Path.Combine(Web, ServerFilesUpdater.ManifestFileName);
            File.WriteAllBytes(path, data);
            File.WriteAllBytes(path + ".sig", _key.SignData(data, HashAlgorithmName.SHA256));
        }

        private ServerFilesUpdater Updater() => new(Game, _key.ExportSubjectPublicKeyInfoPem());
        private ServerFilesResult Prepare() => Updater().Prepare(ManifestUrl);

        [Fact]
        public void DownloadsMissingPakOnceAndThenLeavesItAlone()
        {
            Assert.True(Prepare().Success);
            Assert.Equal("patch one", ReadPatch());
            Assert.True(Prepare().Success);
            Assert.Single(_requests, "patch.sip");
        }

        [Fact]
        public void ReplacesOldOrEditedPak()
        {
            Assert.True(Prepare().Success);
            WriteGame("Data/Game/patch.sip", "patch 0ne");      // same size
            Assert.True(Prepare().Success);
            Assert.Equal("patch one", ReadPatch());

            Write("source/patch.sip", "patch number two");
            Publish();
            Assert.True(Prepare().Success);
            Assert.Equal("patch number two", ReadPatch());
        }

        [Fact]
        public void ManifestHasTheDevelopersFields()
        {
            using JsonDocument json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Web, "pak-manifest.json")));
            JsonElement file = json.RootElement.GetProperty("PakFiles")[0];
            Assert.Equal(1, json.RootElement.GetProperty("ManifestVersion").GetInt32());
            Assert.Equal(_address, json.RootElement.GetProperty("CdnHost").GetString());
            Assert.Equal("patch.sip", file.GetProperty("FileName").GetString());
            Assert.Equal(9, file.GetProperty("Size").GetInt64());
            Assert.Equal(Crc32.HashFile(Path.Combine(_root, "source/patch.sip")), file.GetProperty("Crc32").GetUInt32());
        }

        [Fact]
        public void Crc32MatchesTheStandardValue()
        {
            Write("crc", "123456789");
            Assert.Equal(0xCBF43926u, Crc32.HashFile(Path.Combine(_root, "crc")));
        }

        [Fact]
        public void KeepsCurrentPakWhenDownloadIsWrong()
        {
            Assert.True(Prepare().Success);
            Write("source/patch.sip", "patch two");
            Publish();

            foreach (string bad in new[] { "patch tw0", "short", "far too long to be the file" })
            {
                Write("web/patch.sip", bad);
                Assert.False(Prepare().Success);
                Assert.Equal("patch one", ReadPatch());
            }

            File.Delete(Path.Combine(Web, "patch.sip"));
            Assert.False(Prepare().Success);
            Assert.Equal("patch one", ReadPatch());
            Assert.Empty(Directory.GetFiles(Path.Combine(Game, "Data/Game"), "*.tmp"));
        }

        [Theory]
        [InlineData("pak-manifest.json")]
        [InlineData("approved-files.json")]
        public void RefusesChangedLists(string name)
        {
            string path = Path.Combine(Web, name);
            File.WriteAllText(path, File.ReadAllText(path).Replace("\"Release\": 1", "\"Release\": 9"));
            ServerFilesResult result = Prepare();
            Assert.False(result.Success);
            Assert.Contains("not signed", result.Message);
            Assert.False(PatchExists());
        }

        [Fact]
        public void RefusesOneListInPlaceOfTheOther()
        {
            File.Copy(Path.Combine(Web, "pak-manifest.json"), Path.Combine(Web, "approved-files.json"), true);
            File.Copy(Path.Combine(Web, "pak-manifest.json.sig"), Path.Combine(Web, "approved-files.json.sig"), true);
            Assert.False(Prepare().Success);
        }

        [Fact]
        public void RefusesOlderRelease()
        {
            _release = 10;
            Publish();
            Assert.True(Prepare().Success);
            _release = 5;
            Publish();
            Assert.Contains("older", Prepare().Message);
        }

        [Fact]
        public void WorksWithoutTheWebsiteOnceUpToDate()
        {
            Assert.True(Prepare().Success);
            _host.Stop();
            Assert.True(Prepare().Success);

            WriteGame(Win64 + "Plugins/evil.dll", "evil");
            Assert.False(Prepare().Success);
        }

        [Fact]
        public void RefusesFirstRunWithoutTheWebsite()
        {
            _host.Stop();
            Assert.Contains("Could not reach", Prepare().Message);
        }

        [Fact]
        public void IgnoresEditedSavedList()
        {
            Assert.True(Prepare().Success);
            foreach (string path in Directory.GetFiles(Path.Combine(Game, "Bifrost.ServerFiles"), "*.json"))
                File.AppendAllText(path, " ");
            _host.Stop();
            Assert.False(Prepare().Success);
        }

        [Theory]
        [InlineData("Calligraphy.sip")]
        [InlineData("calligraphy.SIP")]
        [InlineData("../patch.sip")]
        [InlineData("..\\..\\patch.sip")]
        [InlineData("C:\\patch.sip")]
        [InlineData("dinput8.dll")]
        [InlineData("patch.sip.dll")]
        [InlineData("patch.sip\n")]
        [InlineData(null)]
        public void RefusesUnsafeFileNames(string name)
        {
            PublishByHand(new()
            {
                ManifestVersion = 1, Release = 50, CdnHost = _address,
                PakFiles = [new() { FileName = name, Size = 5, Sha256 = new string('0', 64) }],
            });
            Assert.Contains("bad entry", Prepare().Message);
            Assert.Equal("stock calligraphy", File.ReadAllText(Path.Combine(Game, "Data/Game/Calligraphy.sip")));
        }

        [Fact]
        public void RefusesPlainHttp()
        {
            Assert.Contains("https://", Updater().Prepare("http://example.com/pak-manifest.json").Message);
            Publish("http://example.com/");
            Assert.Contains("https://", Prepare().Message);
        }

        [Theory]
        [InlineData("Plugins/other.dll")]
        [InlineData("Plugins/deep/OTHER.DLL")]
        public void RefusesUnknownLibrariesAndSetsThemAside(string name)
        {
            WriteGame(Win64 + name, "evil");
            File.SetAttributes(Path.Combine(Game, Win64 + name), FileAttributes.Hidden);

            ServerFilesResult result = Prepare();
            Assert.False(result.Success);
            Assert.Equal([Win64 + name], result.FilesToSetAside);
            Assert.False(PatchExists());

            string folder = Updater().SetAside(result.FilesToSetAside);
            Assert.Equal("evil", File.ReadAllText(Path.Combine(folder, name)));
            Assert.True(Prepare().Success);
        }

        [Theory]
        [InlineData("version.dll")]
        [InlineData("reshade/d3d9.dll")]
        [InlineData("loader.asi")]
        [InlineData("renodx.addon64")]
        [InlineData("reshade/Toggler.ADDON")]
        public void WarnsAboutModsOnceUntilTheyChange(string name)
        {
            WriteGame(Win64 + name, "mod");
            File.SetAttributes(Path.Combine(Game, Win64 + name), FileAttributes.Hidden);

            ServerFilesResult result = Prepare();
            Assert.True(result.Success);
            Assert.Equal([Win64 + name], result.NewMods);
            Assert.Contains(name, result.Message);
            Assert.True(PatchExists());

            Assert.Single(Prepare().NewMods);       // not confirmed yet
            Updater().ConfirmMods(result.NewMods);
            Assert.Empty(Prepare().NewMods);
            Assert.Empty(Prepare().Message);

            File.SetAttributes(Path.Combine(Game, Win64 + name), FileAttributes.Normal);
            WriteGame(Win64 + name, "changed mod");
            Assert.Single(Prepare().NewMods);
        }

        [Theory]
        [InlineData("d3d9.dll")]
        [InlineData("DXGI.dll")]
        [InlineData("nvngx_dlss.dll")]
        public void DoesNotWarnAboutKnownGraphicsMods(string name)
        {
            WriteGame(Win64 + name, "mod");

            ServerFilesResult result = Prepare();
            Assert.True(result.Success);
            Assert.Empty(result.NewMods);
            Assert.Empty(result.Message);
        }

        [Fact]
        public void RefusesChangedPlugin()
        {
            WriteGame(Win64 + "Plugins/TbuePlugin.dll", "changed");
            Assert.Single(Prepare().FilesToSetAside);
        }

        [Fact]
        public void RefusesChangedAndMissingJarvis()
        {
            WriteGame(Win64 + "dinput8.dll", "other jarvis");
            ServerFilesResult result = Prepare();
            Assert.Single(result.FilesToSetAside);
            Updater().SetAside(result.FilesToSetAside);

            result = Prepare();
            Assert.False(result.Success);
            Assert.Contains("needs Jarvis", result.Message);
            Assert.Equal("https://example.com/jarvis", result.DownloadPage);
        }

        [Theory]
        [InlineData(Win64 + "bink2w64.dll")]
        [InlineData("Data/Game/Calligraphy.sip")]
        public void ReportsChangedGameFilesWithoutMovingThem(string path)
        {
            WriteGame(path, "changed");
            ServerFilesResult result = Prepare();
            Assert.False(result.Success);
            Assert.Contains(path, result.Message);
            Assert.Empty(result.FilesToSetAside);
        }

        [Fact]
        public void PluginsAreOptional()
        {
            Directory.Delete(Path.Combine(Game, Win64 + "Plugins"), true);
            Assert.True(Prepare().Success);
        }

        [Fact]
        public void SetAsideOnlyTouchesTheProgramFolder()
        {
            Assert.Throws<InvalidDataException>(() => Updater().SetAside(["Data/Game/Calligraphy.sip"]));
            Assert.Throws<InvalidDataException>(() => Updater().SetAside([Win64 + "../../../../key.pem"]));
        }

        [Fact]
        public void PatchPakOptionIsOnlyAddedForServersThatUseIt()
        {
            ServerInfo with = new() { SiteConfigUrl = "x", PakManifestUrl = "https://example.com/pak-manifest.json" };
            ServerInfo without = new() { SiteConfigUrl = "x" };
            LaunchConfig config = new();
            Assert.Contains("-patchpak", config.ToLaunchArguments(with, default));
            Assert.DoesNotContain("-patchpak", config.ToLaunchArguments(without, default));
            config.CustomArguments = "-patchpak";
            Assert.Single(config.ToLaunchArguments(with, default), "-patchpak");
        }
    }
}
