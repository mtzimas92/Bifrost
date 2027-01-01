using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Bifrost.Core.Patching;
using Bifrost.Core.Serialization;

namespace Bifrost.Core.ServerFiles
{
    /// <summary>
    /// Gets a server's pak files ready and checks the DLLs the game can load.
    /// Unknown DLLs next to the game exe (graphics mods) only give a warning: the Jarvis plugin reports them to the server.
    /// The server refuses players whose files do not match, so any failure here stops the launch.
    /// </summary>
    public partial class ServerFilesUpdater
    {
        public const string ManifestFileName = "pak-manifest.json";
        public const string ApprovedFilesFileName = "approved-files.json";
        public const string SignatureSuffix = ".sig";
        public const string GameDataDirectory = "Data/Game";
        public const string ProgramDirectory = "UnrealEngine3/Binaries/Win64";
        public const string ExecutablePath = ProgramDirectory + "/MarvelHeroesOmega.exe";
        public const string JarvisPath = ProgramDirectory + "/dinput8.dll";
        public const string PluginDirectory = ProgramDirectory + "/Plugins";

        private const string CacheDirectoryName = "Bifrost.ServerFiles";
        private const string SetAsideDirectoryName = "Bifrost.SetAside";
        private const string ConfirmedModsFileName = "confirmed-mods.txt";
        private const string TempSuffix = ".download.tmp";
        private const int MaxListBytes = 1024 * 1024;
        private const long MaxPakBytes = 1024L * 1024 * 1024;

        // The game's own data is never replaced
        private static readonly string[] StockPakFiles = ["Calligraphy.sip", "mu_cdata.sip"];
        private static readonly string[] LibraryExtensions = [".dll", ".asi", ".addon", ".addon64"];      // the last two are ReShade add-ons

        // Graphics mods the server allows, so they give no warning: ReShade, dgVoodoo and NVIDIA DLSS. Only next to the game exe.
        // Their versions differ too much for a list of fingerprints. The Jarvis plugin still reports each file to the server.
        private static readonly string[] KnownGraphicsMods =
        [
            "d3d9.dll", "d3d9_dgvd.dll", "dxgi.dll", "dlss5-feed.addon64", "renodx-dlss5.addon64",
            "ReshadeEffectShaderToggler.addon64", "nvngx_dlss.dll", "nvngx_dlssnr.dll",
        ];

        private readonly string _gameDirectory;
        private readonly string _publicKeyPem;

