using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bifrost.Core.Patching;
using Bifrost.Core.Serialization;
using Bifrost.Core.ServerFiles;

namespace Bifrost.Core.SelfUpdate
{
    /// <summary>
    /// Describes a launcher release. Signed and uploaded to the release next to the zip.
    /// </summary>
    public class LauncherRelease
    {
        public const int CurrentFormat = 1;

        public int LauncherReleaseFormat { get; set; }
        public string Version { get; set; }
        public string FileName { get; set; }
        public long Size { get; set; }
        public string Sha256 { get; set; }
    }

    /// <summary>
    /// Updates the launcher from the newest GitHub release. Only downloads files; nothing about the player is sent.
    /// </summary>
    public partial class LauncherUpdater
    {
        public const string ReleaseFileName = "bifrost-release.json";
        public const string ReleaseAddress = "https://github.com/mtzimas92/Bifrost/releases/latest/download/";
        public const string ExecutableName = "Bifrost.exe";
        public const string UpdatedArgument = "--updated";

        private const string OldSuffix = ".bifrost-old";
        private const string NewSuffix = ".bifrost-new";
        private const long MaxBytes = 512L * 1024 * 1024;

        private readonly Uri _address;
        private readonly string _executablePath;
        private readonly string _directory;
        private readonly Version _version;
        private readonly string _publicKeyPem;

        public LauncherUpdater(Uri address, string executablePath, Version version, string publicKeyPem)
        {
            _address = address;
            _executablePath = executablePath;
            _directory = Path.GetDirectoryName(executablePath);
            _version = version;
            _publicKeyPem = publicKeyPem;
        }

        public static LauncherUpdater ForThisProgram()
        {
            return new(new(ReleaseAddress), Environment.ProcessPath, Assembly.GetEntryAssembly().GetName().Version, GamePatcher.BuiltInPublicKey());
        }

        // Settings, server list and themes belong to the player and are never in here
        [GeneratedRegex(@"^[A-Za-z0-9_.-]+\.(exe|dll)\z")]
        public static partial Regex ProgramFileRegex();

        /// <summary>
        /// Returns the newest release if it is newer than this program and properly signed. Otherwise null.
        /// </summary>
        public LauncherRelease FindUpdate()
        {
            try
            {
                // Releases are for Windows, and a build run from the .NET host is not one
                if (OperatingSystem.IsWindows() == false || string.IsNullOrEmpty(_publicKeyPem) ||
                    Path.GetFileNameWithoutExtension(_executablePath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    return null;

                byte[] data = ServerFilesSource.Get(new(_address, ReleaseFileName), 64 * 1024);
                byte[] signature = ServerFilesSource.Get(new(_address, ReleaseFileName + ServerFilesUpdater.SignatureSuffix), 1024);

                using ECDsa key = ECDsa.Create();
                key.ImportFromPem(_publicKeyPem);
                if (key.VerifyData(data, signature, HashAlgorithmName.SHA256) == false)
                    return null;

                LauncherRelease release = JsonSerializer.Deserialize(data, JsonContext.Default.LauncherRelease);
                if (release.LauncherReleaseFormat != LauncherRelease.CurrentFormat || Version.TryParse(release.Version, out Version version) == false ||
                    release.Size <= 0 || release.Size > MaxBytes || release.FileName != Path.GetFileName(release.FileName))
                    return null;

                return version > new Version(_version.Major, _version.Minor, _version.Build) ? release : null;
            }
            catch (Exception)
            {
                // No connection or no release: nothing the player needs to know
                return null;
            }
        }

        /// <summary>
        /// Downloads the release and swaps the program files. On failure the old files are put back.
        /// </summary>
        public void Install(LauncherRelease release, Action<string> status = null)
        {
            string zipPath = Path.Combine(_directory, "Bifrost.Update.tmp");
            List<string> targets = new();

            try
            {
                string sha256;
                using (FileStream output = File.Create(zipPath))
                    sha256 = ServerFilesSource.Download(new(_address, Uri.EscapeDataString(release.FileName)), output, release.Size,
                        bytes => status?.Invoke($"Downloading Bifrost {release.Version}: {bytes * 100 / release.Size}%"));

                if (sha256 != release.Sha256)
                    throw new InvalidDataException("The download is not the file that was published.");

                using (ZipArchive zip = ZipFile.OpenRead(zipPath))
                {
                    foreach (ZipArchiveEntry entry in zip.Entries.Where(e => ProgramFileRegex().IsMatch(e.FullName)))
                    {
                        // The player may have renamed the program
                        string target = entry.FullName.Equals(ExecutableName, StringComparison.OrdinalIgnoreCase)
                            ? _executablePath : Path.Combine(_directory, entry.FullName);
                        targets.Add(target);
                        entry.ExtractToFile(target + NewSuffix, true);
                    }
                }

                if (targets.Contains(_executablePath) == false)
                    throw new InvalidDataException("The download has no launcher in it.");

                Swap(targets);
            }
            finally
            {
                TryDelete(zipPath);
                foreach (string target in targets)
                    TryDelete(target + NewSuffix);
            }
        }

        // Windows does not allow overwriting a running program, but it does allow renaming it
        private static void Swap(List<string> targets)
        {
            List<string> done = new();

            try
            {
                foreach (string target in targets)
                {
                    if (File.Exists(target))
                        File.Move(target, target + OldSuffix, true);

                    done.Add(target);
                    File.Move(target + NewSuffix, target);
                }
            }
            catch
            {
                PutBack(done);
                throw;
            }
        }

        private static void PutBack(IEnumerable<string> targets)
        {
            foreach (string target in targets)
            {
                if (File.Exists(target + OldSuffix))
                    File.Move(target + OldSuffix, target, true);
            }
        }

        public void Restart()
        {
            try
            {
                Process.Start(new ProcessStartInfo(_executablePath, [UpdatedArgument]) { WorkingDirectory = Directory.GetCurrentDirectory() });
            }
            catch
            {
                PutBack(ProgramFiles());
                throw;
            }
        }

        /// <summary>
        /// Removes what the last update replaced. The old program may still be closing, so leftovers are tried again next time.
        /// </summary>
        public void DeleteOldFiles()
        {
            foreach (string path in ProgramFiles())
                TryDelete(path + OldSuffix);
        }

        // Only names this class made: a program file with that ending
        private List<string> ProgramFiles()
        {
            return Directory.GetFiles(_directory, "*" + OldSuffix)
                .Select(path => path[..^OldSuffix.Length])
                .Where(path => path.Equals(_executablePath, StringComparison.OrdinalIgnoreCase) || (ProgramFileRegex().IsMatch(Path.GetFileName(path)) && File.Exists(path)))
                .ToList();
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
