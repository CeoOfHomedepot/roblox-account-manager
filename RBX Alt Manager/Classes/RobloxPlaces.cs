using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RestSharp;
using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>The questions about a place that several pages ask Roblox: its name, its universe and its universe's start place.</summary>
    public static class RobloxPlaces
    {
        // Used before the account manager has made its own clients (or when it never does, as in a test).
        private static readonly Lazy<RestClient> PublicApis = new Lazy<RestClient>(() => CookieRotation.Client("https://apis.roblox.com/"));
        private static readonly Lazy<RestClient> PublicGames = new Lazy<RestClient>(() => CookieRotation.Client("https://games.roblox.com/"));
        private static readonly Lazy<RestClient> PublicEconomy = new Lazy<RestClient>(() => CookieRotation.Client("https://economy.roblox.com/"));

        /// <summary>The name of a place, or an empty string when Roblox does not say. Only a cancellation is thrown.</summary>
        public static async Task<string> GetName(long PlaceId, CancellationToken Cancel = default)
        {
            if (PlaceId <= 0) return string.Empty;

            try
            {
                RestClient Client = AccountManager.EconClient ?? PublicEconomy.Value;
                RestResponse Response = await Client.ExecuteAsync(new RestRequest($"v2/assets/{PlaceId}/details", Method.Get).AddHeader("Accept", "application/json"), Cancel);

                Cancel.ThrowIfCancellationRequested();

                if (Response.StatusCode == HttpStatusCode.OK && Response.Content != null && Response.Content.StartsWith("{"))
                    return JsonConvert.DeserializeObject<ProductInfo>(Response.Content)?.Name ?? string.Empty;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception x) { Program.Logger.Error($"Failed to look up place {PlaceId}: {x.Message}"); }

            return string.Empty;
        }

        /// <summary>The universe (game) a place belongs to, or 0 when Roblox does not say. Only a cancellation is thrown.</summary>
        public static async Task<long> GetUniverseId(long PlaceId, CancellationToken Cancel = default)
        {
            if (PlaceId <= 0) return 0;

            try
            {
                RestClient Client = AccountManager.ApisClient ?? PublicApis.Value;
                RestResponse Response = await Client.ExecuteAsync(new RestRequest($"universes/v1/places/{PlaceId}/universe"), Cancel);

                Cancel.ThrowIfCancellationRequested();

                if (Response.IsSuccessful && (Response.Content ?? string.Empty).TryParseJson(out JObject Answer))
                    return Answer?["universeId"]?.Value<long?>() ?? 0;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception x) { Program.Logger.Error($"Failed to look up the universe of place {PlaceId}: {x.Message}"); }

            return 0;
        }

        /// <summary>The start (root) place of a universe, or 0 when Roblox does not say. Only a cancellation is thrown.</summary>
        public static async Task<long> GetRootPlace(long UniverseId, CancellationToken Cancel = default)
        {
            if (UniverseId <= 0) return 0;

            try
            {
                RestClient Client = ServerList.GamesClient ?? PublicGames.Value;
                RestResponse Response = await Client.ExecuteAsync(new RestRequest($"v1/games?universeIds={UniverseId}"), Cancel);

                Cancel.ThrowIfCancellationRequested();

                if (Response.IsSuccessful && (Response.Content ?? string.Empty).TryParseJson(out JObject Answer))
                    return (Answer?["data"] as JArray)?.FirstOrDefault()?["rootPlaceId"]?.Value<long?>() ?? 0;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception x) { Program.Logger.Error($"Failed to look up the start place of universe {UniverseId}: {x.Message}"); }

            return 0;
        }
    }
}
