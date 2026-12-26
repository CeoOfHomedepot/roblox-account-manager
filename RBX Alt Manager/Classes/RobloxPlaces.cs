using Newtonsoft.Json.Linq;
using RestSharp;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>The questions about a place that several pages ask Roblox: its name, its universe and its universe's start place.</summary>
    public static class RobloxPlaces
    {
        // Used before the account manager has made its own clients (or when it never does, as in a test).
        private static readonly Lazy<RestClient> PublicApis = Public("apis"), PublicGames = Public("games"), PublicEconomy = Public("economy");

        private static Lazy<RestClient> Public(string Site) => new Lazy<RestClient>(() => CookieRotation.Client($"https://{Site}.roblox.com/"));

        /// <summary>The name of a place, or an empty string when Roblox does not say. Only a cancellation is thrown.</summary>
        public static async Task<string> GetName(long PlaceId, CancellationToken Cancel = default) =>
            PlaceId <= 0 ? string.Empty : await Ask(AccountManager.EconClient ?? PublicEconomy.Value, $"v2/assets/{PlaceId}/details", $"place {PlaceId}", Answer => (string)Answer["Name"], Cancel) ?? string.Empty;

        /// <summary>The universe (game) a place belongs to, or 0 when Roblox does not say. Only a cancellation is thrown.</summary>
        public static async Task<long> GetUniverseId(long PlaceId, CancellationToken Cancel = default) =>
            PlaceId <= 0 ? 0 : await Ask(AccountManager.ApisClient ?? PublicApis.Value, $"universes/v1/places/{PlaceId}/universe", $"the universe of place {PlaceId}", Answer => (long?)Answer["universeId"], Cancel) ?? 0;

        /// <summary>The start (root) place of a universe, or 0 when Roblox does not say. Only a cancellation is thrown.</summary>
        public static async Task<long> GetRootPlace(long UniverseId, CancellationToken Cancel = default) =>
            UniverseId <= 0 ? 0 : await Ask(ServerList.GamesClient ?? PublicGames.Value, $"v1/games?universeIds={UniverseId}", $"the start place of universe {UniverseId}", Answer => (long?)(Answer["data"] as JArray)?.FirstOrDefault()?["rootPlaceId"], Cancel) ?? 0;

        /// <summary>One question. Read takes the answer out of what Roblox sent; without one, or when it can't be read, this gives default.</summary>
        private static async Task<T> Ask<T>(RestClient Site, string Path, string About, Func<JObject, T> Read, CancellationToken Cancel)
        {
            try
            {
                RestResponse Reply = await Site.ExecuteAsync(new RestRequest(Path).AddHeader("Accept", "application/json"), Cancel);

                Cancel.ThrowIfCancellationRequested();

                return Reply.IsSuccessful && Reply.Content.TryParseJson(out JObject Answer) && Answer != null ? Read(Answer) : default;
            }
            catch (Exception x) when (x is not OperationCanceledException)
            {
                Program.Logger.Error($"Failed to look up {About}: {x.Message}");

                return default;
            }
        }
    }
}
