using System.Text.Json.Serialization;

namespace Bifrost.Core.ServerFiles
{
    /// <summary>
    /// The pak files a server wants. Other launchers can read this too; they ignore Release and Sha256.
    /// </summary>
    public class PakManifest
    {
        public const int CurrentVersion = 1;

        public int ManifestVersion { get; set; }
        public long Release { get; set; }                   // only ever goes up
        public string CdnHost { get; set; }
        public List<PakManifestFile> PakFiles { get; set; } = new();
    }

    public class PakManifestFile
    {
        public string FileName { get; set; }
        public long Size { get; set; }
        public uint Crc32 { get; set; }
        public string Sha256 { get; set; }
    }

    [JsonConverter(typeof(JsonStringEnumConverter<ApprovedFileKind>))]
    public enum ApprovedFileKind
    {
        Game,       // shipped with the game
        Jarvis,
        Plugin,
    }

    /// <summary>
    /// The original, Jarvis and plugin DLLs for this server. Only the files in Package are ever downloaded by the launcher.
    /// </summary>
    public class ApprovedFileList
    {
        public const int CurrentVersion = 1;

        public int ListVersion { get; set; }
        public long Release { get; set; }                   // only ever goes up
        public string DownloadPage { get; set; }            // where players get Jarvis and the plugins
        public List<ApprovedFile> Files { get; set; } = new();

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ClientPackage Package { get; set; }          // null: players install Jarvis themselves
    }

    /// <summary>
    /// A zip with Jarvis, its plugins and screens. Paths in the zip are relative to the game directory.
    /// </summary>
    public class ClientPackage
    {
        public string Url { get; set; }
        public long Size { get; set; }
        public string Sha256 { get; set; }
        public List<ClientPackageFile> Files { get; set; } = new();     // anything else in the zip is ignored
    }

    public class ClientPackageFile
    {
        public string Path { get; set; }
        public long Size { get; set; }
        public string Sha256 { get; set; }
    }

    /// <summary>
    /// What the launcher installed, by path and SHA-256.
    /// </summary>
    public class ClientPackageState
    {
        public Dictionary<string, string> Files { get; set; } = new();
    }

    public class ApprovedFile
    {
        public string Path { get; set; }                    // relative to the game directory
        public string Sha256 { get; set; }
        public ApprovedFileKind Kind { get; set; }
    }

    /// <summary>
    /// Whether the game may start, and what the player can do about it if not.
    /// </summary>
    public class ServerFilesResult
    {
        public bool Success { get; init; }
        public string Message { get; init; } = string.Empty;
        public IReadOnlyList<string> FilesToSetAside { get; init; } = [];
        public string DownloadPage { get; init; } = string.Empty;

        // The game may start with these, but the player has not confirmed them yet
        public IReadOnlyList<string> NewMods { get; init; } = [];

        // The player has to agree before the client package is installed for the first time
        public bool NeedsInstall { get; init; }

        internal static ServerFilesResult AskToInstall(ClientPackage package) => new()
        {
            NeedsInstall = true,
            Message = "This server needs Jarvis and its plugin. The launcher can install them for you " +
                $"({Math.Max(1, package.Size / (1024 * 1024))} MB from {ServerFilesSource.ParseAddress(package.Url)?.Host}).\n\n" +
                "Files that are replaced are kept in the game folder, in Bifrost.SetAside. Later updates are installed without asking.",
        };

        internal static ServerFilesResult Ok() => new() { Success = true };
        internal static ServerFilesResult Fail(string message) => new() { Message = message };
    }
}
