using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Bifrost.Core.Serialization;
using Bifrost.Core.ServerFiles;
using Xunit;

namespace Bifrost.Core.Tests
{
    public sealed partial class ServerFilesTests
    {
        private const string Hud = "Data/GFx/MarvelHUD/";

        private static readonly Dictionary<string, string> PackageOne = new()
        {
            [Win64 + "dinput8.dll"] = "jarvis one", [Win64 + "Plugins/TbuePlugin.dll"] = "plugin one", [Hud + "stashPanel.gfx"] = "stash one",
            [Hud + "hud_manager"] = "hud one", ["Data/Game/patch.sip"] = "old patch in the zip", ["Tahiti-Client-Files/README.txt"] = "read me",
        };

        private static void MakeZip(string path, Dictionary<string, string> files)
        {
            using ZipArchive zip = new(File.Create(path), ZipArchiveMode.Create);
            foreach ((string name, string text) in files)
            {
                using Stream stream = zip.CreateEntry(name).Open();
                stream.Write(Encoding.UTF8.GetBytes(text));
            }
        }

        private void PublishPackage(Dictionary<string, string> files)
        {
            MakeZip(Path.Combine(Web, "client.zip"), files);
            _change = s => (s.Jarvis, s.Plugins, s.ClientPackage, s.ClientPackageUrl) = ([], [], "web/client.zip", _address + "client.zip");
            Publish();
        }

        private ServerFilesResult Install() => Updater().Prepare(ManifestUrl, installPackage: true);
        private string ReadGame(string path) => File.ReadAllText(Path.Combine(Game, path));
        private string[] Leftovers() => Directory.GetFiles(_root, "*.tmp", SearchOption.AllDirectories);

        private string[] AsideFiles()
        {
            string folder = Path.Combine(Game, "Bifrost.SetAside");
            return Directory.Exists(folder) ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(Path.GetFileName).Order().ToArray() : [];
        }

        [Fact]
        public void AsksOnceThenInstallsAndUpdatesTheClientPackage()
        {
            Directory.Delete(Path.Combine(Game, Win64 + "Plugins"), true);
            File.Delete(Path.Combine(Game, Win64 + "dinput8.dll"));
            WriteGame(Hud + "stashPanel.gfx", "the player's own");
            PublishPackage(PackageOne);

            ServerFilesResult result = Prepare();
            Assert.True(result.NeedsInstall);
            Assert.False(result.Success);
            Assert.False(File.Exists(Path.Combine(Game, Win64 + "dinput8.dll")));
            Assert.DoesNotContain("client.zip", _requests);

            result = Install();
            Assert.True(result.Success, result.Message);
            Assert.Equal("jarvis one", ReadGame(Win64 + "dinput8.dll"));
            Assert.Equal("plugin one", ReadGame(Win64 + "Plugins/TbuePlugin.dll"));
            Assert.Equal("stash one", ReadGame(Hud + "stashPanel.gfx"));
            Assert.Equal("hud one", ReadGame(Hud + "hud_manager"));
            Assert.Equal("patch one", ReadPatch());         // from the pak list, never from the zip
            Assert.False(Directory.Exists(Path.Combine(Game, "Tahiti-Client-Files")));
            Assert.Equal(["stashPanel.gfx"], AsideFiles());
            Assert.Empty(Leftovers());

            Assert.True(Prepare().Success);
            Assert.Single(_requests, "client.zip");

            WriteGame(Win64 + "Plugins/Tahiti/settings.ini", "mine");
            PublishPackage(new(PackageOne) { [Win64 + "Plugins/TbuePlugin.dll"] = "plugin two" });
            Assert.True(Prepare().Success);
            Assert.Equal("plugin two", ReadGame(Win64 + "Plugins/TbuePlugin.dll"));
            Assert.Equal("mine", ReadGame(Win64 + "Plugins/Tahiti/settings.ini"));
            Assert.Equal(["stashPanel.gfx"], AsideFiles());
        }

