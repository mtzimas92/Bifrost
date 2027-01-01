using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Bifrost.Core.Helpers;
using Bifrost.Core.Serialization;
using Bifrost.Core.ServerFiles;

/// <summary>
/// What to publish. Relative paths start from the folder of the settings file.
/// </summary>
public class PublishSettings
{
    public string CdnHost { get; set; } = "https://example.com/pak-cdn/";
    public string DownloadPage { get; set; } = "https://example.com/jarvis";
    public string PrivateKey { get; set; } = "patch-private-key.pem";
    public string GameFiles { get; set; } = "game-files.json";
    public string Output { get; set; } = "upload";
    public List<string> PakFiles { get; set; } = new();
    public List<string> Jarvis { get; set; } = new();       // every approved dinput8.dll
    public List<string> Plugins { get; set; } = new();      // every approved plugin, under the name players use
    public string ClientPackage { get; set; } = "";         // the zip the launcher installs for players; its DLLs are approved too
    public string ClientPackageUrl { get; set; } = "";      // where players download that same zip
}

[JsonSerializable(typeof(PublishSettings))]
[JsonSourceGenerationOptions(WriteIndented = true)]
public partial class PublishJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Makes and checks the files behind a server's pak manifest address.
/// </summary>
public static class ServerFilesPublisher
{
    private static readonly string[] StockPakFiles = ["Calligraphy.sip", "mu_cdata.sip"];

    /// <summary>
    /// Lists the game's own files from a clean copy, so they stay approved. Done once and then reviewed by hand.
    /// </summary>
    public static int GameList(string gameFolder, string outputPath)
    {
        ServerFilesUpdater updater = new(gameFolder, string.Empty);
        List<string> paths = updater.FindLibraries();
        paths.AddRange(StockPakFiles.Select(name => $"{ServerFilesUpdater.GameDataDirectory}/{name}"));

        ApprovedFileList list = new() { ListVersion = ApprovedFileList.CurrentVersion };
        foreach (string path in paths)
        {
            string directory = path[..path.LastIndexOf('/')];
            string sha256 = ServerFilesUpdater.HashFile(Path.Combine(gameFolder, path));
            if (sha256.Length == 0)
                throw new FileNotFoundException($"{path} is missing from that game folder.");

            // Mods are approved one by one in the publish settings, never by being in the folder
            if (path.Equals(ServerFilesUpdater.JarvisPath, StringComparison.OrdinalIgnoreCase) || directory.EndsWith("Plugins", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"  left out  {path}");
                continue;
            }

            list.Files.Add(new() { Path = path, Sha256 = sha256, Kind = ApprovedFileKind.Game });
            Console.WriteLine($"  {sha256[..16]}  {path}");
        }

        File.WriteAllBytes(outputPath, JsonSerializer.SerializeToUtf8Bytes(list, JsonContext.Default.ApprovedFileList));
        Console.WriteLine($"{list.Files.Count} files written to {outputPath}. Read the list: every file on it will be allowed into your players' game.");
        return 0;
    }

