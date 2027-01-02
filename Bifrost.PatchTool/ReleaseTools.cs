using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bifrost.Core.Models;
using Bifrost.Core.SelfUpdate;
using Bifrost.Core.Serialization;
using Bifrost.Core.ServerFiles;

/// <summary>
/// The signing key, with or without a password.
/// </summary>
public static class SigningKey
{
    public static ECDsa Load(string path)
    {
        string pem = File.ReadAllText(path);
        ECDsa key = ECDsa.Create();

        if (pem.Contains("ENCRYPTED"))
            key.ImportFromEncryptedPem(pem, ReadPassword("Password of the signing key: "));
        else
            key.ImportFromPem(pem);

        return key;
    }

    /// <summary>
    /// Writes a copy of the key that needs a password. The original is not touched.
    /// </summary>
    public static int Protect(string path, string outputPath)
    {
        if (File.Exists(outputPath))
            throw new IOException($"{outputPath} already exists. Nothing was changed.");

        using ECDsa key = Load(path);
        string password = ReadPassword("New password (at least 12 characters): ");
        if (password.Length < 12)
            throw new InvalidDataException("That password is too short. Nothing was written.");
        if (ReadPassword("The same password again: ") != password)
            throw new InvalidDataException("The passwords are different. Nothing was written.");

        string pem = key.ExportEncryptedPkcs8PrivateKeyPem(password, new(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600_000));
        File.WriteAllText(outputPath, pem);

        Console.WriteLine($"Written: {outputPath}");
        Console.WriteLine("Put its path in the publish settings and try a release. After that, move the old file to an offline backup and delete it here.");
        Console.WriteLine("The password cannot be recovered.");
        return 0;
    }

    private static string ReadPassword(string prompt)
    {
        if (Console.IsInputRedirected)
            throw new InvalidOperationException("The key has a password. Run this in a terminal window so you can type it.");

        Console.Write(prompt);
        StringBuilder password = new();
        while (true)
        {
            ConsoleKeyInfo pressed = Console.ReadKey(true);
            if (pressed.Key == ConsoleKey.Enter)
                break;

            if (pressed.Key == ConsoleKey.Backspace && password.Length > 0)
                password.Length--;
            else if (char.IsControl(pressed.KeyChar) == false)
                password.Append(pressed.KeyChar);
        }

        Console.WriteLine();
        return password.ToString();
    }
}

/// <summary>
/// Looks for personal data and secrets in files that are about to be published.
/// </summary>
public static class LeakCheck
{
    private static readonly string[] ForbiddenExtensions = [".log", ".pdb", ".pem", ".db", ".old", ".bak"];

    public static void Require(string name, byte[] data)
    {
        List<string> found = Find(name, data);
        if (found.Count > 0)
            throw new InvalidDataException("Not published, because these files hold something private:\n  " + string.Join("\n  ", found));
    }

    public static List<string> Find(string name, byte[] data)
    {
        List<string> found = new();

        if (ForbiddenExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase))
            found.Add($"{name}: this type of file does not belong in a release");