        [Fact]
        public void ChangedClientPackageInstallsNothing()
        {
            PublishPackage(PackageOne);
            string zip = Path.Combine(Web, "client.zip");
            byte[] data = File.ReadAllBytes(zip);
            data[^30] ^= 1;
            File.WriteAllBytes(zip, data);

            Assert.False(Install().Success);
            Assert.Equal("jarvis", ReadGame(Win64 + "dinput8.dll"));
            Assert.False(File.Exists(Path.Combine(Game, Hud + "hud_manager")));
            Assert.Empty(Leftovers());
        }

        [Fact]
        public void KeepsPlayingWithApprovedFilesWhenThePackageCannotBeDownloaded()
        {
            _change = s => (s.ClientPackage, s.ClientPackageUrl) = ("web/client.zip", _address + "missing.zip");     // the old DLLs stay approved
            MakeZip(Path.Combine(Web, "client.zip"), PackageOne);
            Publish();
            Assert.True(Install().Success);
            Assert.Equal("jarvis", ReadGame(Win64 + "dinput8.dll"));

            File.Delete(Path.Combine(Game, Win64 + "dinput8.dll"));
            ServerFilesResult result = Install();
            Assert.False(result.Success);
            Assert.Contains("Could not download", result.Message);
        }

        [Fact]
        public void PutsEverythingBackWhenOneFileCannotBeReplaced()
        {
            PublishPackage(PackageOne);
            using (File.Open(Path.Combine(Game, Win64 + "Plugins/TbuePlugin.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.False(Install().Success);

            Assert.Equal("jarvis", ReadGame(Win64 + "dinput8.dll"));
            Assert.Equal("plugin", ReadGame(Win64 + "Plugins/TbuePlugin.dll"));
            Assert.Empty(Leftovers());
            Assert.True(Install().Success);
        }

        [Theory]
        [InlineData("UnrealEngine3/Binaries/Win64/MarvelHeroesOmega.exe")]
        [InlineData("UnrealEngine3/Binaries/Win64/bink2w64.dll")]
        [InlineData("UnrealEngine3/Binaries/Win64/Plugins/../../../../../evil.dll")]
        [InlineData("Data/Game/Calligraphy.sip")]
        [InlineData("Data/GFx/MarvelHUD/evil.exe")]
        [InlineData("C:/evil.dll")]
        [InlineData("UnrealEngine3/Binaries/Win64/dinput8.dll\n")]
        public void RefusesPackagePathsOutsideItsFolders(string path)
        {
            Assert.False(ServerFilesUpdater.IsValidPackagePath(path));
            ApprovedFileList list = new()
            {
                ListVersion = 1, Release = 90,
                Package = new() { Url = _address + "client.zip", Size = 5, Sha256 = "00", Files = [new() { Path = path, Size = 5, Sha256 = "00" }] },
            };
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(list, JsonContext.Default.ApprovedFileList);
            File.WriteAllBytes(Path.Combine(Web, "approved-files.json"), data);
            File.WriteAllBytes(Path.Combine(Web, "approved-files.json.sig"), _key.SignData(data, System.Security.Cryptography.HashAlgorithmName.SHA256));
            Assert.Contains("bad entry", Install().Message);
        }

        [Fact]
        public void RefusesToPublishPrivateData()
        {
            string user = Environment.UserName;
            foreach (string text in new[] { $"C:\\Users\\{user}\\Desktop", _key.ExportPkcs8PrivateKeyPem(), "ghp_" + new string('a', 36) })
            {
                Assert.NotEmpty(LeakCheck.Find("a.dll", Encoding.UTF8.GetBytes("xx\0" + text + "\0xx")));
                Assert.NotEmpty(LeakCheck.Find("a.dll", Encoding.Unicode.GetBytes("xx\0" + text + "\0xx")));
            }

            Assert.NotEmpty(LeakCheck.Find("game.log", [1]));
            Assert.Empty(LeakCheck.Find("a.dll", Encoding.UTF8.GetBytes($"https://github.com/{user}as92x/Bifrost C:\\a\\_work\\x.dll")));
            Assert.ThrowsAny<InvalidDataException>(() => PublishPackage(new(PackageOne) { [Hud + "stashPanel.gfx"] = $"C:\\Users\\{user}\\x" }));
        }
    }
}
