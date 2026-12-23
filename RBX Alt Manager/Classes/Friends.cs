using Newtonsoft.Json.Linq;
using RestSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>A friend of an account who is on Roblox right now.</summary>
    public sealed class OnlineFriend
    {
        public long UserId;
        public string Username = string.Empty, DisplayName = string.Empty;
        public UserPresenceType Presence;

        /// <summary>The game's name, when the friend lets this account see it.</summary>
        public string Location = string.Empty;

        public long PlaceId;
        public string JobId = string.Empty;

        public bool InGame => Presence == UserPresenceType.InGame;

        /// <summary>Roblox said which server the friend is in, so any account can be sent straight to it.</summary>
        public bool ServerKnown => PlaceId > 0 && !string.IsNullOrEmpty(JobId);

        public string Title => string.IsNullOrEmpty(DisplayName) || DisplayName == Username ? Username : $"{DisplayName} (@{Username})";

        public string StatusText
        {
            get
            {
                switch (Presence)
                {
                    case UserPresenceType.InGame: return string.IsNullOrEmpty(Location) ? "In a game" : $"Playing {Location}";
                    case UserPresenceType.InStudio: return string.IsNullOrEmpty(Location) ? "In Studio" : $"In Studio  ·  {Location}";
                    default: return "Online";
                }
            }
        }
    }

    /// <summary>Looks up which of an account's friends are online, and where.</summary>
    public static class Friends
    {
        /// <summary>
        /// The account's online friends, those in a game first. Problem is set instead when Roblox would not say.
        /// Roblox only tells a signed-in account where its friends are, so every request is made as that account.
        /// </summary>
        public static async Task<(List<OnlineFriend> Friends, string Problem)> GetOnline(Account Viewer, CancellationToken Cancel = default)
        {
            if (Viewer == null || Viewer.NeedsLogin) return (null, Account.NeedsLoginMessage);

            Dictionary<long, OnlineFriend> Found = new Dictionary<long, OnlineFriend>();

            // The quick way first: one request for the friends who are online.
            RestResponse Online = await AccountManager.FriendsClient.ExecuteAsync(Viewer.MakeRequest($"v1/users/{Viewer.UserID}/friends/online"), Cancel);

            Cancel.ThrowIfCancellationRequested();

            if (Online.StatusCode == HttpStatusCode.Unauthorized) return (null, $"{AccountManager.DisplayName(Viewer)}'s session has expired. Sign in to it again (right-click it and choose Sign In).");

            List<long> ToCheck = new List<long>();

            if (Online.StatusCode == HttpStatusCode.OK && Parse(Online.Content)?["data"] is JArray Listed)
            {
                foreach (JObject Entry in Listed.OfType<JObject>())
                {
                    OnlineFriend Friend = new OnlineFriend { UserId = Long(Entry, "id"), Username = Text(Entry, "name"), DisplayName = Text(Entry, "displayName"), Presence = UserPresenceType.Online };

                    if (Friend.UserId <= 0) continue;

                    if (Entry.GetValue("userPresence", StringComparison.OrdinalIgnoreCase) is JObject Where) Fill(Friend, Where);

                    Found[Friend.UserId] = Friend;
                    ToCheck.Add(Friend.UserId);
                }
            }
            else
            {
                // Otherwise: every friend, then ask who of them is online.
                RestResponse Everyone = await AccountManager.FriendsClient.ExecuteAsync(Viewer.MakeRequest($"v1/users/{Viewer.UserID}/friends"), Cancel);

                Cancel.ThrowIfCancellationRequested();

                if (Everyone.StatusCode != HttpStatusCode.OK || !(Parse(Everyone.Content)?["data"] is JArray Friended))
                    return (null, Everyone.StatusCode == 0 ? $"Roblox could not be reached: {Everyone.ErrorMessage}" : $"Roblox would not list the friends ({(int)Everyone.StatusCode} {Everyone.StatusDescription}).");

                foreach (JObject Entry in Friended.OfType<JObject>())
                {
                    long UserId = Long(Entry, "id");

                    if (UserId <= 0 || Found.ContainsKey(UserId)) continue;

                    Found[UserId] = new OnlineFriend { UserId = UserId, Username = Text(Entry, "name"), DisplayName = Text(Entry, "displayName") };
                    ToCheck.Add(UserId);
                }
            }

            // Where each of them is, as this account is allowed to see it.
            for (int Start = 0; Start < ToCheck.Count; Start += 50)
            {
                RestResponse Where = await RobloxWeb.PostJson(Viewer, Presence.PresenceClient, "v1/presence/users", new { userIds = ToCheck.Skip(Start).Take(50).ToArray() }, Cancel);

                if (Where.StatusCode != HttpStatusCode.OK || !(Parse(Where.Content)?["userPresences"] is JArray Presences)) continue;

                foreach (JObject Entry in Presences.OfType<JObject>())
                    if (Found.TryGetValue(Long(Entry, "userId"), out OnlineFriend Friend))
                        Fill(Friend, Entry);
            }

            List<OnlineFriend> Result = Found.Values.Where(Friend => Friend.Presence != UserPresenceType.Offline).ToList();

            await FillNames(Result.Where(Friend => string.IsNullOrEmpty(Friend.Username)).ToList(), Cancel);

            foreach (OnlineFriend Friend in Result)
                if (string.IsNullOrEmpty(Friend.Username)) Friend.Username = Friend.UserId.ToString();

            return (Result.OrderBy(Friend => Friend.InGame ? 0 : Friend.Presence == UserPresenceType.Online ? 1 : 2).ThenBy(Friend => Friend.Title, StringComparer.CurrentCultureIgnoreCase).ToList(), null);
        }

        // Roblox's friend lists no longer always carry the names, so they are asked for separately.
        private static async Task FillNames(List<OnlineFriend> Nameless, CancellationToken Cancel)
        {
            for (int Start = 0; Start < Nameless.Count; Start += 100)
            {
                List<OnlineFriend> Chunk = Nameless.Skip(Start).Take(100).ToList();
                RestResponse Response = await RobloxWeb.PostJson(null, AccountManager.UsersClient, "v1/users", new { userIds = Chunk.Select(Friend => Friend.UserId).ToArray(), excludeBannedUsers = false }, Cancel);

                if (Response.StatusCode != HttpStatusCode.OK || !(Parse(Response.Content)?["data"] is JArray Users)) continue;

                foreach (JObject Entry in Users.OfType<JObject>())
                {
                    long UserId = Long(Entry, "id");

                    foreach (OnlineFriend Friend in Chunk.Where(Each => Each.UserId == UserId))
                    {
                        Friend.Username = Text(Entry, "name");
                        Friend.DisplayName = Text(Entry, "displayName");
                    }
                }
            }
        }

        /// <summary>The username behind a user id, or null when Roblox does not know it.</summary>
        public static async Task<string> GetUsername(long UserId, CancellationToken Cancel = default)
        {
            RestResponse Response = await AccountManager.UsersClient.ExecuteAsync(new RestRequest($"v1/users/{UserId}"), Cancel);

            return Response.StatusCode == HttpStatusCode.OK ? Parse(Response.Content)?["name"]?.Value<string>() : null;
        }

        // Presence comes in two spellings: the presence service's own, and the one inside a friends list.
        private static void Fill(OnlineFriend Friend, JObject Where)
        {
            JToken Kind = Where.GetValue("userPresenceType", StringComparison.OrdinalIgnoreCase);

            if (Kind != null && Kind.Type == JTokenType.Integer)
            {
                int Number = Kind.Value<int>();

                Friend.Presence = Number >= 0 && Number <= 3 ? (UserPresenceType)Number : UserPresenceType.Offline;
            }
            else if (Kind != null && Enum.TryParse(Kind.Value<string>(), true, out UserPresenceType Named) && Enum.IsDefined(typeof(UserPresenceType), Named))
                Friend.Presence = Named;

            Friend.Location = Text(Where, "lastLocation");
            Friend.PlaceId = Long(Where, "rootPlaceId") > 0 && Long(Where, "placeId") <= 0 ? Long(Where, "rootPlaceId") : Long(Where, "placeId");

            string JobId = Text(Where, "gameId");

            if (JobId.Length == 0) JobId = Text(Where, "gameInstanceId");

            Friend.JobId = Guid.TryParse(JobId, out _) ? JobId : string.Empty;

            if (Friend.Location == "Website") Friend.Location = string.Empty;
        }

        private static JObject Parse(string Json)
        {
            if (string.IsNullOrEmpty(Json)) return null;

            try { return JObject.Parse(Json); }
            catch (Newtonsoft.Json.JsonException) { return null; }
        }

        private static long Long(JObject From, string Name)
        {
            JToken Value = From.GetValue(Name, StringComparison.OrdinalIgnoreCase);

            return Value != null && (Value.Type == JTokenType.Integer || (Value.Type == JTokenType.String && long.TryParse(Value.Value<string>(), out _))) ? Value.Value<long>() : 0;
        }

        private static string Text(JObject From, string Name)
        {
            JToken Value = From.GetValue(Name, StringComparison.OrdinalIgnoreCase);

            return Value != null && Value.Type == JTokenType.String ? Value.Value<string>() ?? string.Empty : string.Empty;
        }
    }
}