        // One character per byte, so text inside programs is found too. Without the zeros, Windows text is as well.
        string text = Encoding.Latin1.GetString(data);
        string wide = text.Replace("\0", string.Empty);
        foreach ((string what, Regex pattern) in Patterns.Value)
        {
            if (pattern.IsMatch(text) || pattern.IsMatch(wide))
                found.Add($"{name}: {what}");
        }

        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using ZipArchive zip = new(new MemoryStream(data));
            foreach (ZipArchiveEntry entry in zip.Entries.Where(e => e.Length > 0))
            {
                using MemoryStream content = new();
                using (Stream stream = entry.Open())
                    stream.CopyTo(content);
                found.AddRange(Find($"{name}/{entry.FullName}", content.ToArray()));
            }
        }

        return found;
    }

    private static readonly Lazy<List<(string, Regex)>> Patterns = new(() =>
    {
        List<(string, Regex)> patterns = new()
        {
            ("a private key", new(@"-----BEGIN [A-Z ]*PRIVATE KEY-----\s*[A-Za-z0-9+/]{20}")),
            ("a GitHub token", new(@"gh[pousr]_[A-Za-z0-9]{36}|github_pat_[A-Za-z0-9_]{50}")),
            ("your user folder", new(@"[\\/]Users[\\/]" + Regex.Escape(Environment.UserName) + @"(?![A-Za-z0-9])", RegexOptions.IgnoreCase)),
        };

        if (Environment.UserName.Length >= 4)
            patterns.Add(("your Windows user name", new($"(?<![A-Za-z0-9]){Regex.Escape(Environment.UserName)}(?![A-Za-z0-9])", RegexOptions.IgnoreCase)));

        string email = GitEmail();
        if (email.Contains('@'))
            patterns.Add(("your email address", new(Regex.Escape(email), RegexOptions.IgnoreCase)));

        return patterns;
    });

    private static string GitEmail()
    {
        try
        {
            using Process git = Process.Start(new ProcessStartInfo("git", "config user.email") { RedirectStandardOutput = true, UseShellExecute = false });
            return git.StandardOutput.ReadToEnd().Trim();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return string.Empty;
        }
    }
}

/// <summary>
/// Turns a published launcher folder into the files of a GitHub release.
/// </summary>
public static class LauncherPublisher
{
    public static int Publish(string programFolder, string outputFolder, string privateKeyPath)
    {
        string executable = Path.Combine(programFolder, LauncherUpdater.ExecutableName);
        FileVersionInfo info = FileVersionInfo.GetVersionInfo(executable);
        string version = $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}";

        // Only program files and themes are taken. Settings in the folder may hold somebody's login.
        List<(string Name, byte[] Data)> files = Directory.GetFiles(programFolder)
            .Where(path => LauncherUpdater.ProgramFileRegex().IsMatch(Path.GetFileName(path)) || Path.GetFileName(path) == "Bifrost.Themes.zip")
            .Select(path => (Path.GetFileName(path), File.ReadAllBytes(path))).ToList();
        files.Add(("Bifrost.ServerList.json", JsonSerializer.SerializeToUtf8Bytes([new ServerInfo() { PakManifestUrl = ServerInfo.DefaultPakManifestUrl }], JsonContext.Default.ListServerInfo)));

        foreach ((string name, byte[] data) in files)
            LeakCheck.Require(name, data);

        string zipName = $"Tahiti-Bifrost-{version}.zip";
        string zipPath = Path.Combine(outputFolder, zipName);
        Directory.CreateDirectory(outputFolder);
        using (ZipArchive zip = new(File.Create(zipPath), ZipArchiveMode.Create))
        {
            foreach ((string name, byte[] data) in files)
            {
                using Stream stream = zip.CreateEntry(name, CompressionLevel.SmallestSize).Open();
                stream.Write(data);
            }
        }

        LauncherRelease release = new()
        {
            LauncherReleaseFormat = LauncherRelease.CurrentFormat,
            Version = version,
            FileName = zipName,
            Size = new FileInfo(zipPath).Length,
            Sha256 = ServerFilesUpdater.HashFile(zipPath),
        };

        byte[] description = JsonSerializer.SerializeToUtf8Bytes(release, JsonContext.Default.LauncherRelease);
        using ECDsa key = SigningKey.Load(privateKeyPath);
        File.WriteAllBytes(Path.Combine(outputFolder, LauncherUpdater.ReleaseFileName), description);
        File.WriteAllBytes(Path.Combine(outputFolder, LauncherUpdater.ReleaseFileName + ServerFilesUpdater.SignatureSuffix), key.SignData(description, HashAlgorithmName.SHA256));

        Console.WriteLine($"Bifrost {version} written to {outputFolder}. No private data was found in it.");
        Console.WriteLine($"On GitHub, make release v{version} and attach all three files: {zipName}, {LauncherUpdater.ReleaseFileName} and {LauncherUpdater.ReleaseFileName}.sig");
        Console.WriteLine("Launchers update to it as soon as it is published as the latest release.");
        return 0;
    }
}