    public static int Publish(string settingsPath, long release)
    {
        settingsPath = Path.GetFullPath(settingsPath);
        if (File.Exists(settingsPath) == false)
        {
            File.WriteAllBytes(settingsPath, JsonSerializer.SerializeToUtf8Bytes(new PublishSettings(), PublishJsonContext.Default.PublishSettings));
            Console.WriteLine($"{settingsPath} did not exist, so an empty one was made. Fill it in and run this again.");
            return 1;
        }

        PublishSettings settings = JsonSerializer.Deserialize(File.ReadAllBytes(settingsPath), PublishJsonContext.Default.PublishSettings);
        string Full(string path) => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(settingsPath), path));

        PakManifest manifest = new()
        {
            ManifestVersion = PakManifest.CurrentVersion,
            Release = release,
            CdnHost = settings.CdnHost.TrimEnd('/') + "/",
        };

        foreach (string path in settings.PakFiles.Select(Full))
        {
            string name = Path.GetFileName(path);
            if (ServerFilesUpdater.IsValidPakFileName(name) == false)
                throw new InvalidDataException($"{name} cannot be published. It must be a .sip file that is not one of the game's own.");

            manifest.PakFiles.Add(new()
            {
                FileName = name,
                Size = new FileInfo(path).Length,
                Crc32 = Crc32.HashFile(path),
                Sha256 = ServerFilesUpdater.HashFile(path),
            });
        }

        if (manifest.PakFiles.Count == 0)
            throw new InvalidDataException("There are no pak files in the settings.");

        if (settings.Jarvis.Count == 0 && string.IsNullOrEmpty(settings.ClientPackage))
            throw new InvalidDataException("There is no approved Jarvis in the settings. Nobody could start the game.");

        ApprovedFileList approved = JsonSerializer.Deserialize(File.ReadAllBytes(Full(settings.GameFiles)), JsonContext.Default.ApprovedFileList);
        approved.ListVersion = ApprovedFileList.CurrentVersion;
        approved.Release = release;
        approved.DownloadPage = settings.DownloadPage;

        void Approve(string path, string gamePath, ApprovedFileKind kind)
        {
            string sha256 = ServerFilesUpdater.HashFile(path);
            if (sha256.Length == 0)
                throw new FileNotFoundException($"{path} was not found.");

            approved.Files.Add(new() { Path = gamePath, Sha256 = sha256, Kind = kind });
        }

        foreach (string path in settings.Jarvis.Select(Full))
            Approve(path, ServerFilesUpdater.JarvisPath, ApprovedFileKind.Jarvis);

        foreach (string path in settings.Plugins.Select(Full))
            Approve(path, $"{ServerFilesUpdater.PluginDirectory}/{Path.GetFileName(path)}", ApprovedFileKind.Plugin);

        if (string.IsNullOrEmpty(settings.ClientPackage) == false)
        {
            approved.Package = ReadPackage(Full(settings.ClientPackage), settings.ClientPackageUrl);
            foreach (ClientPackageFile file in approved.Package.Files.Where(f => f.Path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
            {
                if (approved.Files.Any(f => f.Path == file.Path && f.Sha256 == file.Sha256) == false)
                    approved.Files.Add(new() { Path = file.Path, Sha256 = file.Sha256, Kind = file.Path == ServerFilesUpdater.JarvisPath ? ApprovedFileKind.Jarvis : ApprovedFileKind.Plugin });
            }
        }

        using ECDsa key = SigningKey.Load(Full(settings.PrivateKey));

        string output = Full(settings.Output);
        Directory.CreateDirectory(output);

        foreach (string path in settings.PakFiles.Select(Full))
            File.Copy(path, Path.Combine(output, Path.GetFileName(path)), true);

        void WriteSigned(string name, byte[] data)
        {
            File.WriteAllBytes(Path.Combine(output, name), data);
            File.WriteAllBytes(Path.Combine(output, name + ServerFilesUpdater.SignatureSuffix), key.SignData(data, HashAlgorithmName.SHA256));
        }

        WriteSigned(ServerFilesUpdater.ManifestFileName, JsonSerializer.SerializeToUtf8Bytes(manifest, JsonContext.Default.PakManifest));
        WriteSigned(ServerFilesUpdater.ApprovedFilesFileName, JsonSerializer.SerializeToUtf8Bytes(approved, JsonContext.Default.ApprovedFileList));

        Console.WriteLine($"Release {release} written to {output}");
        foreach (PakManifestFile file in manifest.PakFiles)
            Console.WriteLine($"  {file.FileName}  {file.Size:N0} bytes  CRC32 0x{file.Crc32:X8}");
        foreach (ApprovedFile file in approved.Files.Where(f => f.Kind != ApprovedFileKind.Game))
            Console.WriteLine($"  approved {file.Kind}: {Path.GetFileName(file.Path)}  {file.Sha256[..16]}");

        Console.WriteLine("Upload the .sip files first and the .json and .sig files last. Never upload the private key.");
        Console.WriteLine("The server must run the same .sip files, or it will refuse everyone who updated.");
        return 0;
    }

    private static ClientPackage ReadPackage(string path, string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out _) == false)
            throw new InvalidDataException("ClientPackageUrl must be the address players download the client package from.");

        byte[] data = File.ReadAllBytes(path);
        LeakCheck.Require(Path.GetFileName(path), data);

        ClientPackage package = new() { Url = url, Size = data.Length, Sha256 = ServerFilesUpdater.HashFile(path) };
        using ZipArchive zip = new(new MemoryStream(data));
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            if (ServerFilesUpdater.IsValidPackagePath(entry.FullName) == false)
            {
                Console.WriteLine($"  not installed by the launcher: {entry.FullName}");
                continue;
            }

            using Stream stream = entry.Open();
            package.Files.Add(new() { Path = entry.FullName, Size = entry.Length, Sha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant() });
        }

        if (package.Files.Any(f => f.Path == ServerFilesUpdater.JarvisPath) == false)
            throw new InvalidDataException($"There is no {ServerFilesUpdater.JarvisPath} in {path}.");

        Console.WriteLine($"  client package: {package.Files.Count} files, {data.Length:N0} bytes, from {url}");
        return package;
    }

    /// <summary>
    /// Runs the launcher's own update and DLL check against a game folder.
    /// </summary>
    public static int Prepare(string manifestUrl, string gameFolder, string publicKeyPath)
    {
        ServerFilesUpdater updater = new(gameFolder, File.ReadAllText(publicKeyPath));
        ServerFilesResult result = updater.Prepare(manifestUrl, installPackage: true);

        if (result.Message.Length > 0)
            Console.WriteLine(result.Message);

        if (result.Success)
            Console.WriteLine("OK: the game may start.");

        return result.Success ? 0 : 1;
    }
}
