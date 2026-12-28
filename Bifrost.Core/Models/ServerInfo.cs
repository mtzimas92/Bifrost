using System.Text.Json.Serialization;

namespace Bifrost.Core.Models
{
    public class ServerInfo
    {
        public string Name { get; set; } = "Project T.A.H.I.T.I.";
        public string SiteConfigUrl { get; set; } = "mhtahiti.com/SiteConfig.xml";
        public string NewsFeedUrl { get; set; } = string.Empty;
        public string PatchUrl { get; set; } = string.Empty;    // empty: this server has no game patches

        // The patch address for the default server. Admins fill this in before releasing the launcher,
        // so players who already have that server saved get updates without editing anything.
        public const string DefaultServerPatchUrl = "";

        // Address of the server's pak-manifest.json. Empty: this server does not use patch.sip or the DLL check.
        public string PakManifestUrl { get; set; } = string.Empty;

        // The same, for the default server. Admins fill this in before releasing the launcher.
        public const string DefaultPakManifestUrl = "https://mhtahiti.com/gamefiles/pak-manifest.json";

        [JsonIgnore]
        public bool UsesServerFiles { get => EffectivePakManifestUrl().Length > 0; }

        public ServerInfo() { }

        public string EffectivePakManifestUrl()
        {
            if (string.IsNullOrWhiteSpace(PakManifestUrl) == false)
                return PakManifestUrl.Trim();

            return IsDefaultServer() ? DefaultPakManifestUrl : string.Empty;
        }


        public string EffectivePatchUrl()
        {
            if (string.IsNullOrWhiteSpace(PatchUrl) == false)
                return PatchUrl;

            return IsDefaultServer() ? DefaultServerPatchUrl : string.Empty;
        }

        private bool IsDefaultServer()
        {
            return string.Equals(SiteConfigUrl, new ServerInfo().SiteConfigUrl, StringComparison.OrdinalIgnoreCase);
        }
    }
}
