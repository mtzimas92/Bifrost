# patch.sip and approved DLLs (for server admins)

For servers that need `patch.sip` and Jarvis. When a player presses Play, the launcher:

1. Downloads two lists from your website and checks that you signed them.
2. If your release has a client package (Jarvis, the plugin and its screens in one zip) and the player's copy is missing or
   older, asks once, then downloads and installs it. Later versions install without asking. Files it replaces that the
   launcher did not put there are moved to `Bifrost.SetAside`.
3. Looks at every `.dll` and `.asi` in the game's `Win64` folder and its subfolders. Anything not on your list stops
   the launch, and the player is offered to move it out. Files are moved to `Bifrost.SetAside`, never deleted.
4. Checks that Jarvis is installed and that `Calligraphy.sip` and `mu_cdata.sip` are the originals.
5. Downloads `patch.sip` if it is missing or different, checks it, then replaces the old one.
6. Starts the game with `-patchpak`.

Without a client package the launcher only checks Jarvis and shows your download page.
A client package can only put files in `Data/GFx/MarvelHUD` and `Win64/Plugins`, plus `Win64/dinput8.dll`. Anything else in
the zip, such as `patch.sip` or a readme, is ignored.
If your website is down, players who are already up to date can still play.

## Set up once

1. Have a signing key (`Bifrost.PatchTool keygen <folder>`) and its public half in `Bifrost.Core/Data/PatchPublicKey.pem`.
2. Make the list of the game's own files **from a clean copy of the game**, then read it through:
   `dotnet run --project Bifrost.PatchTool -- gamelist "<clean game folder>" server-files/game-files.json`
3. Copy `server-files/publish-settings.example.json` to `server-files/publish-settings.json` and fill it in.
   `Jarvis` and `Plugins` can hold several files, so an old and a new version can both be approved during a change.
   `ClientPackage` is the client zip on your computer and `ClientPackageUrl` is where players download that same zip, for
   example from a GitHub release. Its DLLs are approved automatically, so `Jarvis` and `Plugins` can then stay empty.
4. Put the full address of `pak-manifest.json` in `DefaultPakManifestUrl` in `Bifrost.Core/Models/ServerInfo.cs`,
   then build the launcher. For any other server entry, use its **Pak Manifest URL** box.

## Each release

1. `dotnet run --project Bifrost.PatchTool -- publish server-files/publish-settings.json`
2. Upload the `upload` folder: `.sip` files first, `.json` and `.sig` files last. Never upload the private key.
3. Restart the server with the same `patch.sip`.
4. Check it: `dotnet run --project Bifrost.PatchTool -- prepare <address of pak-manifest.json> "<game folder>" Bifrost.Core/Data/PatchPublicKey.pem`

Changing Jarvis or a plugin also needs a release, or players with the new file are refused. If you use a client package, put the
new zip online first: the signed list names its exact size and hash, so an old or changed zip is refused.

## Releasing a new launcher

Launchers from 0.5.0 on look for a newer GitHub release when they start, install it and restart. Older ones need one last
manual download.

1. Raise the version in `Bifrost.Avalonia/Bifrost.Avalonia.csproj` and publish the launcher:
   `dotnet publish Bifrost.Avalonia -c Release -r win-x64 -p:PublishAot=true -p:DebugType=none -p:DebugSymbols=false -o <folder>`
2. Copy `Bifrost.Themes.zip` into that folder, then run
   `dotnet run --project Bifrost.PatchTool -- launcher <folder> <output folder> <private key file>`
   It stops if it finds a private key, a GitHub token, your Windows user name or your Git email in the files.
3. Make a GitHub release with the tag `v<version>` and attach all three files from the output folder: the zip,
   `bifrost-release.json` and `bifrost-release.json.sig`. A release without the last two is ignored by launchers.

## Your signing key

Anyone with the private key can send files to every player. Keep it off GitHub and your website, and keep a backup offline.
`Bifrost.PatchTool protectkey <private key file> <new file>` writes a copy that asks for a password. Use that copy from then on.

## Server settings

In `ConfigOverride.ini`, so players who start the game another way are refused as well:

```ini
[PlayerManager]
ValidateClientPakFiles=true
AllowedJarvisVersions=<version of the approved Jarvis>
AllowedPluginVersions=<version of the approved Tbue plugin, 1.7.0 or later>
```

## Limits

The launcher refuses changed game files, a changed Jarvis or plugin, and unknown files in `Plugins`. Other unknown DLLs and
ReShade add-ons next to the game exe only give a warning, once per file version, because graphics mods live there.

These graphics mods next to the game exe give no warning (ReShade, dgVoodoo and NVIDIA DLSS): `d3d9.dll`, `d3d9_dgvd.dll`,
`dxgi.dll`, `dlss5-feed.addon64`, `renodx-dlss5.addon64`, `ReshadeEffectShaderToggler.addon64`, `nvngx_dlss.dll` and
`nvngx_dlssnr.dll`. The server is still told their fingerprints and can ban them. The list is `KnownGraphicsMods` in
`Bifrost.Core/ServerFiles/ServerFilesUpdater.cs`.

While the game runs, the Tbue plugin (1.7.0 or later) refuses unsigned DLLs pushed in from outside the game folder, and any new
unsigned DLL after the first login. At login it reports the mods that are loaded.

Not covered: programs that only read the network traffic, a cheat placed in the game folder before login (it is reported, so it
can be banned), and changed copies of Jarvis or the plugin that send false reports.

## Banning a file

1. Search the server log for `Client mods for`. Each file is listed as `name:fingerprint`.
2. Add the fingerprint to `BannedClientFiles` in `ConfigOverride.ini` (`;` between several) and restart the server.

A fingerprint is the first 16 characters of the file's SHA-256. A changed file has a new one.

## File formats

`pak-manifest.json` has the fields of the shared pak manifest (`ManifestVersion`, `CdnHost`, `PakFiles` with `FileName`,
`Size` and `Crc32`), plus `Release` and `Sha256`. `approved-files.json` sits next to it. Each has a `.sig` file.
