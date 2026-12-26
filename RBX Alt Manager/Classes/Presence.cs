using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RestSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>Asks Roblox where users are, and whether they can be joined there. Nothing here throws when Roblox can't be asked.</summary>
    public static class Whereabouts
    {
        /// <summary>Tests replace it.</summary>
        public static RestClient Client = CookieRotation.Client("https://presence.roblox.com/");

        private static Account AnySignedIn(IEnumerable<Account> From) => From.FirstOrDefault(Each => !Each.NeedsLogin);

        /// <summary>
        /// Refreshes what is shown next to the accounts with these user ids. Roblox only answers a signed-in request,
        /// so it is asked as one of the accounts (the first signed-in one among them, or any signed-in account).
        /// </summary>
        public static async Task Refresh(long[] Ids)
        {
            Account[] Everyone = AccountManager.ListedAccounts.ToArray();
            Dictionary<long, UserWhereabouts> Seen = await Find(AnySignedIn(Everyone.Where(Each => Ids.Contains(Each.RobloxId))) ?? AnySignedIn(Everyone), Ids);

            if (Seen == null) return;

            foreach (Account Each in Everyone)
                if (Seen.Remove(Each.RobloxId, out UserWhereabouts Now)) Each.Presence = Now; // raises a change notification, which redraws the account's row
        }

        /// <summary>
        /// Where these users are, as the viewer is allowed to see it (a friend sees more than a stranger).
        /// Null when Roblox could not be asked or would not answer.
        /// </summary>
        public static async Task<Dictionary<long, UserWhereabouts>> Find(Account Viewer, params long[] Ids)
        {
            if (Ids is not { Length: > 0 } || !Tools.IsOnline()) return null;

            if (Viewer?.NeedsLogin != false) Viewer = AnySignedIn(AccountManager.ListedAccounts.ToArray());

            string Problem;

            try
            {
                RestResponse Answer = await RobloxWeb.PostJson(Viewer, Client, "v1/presence/users", new { userIds = Ids });

                if (Answer.IsSuccessful && Answer.Content.TryParseJson(out JObject Reply) && Reply?["userPresences"] is JArray Users)
                {
                    Dictionary<long, UserWhereabouts> Seen = new Dictionary<long, UserWhereabouts>(Users.Count);

                    foreach (JObject User in Users.OfType<JObject>())
                    {
                        UserWhereabouts Now = User.ToObject<UserWhereabouts>();

                        Seen[Now.UserId] = Now;
                    }

                    return Seen;
                }

                Problem = $"{(int)Answer.StatusCode} {Answer.StatusDescription} {Answer.ErrorMessage}";
            }
            catch (Exception x) { Problem = x.Message; }

            Program.Logger.Error($"Failed to get presence: {Problem}");

            return null;
        }

        /// <summary>The same for one user.</summary>
        public static async Task<UserWhereabouts> FindOne(long Id, Account Viewer) => (await Find(Viewer, Id))?.GetValueOrDefault(Id);

        /// <summary>
        /// Whether the viewer can follow this user into their game right now, and Roblox's reason when not.
        /// Asks Roblox's join service the same question a real follow asks, so it is right even when the user's
        /// privacy settings hide their game from presence (presence only shows it to friends, and only if allowed).
        /// Joinable is null when the join service could not be asked; the presence check is then all there is.
        /// </summary>
        public static async Task<(bool? Joinable, string Reason)> CanFollow(long UserId, Account Viewer)
        {
            if (await AskToJoin(Viewer, "v1/play-with-user", new { userIdToFollow = UserId }) is (bool, string) Answer) return Answer;

            if (await FindOne(UserId, Viewer) is { Doing: UserActivity.InGame }) return (null, null);

            return (null, "Roblox doesn't show this user in a game. They may be offline, or their privacy settings may hide which game they're in.");
        }

        /// <summary>Whether the account can join this public server right now (it may have shut down, or be full), or null when Roblox could not be asked.</summary>
        public static async Task<bool?> CanJoinServer(long PlaceId, string JobId, Account Viewer) =>
            (await AskToJoin(Viewer, "v1/join-game-instance", new { gameId = JobId, placeId = PlaceId }))?.Joinable;

        // What a real join asks Roblox's join service, without starting Roblox. Null when it could not be asked.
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

    /// <summary>Where a user is. What the viewer may not see is left out or null in Roblox's answer, and stays empty here.</summary>
    [JsonObject(ItemNullValueHandling = NullValueHandling.Ignore)]
    public class UserWhereabouts
    {
        [JsonProperty("userId")] public long UserId { get; set; }
        [JsonProperty("userPresenceType")] public UserActivity Doing { get; set; }
        [JsonProperty("placeId")] public long? PlaceId { get; set; }
        [JsonProperty("rootPlaceId")] public long? StartPlace { get; set; }
        [JsonProperty("gameId")] public string JobId { get; set; }
    }

    /// <summary>The numbers are Roblox's.</summary>
    public enum UserActivity { Offline, Online, InGame, InStudio }
}
