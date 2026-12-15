#pragma warning disable CS8632
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RestSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    public static class Presence
    {
        public static RestClient PresenceClient = new RestClient("https://presence.roblox.com/");

        /// <summary>
        /// Refreshes the presence shown next to the accounts with these user ids. Roblox only answers a signed-in request,
        /// so it is asked as one of the accounts (the first signed-in one among them, or any signed-in account).
        /// </summary>
        public static async Task UpdatePresence(params long[] UserIds)
        {
            Account[] Accounts = AccountManager.AccountsList.ToArray();
            Account Viewer = Accounts.FirstOrDefault(acc => !acc.NeedsLogin && UserIds.Contains(acc.UserID)) ?? Accounts.FirstOrDefault(acc => !acc.NeedsLogin);

            if (await GetPresence(Viewer, UserIds) is Dictionary<long, UserPresence> Found)
                foreach (UserPresence Presence in Found.Values)
                    if (Accounts.FirstOrDefault(acc => acc.UserID == Presence.userId) is Account account)
                        account.Presence = Presence; // raises a change notification, which redraws the account's row
        }

        /// <summary>
        /// Where these users are, as the viewer is allowed to see it (a friend sees more than a stranger).
        /// Returns null when Roblox could not be asked or would not answer; it never throws.
        /// </summary>
        public static async Task<Dictionary<long, UserPresence>> GetPresence(Account Viewer, params long[] UserIds)
        {
            if (UserIds == null || UserIds.Length == 0 || !Utilities.IsConnectedToInternet()) return null;

            if (Viewer == null || Viewer.NeedsLogin)
                Viewer = AccountManager.AccountsList.ToArray().FirstOrDefault(acc => !acc.NeedsLogin);

            try
            {
                RestResponse Response = await RobloxWeb.PostJson(Viewer, PresenceClient, "v1/presence/users", new { userIds = UserIds });

                if (Response.IsSuccessful && JsonConvert.DeserializeObject(Response.Content) is JObject Data && Data.ContainsKey("userPresences"))
                {
                    var Dict = new Dictionary<long, UserPresence>();

                    foreach (var Presence in Data["userPresences"].ToObject<List<UserPresence>>())
                        Dict[Presence.userId] = Presence;

                    return Dict;
                }

                Program.Logger.Error($"Failed to get presence: {(int)Response.StatusCode} {Response.StatusDescription} {Response.ErrorMessage}");
            }
            catch (Exception x) { Program.Logger.Error($"Failed to get presence: {x.Message}"); }

            return null;
        }

        public static async Task<UserPresence> GetPresenceSingular(long UserId, Account Viewer = null) => ((await GetPresence(Viewer, UserId)) is Dictionary<long, UserPresence> Dict && Dict.ContainsKey(UserId)) ? Dict[UserId] : null;
    }

    public class UserPresence
    {
        public UserPresenceType userPresenceType { get; set; }
        public string lastLocation { get; set; }
        public long? placeId { get; set; }
        public long? rootPlaceId { get; set; }
        public string? gameId { get; set; }
        public long? universeId { get; set; }
        public long userId { get; set; }
        public DateTime lastOnline { get; set; }
    }

    public enum UserPresenceType
    {
        Offline,
        Online,
        InGame,
        InStudio
    }
}