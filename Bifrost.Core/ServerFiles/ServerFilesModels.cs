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
    /// The original, Jarvis and plugin DLLs for this server. Nothing on this list is ever downloaded by the launcher.
    /// </summary>
    public class ApprovedFileList
    {
        public const int CurrentVersion = 1;

        public int ListVersion { get; set; }
        public long Release { get; set; }                   // only ever goes up
        public string DownloadPage { get; set; }            // where players get Jarvis and the plugins
        public List<ApprovedFile> Files { get; set; } = new();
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

        internal static ServerFilesResult Ok() => new() { Success = true };
        internal static ServerFilesResult Fail(string message) => new() { Message = message };
    }
}
