using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// The Roblox release channel this PC's Roblox is on. Roblox puts some accounts on test channels, each with its own
    /// Roblox version; signing in or launching one from the Roblox site or app installs that channel's version and
    /// records the channel under HKCU\Software\ROBLOX Corporation\Environments\RobloxPlayer\Channel. Launches here
    /// always said the normal channel (an empty "channel:"), so the next one made Roblox reinstall the normal version,
    /// and the one after that from the site swapped it back: an "update" with no new Roblox out. Launching on the
    /// channel Roblox recorded keeps the version that is installed. A real new version for that channel still installs.
    /// A channel Roblox no longer serves (retired, or private without the account's token) is left out, so a stale
    /// value can't keep launches on a channel that has no version.
    /// </summary>
    public static class RobloxChannel
    {
        private const string KeyPath = @"Software\ROBLOX Corporation\Environments\RobloxPlayer\Channel";
        private const string ValueName = "www.roblox.com";

        /// <summary>
        /// The recorded channel, or an empty string for the normal one (also when nothing is recorded, or it can't be
        /// read). It goes into the launch link, so anything but letters, digits, '-' and '_' is ignored.
        /// </summary>
        public static string Installed()
        {
            string Channel;

            try
            {
                using RegistryKey Key = Registry.CurrentUser.OpenSubKey(KeyPath);
                Channel = (Key?.GetValue(ValueName) as string)?.Trim();
            }
            catch (Exception x)
            {
                Program.Logger.Warn($"Could not read which Roblox channel is installed: {x.Message}");
                return string.Empty;
            }

            if (string.IsNullOrEmpty(Channel)
                || Channel.Equals("production", StringComparison.OrdinalIgnoreCase)
                || Channel.Equals("live", StringComparison.OrdinalIgnoreCase))
                return string.Empty;

            if (Channel.Length > 64 || !Channel.All(c => (c < 128 && char.IsLetterOrDigit(c)) || c == '-' || c == '_'))
            {
                Program.Logger.Warn("Roblox's recorded channel has unexpected characters; launching on the normal channel");
                return string.Empty;
            }

            return Channel;
        }

        /// <summary><see cref="Installed"/>, or an empty string when Roblox doesn't serve a version for it.</summary>
        public static async Task<string> ForLaunchAsync()
        {
            string Channel = Installed();

            if (Channel.Length == 0 || await IsServedAsync(Channel)) return Channel;

            Program.Logger.Warn($"Roblox has no version for its recorded \"{Channel}\" channel any more; launching on the normal channel");

            return string.Empty;
        }

        /// <summary>The newest Roblox for this PC's channel, or null when Roblox can't be asked.</summary>
        public static async Task<Version> LatestAsync()
        {
            try
            {
                string Channel = await ForLaunchAsync();
                string Json = await Http.GetStringAsync("https://clientsettingscdn.roblox.com/v2/client-version/WindowsPlayer" + (Channel.Length == 0 ? string.Empty : "/channel/" + Uri.EscapeDataString(Channel)));

                return RobloxVersions.ReadLatest(Json);
            }
            catch (Exception x) when (x is HttpRequestException || x is TaskCanceledException)
            {
                Program.Logger.Warn($"Could not ask Roblox for its newest version: {x.Message}");
                return null;
            }
        }

        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        private static readonly Dictionary<string, (bool Served, DateTime At)> Checked = new Dictionary<string, (bool, DateTime)>(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan CheckAgainAfter = TimeSpan.FromMinutes(30);

        /// <summary>
        /// Whether Roblox gives out a version for the channel, the way Roblox itself looks it up. Only a refusal
        /// (401, 403, 404) counts as no: when Roblox can't be reached the launch can't check either, so it keeps the channel.
        /// </summary>
        private static async Task<bool> IsServedAsync(string Channel)
        {
            lock (Checked)
                if (Checked.TryGetValue(Channel, out var Known) && DateTime.UtcNow - Known.At < CheckAgainAfter) return Known.Served;

            bool Served;

            try
            {
                using HttpResponseMessage Response = await Http.GetAsync($"https://clientsettingscdn.roblox.com/v2/client-version/WindowsPlayer/channel/{Uri.EscapeDataString(Channel)}");

                Served = Response.StatusCode != HttpStatusCode.Unauthorized && Response.StatusCode != HttpStatusCode.Forbidden && Response.StatusCode != HttpStatusCode.NotFound;
            }
            catch (Exception x)
            {
                Program.Logger.Warn($"Could not ask Roblox about the \"{Channel}\" channel ({x.Message}); launching on it anyway");
                return true; // not remembered: asked again next launch
            }

            lock (Checked) Checked[Channel] = (Served, DateTime.UtcNow);

            return Served;
        }
    }
}
