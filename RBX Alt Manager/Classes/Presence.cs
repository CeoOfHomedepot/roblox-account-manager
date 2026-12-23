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
        public static RestClient PresenceClient = CookieRotation.Client("https://presence.roblox.com/");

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

        /// <summary>
        /// Whether the viewer can follow this user into their game right now, and Roblox's reason when not.
        /// Asks Roblox's join service the same question a real follow asks, so it is right even when the user's
        /// privacy settings hide their game from presence (presence only shows it to friends, and only if allowed).
        /// Joinable is null when the join service could not be asked; the presence check is then all there is.
        /// </summary>
        public static async Task<(bool? Joinable, string Reason)> CanFollow(long UserId, Account Viewer)
        {
            if (await AskToJoin(Viewer, "v1/play-with-user", new { userIdToFollow = UserId }) is (bool, string) Answer) return Answer;

            if (await GetPresenceSingular(UserId, Viewer) is UserPresence Seen && Seen.userPresenceType == UserPresenceType.InGame)
                return (null, null);

            return (null, "Roblox doesn't show this user in a game. They may be offline, or their privacy settings may hide which game they're in.");
        }

        /// <summary>Whether the account can join this public server right now (it may have shut down, or be full), or null when Roblox could not be asked.</summary>
        public static async Task<bool?> CanJoinServer(long PlaceId, string JobId, Account Viewer) =>
            (await AskToJoin(Viewer, "v1/join-game-instance", new { gameId = JobId, placeId = PlaceId }))?.Joinable;

        // What a real join asks Roblox's join service, without starting Roblox. Null when it could not be asked; it never throws.
        private static async Task<(bool Joinable, string Reason)?> AskToJoin(Account Viewer, string Path, object Body)
        {
            if (Viewer != null && !Viewer.NeedsLogin)
                try
                {
                    RestResponse Response = await RobloxWeb.PostJson(Viewer, AccountManager.GameJoinClient, Path, Body);

                    if (Response.IsSuccessful && JsonConvert.DeserializeObject(Response.Content) is JObject Join && Join["status"]?.Type == JTokenType.Integer)
                    {
                        int Status = Join["status"].Value<int>();

                        // 0 and 1: Roblox is still getting a server ready, 2: ready to join. Anything else is a refusal.
                        if (Status <= 2 || Join["joinScript"] is JObject) return (true, null);

                        string Message = Join["message"]?.Type == JTokenType.String ? Join["message"].Value<string>() : null;

                        return (false, string.IsNullOrWhiteSpace(Message) ? $"Roblox refused the join (status {Status})." : Message.Trim());
                    }

                    Program.Logger.Error($"Failed to ask {Path}: {(int)Response.StatusCode} {Response.StatusDescription} {Response.ErrorMessage}");
                }
                catch (Exception x) { Program.Logger.Error($"Failed to ask {Path}: {x.Message}"); }

            return null;
        }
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