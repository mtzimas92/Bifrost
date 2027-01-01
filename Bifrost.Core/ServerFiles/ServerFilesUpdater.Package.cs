using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bifrost.Core.Patching;
using Bifrost.Core.Serialization;

namespace Bifrost.Core.ServerFiles
{
    /// <summary>
    /// Installs the server's client package: Jarvis, its plugins and the screens that go with them.
    /// The signed list says which zip, which files in it and what each one must contain.
    /// </summary>
    public partial class ServerFilesUpdater
    {
        private const string PackageStateFileName = "client-package.json";
        private const string NewSuffix = ".new.tmp";
        private const string OldSuffix = ".old.tmp";
        private const long MaxPackageBytes = 256L * 1024 * 1024;

        // Not even a signed list can write anywhere else
        [GeneratedRegex(@"^(Data/GFx/MarvelHUD/[A-Za-z0-9_-]+(\.gfx)?|UnrealEngine3/Binaries/Win64/(dinput8|Plugins/[A-Za-z0-9_-]+)\.dll)\z")]
        private static partial Regex PackagePathRegex();

        public static bool IsValidPackagePath(string path) => path != null && PackagePathRegex().IsMatch(path);

        private string PackageStatePath => Path.Combine(_gameDirectory, CacheDirectoryName, PackageStateFileName);

        private List<ClientPackageFile> FindOutdated(ClientPackage package)
        {
            if (package.Files.Count == 0 || package.Size <= 0 || package.Size > MaxPackageBytes || string.IsNullOrEmpty(package.Sha256) ||
                package.Files.Any(f => IsValidPackagePath(f.Path) == false || f.Size <= 0 || f.Size > MaxPackageBytes || string.IsNullOrEmpty(f.Sha256)))
                throw new InvalidDataException("The server's client package has a bad entry.");

            return package.Files.Where(f => HashFile(Resolve(f.Path)) != f.Sha256).ToList();
        }

        private void InstallPackage(ClientPackage package, List<ClientPackageFile> outdated, Action<string> status)
        {
            Uri uri = ServerFilesSource.ParseAddress(package.Url) ?? throw new InvalidDataException("The client package's address must start with https://");

            if (GamePatcher.IsGameRunning(Resolve(ExecutablePath)))
                throw new InvalidOperationException("Jarvis needs an update, but the game is running. Close the game first.");

            string zipPath = Path.Combine(_gameDirectory, CacheDirectoryName, "client-package" + TempSuffix);
            Directory.CreateDirectory(Path.GetDirectoryName(zipPath));

            try
            {
                DownloadFile(uri, zipPath, "Jarvis", package.Size, package.Sha256, status);
                status?.Invoke("Installing Jarvis...");

                // Everything is unpacked and checked before the first file is replaced
                using (ZipArchive zip = ZipFile.OpenRead(zipPath))
                {
                    foreach (ClientPackageFile file in outdated)
                    {
                        ZipArchiveEntry entry = zip.GetEntry(file.Path) ?? throw new InvalidDataException($"{file.Path} is not in the client package.");
                        string path = Resolve(file.Path);
                        Directory.CreateDirectory(Path.GetDirectoryName(path));

                        using (Stream input = entry.Open())
                        using (FileStream output = File.Create(path + NewSuffix))
                        {
                            CopyAtMost(input, output, file.Size);
                            output.Flush(true);
                        }

                        if (HashFile(path + NewSuffix) != file.Sha256)
                            throw new InvalidDataException($"{file.Path} in the client package is not the file the server published.");
                    }
                }

                ReplaceAll(outdated);
            }
            finally
            {
                File.Delete(zipPath);
                foreach (string path in outdated.Select(f => Resolve(f.Path) + NewSuffix).Where(File.Exists))
                    File.Delete(path);
            }

            ClientPackageState state = new() { Files = package.Files.ToDictionary(f => f.Path, f => f.Sha256) };
            WriteAtomically(PackageStatePath, JsonSerializer.SerializeToUtf8Bytes(state, JsonContext.Default.ClientPackageState));
        }

        /// <summary>
        /// Puts all new files in place, or none of them.
        /// </summary>
        private void ReplaceAll(List<ClientPackageFile> files)
        {
            List<string> done = new();

            try
            {
                foreach (string path in files.Select(f => Resolve(f.Path)))
                {
                    if (File.Exists(path))
                        File.Move(path, path + OldSuffix, true);

                    done.Add(path);
                    File.Move(path + NewSuffix, path);
                }
            }
            catch
            {
                foreach (string path in done)
                {
                    File.Delete(path);
                    if (File.Exists(path + OldSuffix))
                        File.Move(path + OldSuffix, path);
                }

                throw;
            }

            // Files the launcher did not put there itself are kept for the player
            ClientPackageState state = LoadPackageState();
            string folder = Path.Combine(_gameDirectory, SetAsideDirectoryName, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            foreach (string relativePath in files.Select(f => f.Path))
            {
                string old = Resolve(relativePath) + OldSuffix;
                if (File.Exists(old) == false)
                    continue;

                if (state != null && state.Files.TryGetValue(relativePath, out string sha256) && sha256 == HashFile(old))
                {
                    File.Delete(old);
                    continue;
                }

                string target = Path.Combine(folder, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Move(old, target, true);
            }
        }

        private ClientPackageState LoadPackageState()
        {
            try
            {
                return File.Exists(PackageStatePath) ? JsonSerializer.Deserialize(File.ReadAllBytes(PackageStatePath), JsonContext.Default.ClientPackageState) : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static void CopyAtMost(Stream input, Stream output, long maxBytes)
        {
            byte[] buffer = new byte[81920];
            int read;
            while ((read = input.Read(buffer)) > 0)
            {
                if ((maxBytes -= read) < 0)
                    throw new InvalidDataException("A file in the client package is larger than the server said.");

                output.Write(buffer, 0, read);
            }
        }
    }
}