        public ServerFilesUpdater(string gameDirectory, string publicKeyPem)
        {
            _gameDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameDirectory));
            _publicKeyPem = publicKeyPem;
        }

        [GeneratedRegex(@"^[A-Za-z0-9_-]+\.sip\z")]
        private static partial Regex PakFileNameRegex();

        public static bool IsValidPakFileName(string fileName)
        {
            return fileName != null && PakFileNameRegex().IsMatch(fileName) && StockPakFiles.Contains(fileName, StringComparer.OrdinalIgnoreCase) == false;
        }

        /// <summary>
        /// Runs everything a player needs before starting the game. The address is that of the server's pak-manifest.json.
        /// The player is asked once before the client package is installed. After that it is updated without asking.
        /// </summary>
        public ServerFilesResult Prepare(string manifestUrl, Action<string> status = null, bool installPackage = false)
        {
            try
            {
                Uri manifestUri = ServerFilesSource.ParseAddress(manifestUrl?.Trim())
                    ?? throw new InvalidDataException("The server's file address must start with https://");

                if (string.IsNullOrEmpty(_publicKeyPem))
                    throw new InvalidDataException("This launcher was built without an update key.");

                status?.Invoke("Checking the server's file list...");
                PakManifest manifest = FetchSigned(manifestUri, JsonContext.Default.PakManifest, m => m.ManifestVersion, PakManifest.CurrentVersion, m => m.Release);
                ApprovedFileList approved = FetchSigned(new Uri(manifestUri, ApprovedFilesFileName), JsonContext.Default.ApprovedFileList,
                    a => a.ListVersion, ApprovedFileList.CurrentVersion, a => a.Release);

                status?.Invoke("Checking the game's DLL files...");
                string packageError = null;
                List<ClientPackageFile> outdated = approved.Package == null ? new() : FindOutdated(approved.Package);
                if (outdated.Count > 0)
                {
                    if (installPackage == false && LoadPackageState() == null)
                        return ServerFilesResult.AskToInstall(approved.Package);

                    try
                    {
                        InstallPackage(approved.Package, outdated, status);
                    }
                    catch (IOException e)
                    {
                        // A failed download does not have to stop players whose files are still approved
                        packageError = e.Message;
                    }
                }

                ServerFilesResult result = CheckFiles(approved);
                if (result.Success == false)
                    return packageError == null ? result : ServerFilesResult.Fail($"The game was not started.\n{packageError}");

                UpdatePaks(manifest, status);
                return result;
            }
            catch (Exception e)
            {
                return ServerFilesResult.Fail($"The game was not started.\n{e.Message}");
            }
        }

        /// <summary>
        /// Moves files out of the game's program folder. They are kept, not deleted. Returns the folder they are in.
        /// </summary>
        public string SetAside(IEnumerable<string> relativePaths)
        {
            string folder = Path.Combine(_gameDirectory, SetAsideDirectoryName, DateTime.Now.ToString("yyyyMMdd-HHmmss"));

            foreach (string relativePath in relativePaths)
            {
                string source = Resolve(relativePath);
                if (relativePath.StartsWith(ProgramDirectory + "/", StringComparison.OrdinalIgnoreCase) == false)
                    throw new InvalidDataException($"{relativePath} is not in the game's program folder.");

                string target = Path.Combine(folder, Path.GetRelativePath(Resolve(ProgramDirectory), source));
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Move(source, target);
            }

            return folder;
        }

        #region Signed lists

        private T FetchSigned<T>(Uri uri, JsonTypeInfo<T> typeInfo, Func<T, int> getVersion, int version, Func<T, long> getRelease) where T : class
        {
            string cachePath = CachePathFor(uri);
            T cached = LoadCached(cachePath, typeInfo);

            byte[] data, signature;
            try
            {
                data = ServerFilesSource.Get(uri, MaxListBytes);
                signature = ServerFilesSource.Get(new Uri(uri.GetLeftPart(UriPartial.Path) + SignatureSuffix), 1024);
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
            {
                // The website being down does not have to stop players who are already up to date
                return cached ?? throw new IOException($"Could not reach the server's file list. Check your connection and try again.\n({e.Message})");
            }

            if (IsSigned(data, signature) == false)
                throw new InvalidDataException("The server's file list is not signed with the expected key.");

            T list = JsonSerializer.Deserialize(data, typeInfo);
            if (list == null || getVersion(list) != version)
                throw new InvalidDataException("This launcher does not understand the server's file list. A newer launcher may be needed.");

            if (cached != null && getRelease(list) < getRelease(cached))
                throw new InvalidDataException("The server offered an older file list than before.");

            Directory.CreateDirectory(Path.GetDirectoryName(cachePath));
            WriteAtomically(cachePath + SignatureSuffix, signature);
            WriteAtomically(cachePath, data);
            return list;
        }

        private T LoadCached<T>(string path, JsonTypeInfo<T> typeInfo) where T : class
        {
            // An interrupted save leaves a pair that does not verify, which counts as having no copy
            if (File.Exists(path) == false || File.Exists(path + SignatureSuffix) == false)
                return null;

            byte[] data = File.ReadAllBytes(path);
            return IsSigned(data, File.ReadAllBytes(path + SignatureSuffix)) ? JsonSerializer.Deserialize(data, typeInfo) : null;
        }

        private bool IsSigned(byte[] data, byte[] signature)
        {
            using ECDsa key = ECDsa.Create();
            key.ImportFromPem(_publicKeyPem);
            return key.VerifyData(data, signature, HashAlgorithmName.SHA256);
        }

        private string CachePathFor(Uri uri)
        {
            string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri)))[..16].ToLowerInvariant();
            return Path.Combine(_gameDirectory, CacheDirectoryName, id + ".json");
        }

        private static void WriteAtomically(string path, byte[] data)
        {
            File.WriteAllBytes(path + ".tmp", data);
            File.Move(path + ".tmp", path, true);
        }

        #endregion

        #region DLL check

        private ServerFilesResult CheckFiles(ApprovedFileList approved)
        {
            // A path can have several approved versions
            Dictionary<string, List<ApprovedFile>> byPath = approved.Files
                .GroupBy(f => f.Path.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            List<string> notApproved = new();
            List<string> damaged = new();
            List<string> mods = new();

            foreach (string relativePath in FindLibraries())
            {
                bool known = byPath.TryGetValue(relativePath, out List<ApprovedFile> versions);
                if (known && versions.Any(v => v.Sha256 == HashFile(Resolve(relativePath))))
                    continue;

                // Moving one of the game's own files away would break the game
                if (known && versions.Any(v => v.Kind == ApprovedFileKind.Game))
                    damaged.Add(relativePath);
                else if (known == false && relativePath.StartsWith(PluginDirectory + "/", StringComparison.OrdinalIgnoreCase) == false)
                    mods.Add(relativePath);
                else
                    notApproved.Add(relativePath);
            }

            // Listed game data has to be original too: the server compares it at login
            foreach ((string relativePath, List<ApprovedFile> versions) in byPath)
            {
                if (relativePath.StartsWith(GameDataDirectory + "/", StringComparison.OrdinalIgnoreCase) &&
                    versions.Any(v => v.Sha256 == HashFile(Resolve(relativePath))) == false)
                    damaged.Add(relativePath);
            }

            string downloadPage = ServerFilesSource.ParseAddress(approved.DownloadPage)?.AbsoluteUri ?? string.Empty;

            if (damaged.Count > 0)
            {
                return ServerFilesResult.Fail("These game files are missing or are not the originals. " +
                    $"Restore them from a clean copy of the game, then try again:\n\n{FormatList(damaged)}");
            }

            if (notApproved.Count > 0)
            {
                return new()
                {
                    Message = $"These files are not approved for this server, so the game was not started:\n\n{FormatList(notApproved)}",
                    FilesToSetAside = notApproved,
                    DownloadPage = downloadPage,
                };
            }

            if (File.Exists(Resolve(JarvisPath)) == false)
            {
                return new()
                {
                    Message = "This server needs Jarvis, and it is not installed.",
                    DownloadPage = downloadPage,
                };
            }

            HashSet<string> confirmed = new(LoadConfirmedMods());
            List<string> newMods = mods.Where(path => IsKnownGraphicsMod(path) == false && confirmed.Contains(ModLine(path)) == false).ToList();
            return new()
            {
                Success = true,
                NewMods = newMods,
                Message = newMods.Count == 0 ? string.Empty : "These files are not part of the game. Graphics mods such as ReShade are fine, " +
                    $"but the server is told which files you use and can refuse them:\n\n{FormatList(newMods)}",
            };
        }

        public static bool IsKnownGraphicsMod(string relativePath)
        {
            return KnownGraphicsMods.Any(name => $"{ProgramDirectory}/{name}".Equals(relativePath, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Remembers mods the player has agreed to use, so there is no warning until a file changes.
        /// </summary>
        public void ConfirmMods(IEnumerable<string> relativePaths)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ConfirmedModsPath));
            File.WriteAllLines(ConfirmedModsPath, LoadConfirmedMods().Union(relativePaths.Select(ModLine)).ToArray());
        }

        private string ConfirmedModsPath => Path.Combine(_gameDirectory, CacheDirectoryName, ConfirmedModsFileName);

        private string[] LoadConfirmedMods() => File.Exists(ConfirmedModsPath) ? File.ReadAllLines(ConfirmedModsPath) : [];

        private string ModLine(string relativePath) => $"{HashFile(Resolve(relativePath))} {relativePath}";

        /// <summary>
        /// Everything in the program folder and its subfolders that Windows or a mod loader could load into the game.
        /// </summary>
        public List<string> FindLibraries()
        {
            string programDirectory = Resolve(ProgramDirectory);
            if (Directory.Exists(programDirectory) == false)
                throw new DirectoryNotFoundException("This server needs the 64-bit game, and it was not found.");

            // The defaults would skip hidden and system files
            EnumerationOptions options = new() { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false };

            return Directory.EnumerateFiles(programDirectory, "*", options)
                .Where(path => LibraryExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                .Select(path => Path.GetRelativePath(_gameDirectory, path).Replace('\\', '/'))
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static string FormatList(List<string> paths)
        {
            const int MaxShown = 10;
            string text = string.Join("\n", paths.Take(MaxShown));
            return paths.Count > MaxShown ? $"{text}\nand {paths.Count - MaxShown} more" : text;
        }

        #endregion

        #region Pak files

        private void UpdatePaks(PakManifest manifest, Action<string> status)
        {
            Uri host = ServerFilesSource.ParseAddress(manifest.CdnHost?.TrimEnd('/') + "/")
                ?? throw new InvalidDataException("The server's download address must start with https://");

            foreach (PakManifestFile file in manifest.PakFiles)
            {
                if (IsValidPakFileName(file.FileName) == false || file.Size <= 0 || file.Size > MaxPakBytes || string.IsNullOrEmpty(file.Sha256))
                    throw new InvalidDataException($"The server's file list has a bad entry: {file.FileName}");
            }

            foreach (PakManifestFile file in manifest.PakFiles)
            {
                string path = Resolve($"{GameDataDirectory}/{file.FileName}");
                if (IsUpToDate(path, file))
                    continue;

                if (GamePatcher.IsGameRunning(Resolve(ExecutablePath)))
                    throw new IOException($"{file.FileName} needs an update, but the game is running. Close the game first.");

                DownloadFile(new Uri(host, $"{file.FileName}?v={file.Crc32:x8}"), path, file.FileName, file.Size, file.Sha256, status);
            }
        }

        private static bool IsUpToDate(string path, PakManifestFile file)
        {
            FileInfo info = new(path);
            return info.Exists && info.Length == file.Size && HashFile(path) == file.Sha256;
        }

        private static void DownloadFile(Uri uri, string path, string name, long size, string expectedSha256, Action<string> status)
        {
            string tempPath = path + TempSuffix;

            try
            {
                int lastPercent = -1;
                void Report(long bytes)
                {
                    int percent = (int)(bytes * 100 / size);
                    if (percent == lastPercent)
                        return;

                    lastPercent = percent;
                    status?.Invoke($"Downloading {name}: {percent}%");
                }

                string sha256;
                try
                {
                    using FileStream output = File.Create(tempPath);
                    sha256 = ServerFilesSource.Download(uri, output, size, Report);
                    output.Flush(true);
                }
                catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
                {
                    throw new IOException($"Could not download {name}. Your current file was not changed.\n({e.Message})");
                }

                if (sha256 != expectedSha256)
                    throw new InvalidDataException($"The downloaded {name} is not the file the server published. Your current file was not changed.");

                File.Move(tempPath, path, true);
            }
            finally
            {
                File.Delete(tempPath);
            }
        }

        #endregion

        private string Resolve(string relativePath)
        {
            string fullPath = Path.GetFullPath(Path.Combine(_gameDirectory, relativePath));
            if (fullPath.StartsWith(_gameDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) == false)
                throw new InvalidDataException("The server's file list tried to leave the game directory.");

            return fullPath;
        }

        public static string HashFile(string path)
        {
            if (File.Exists(path) == false)
                return string.Empty;

            using FileStream stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
    }
}
