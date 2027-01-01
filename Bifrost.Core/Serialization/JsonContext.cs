using Bifrost.Core.Models;
using Bifrost.Core.Patching;
using Bifrost.Core.SelfUpdate;
using Bifrost.Core.ServerFiles;
using System.Text.Json.Serialization;

namespace Bifrost.Core.Serialization
{
    /// <summary>
    /// <see cref="JsonSerializerContext"/> implementation for AOT publish compatibility.
    /// </summary>
    [JsonSerializable(typeof(List<ServerInfo>))]
    [JsonSerializable(typeof(LaunchConfig))]
    [JsonSerializable(typeof(GuiConfig))]
    [JsonSerializable(typeof(PatchManifest))]
    [JsonSerializable(typeof(PatchState))]
    [JsonSerializable(typeof(PakManifest))]
    [JsonSerializable(typeof(ApprovedFileList))]
    [JsonSerializable(typeof(ClientPackageState))]
    [JsonSerializable(typeof(LauncherRelease))]
    [JsonSourceGenerationOptions(WriteIndented = true)]
    public partial class JsonContext : JsonSerializerContext
    {
    }
}
