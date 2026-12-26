using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RestSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Lookups that often come many at once (a list of pictures, every recent game at start-up). Those made at about the same
    /// moment go to Roblox as one request, because it soon refuses a separate one for each.
    /// </summary>
    internal static class GroupedLookups
    {
        /// <summary>
        /// Collects questions for a moment and sends them together. A group is closed under the lock before it is sent, so nothing
        /// can be added to one that is on its way, and each question only waits for the group it is in.
        /// </summary>
        private sealed class Gatherer<TAsk, TAnswer>
        {
            private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(50);

            private readonly int Most;
            private readonly Func<TAsk[], Task<Dictionary<TAsk, TAnswer>>> Send;
            private readonly object Joining = new object();
            private Dictionary<TAsk, TaskCompletionSource<TAnswer>> Open; // the group that can still be joined, if any

            /// <param name="Most">How many questions Roblox takes in one request.</param>
            /// <param name="Send">Asks Roblox. Questions without an answer are left out; an error goes to everyone in the group.</param>
            public Gatherer(int Most, Func<TAsk[], Task<Dictionary<TAsk, TAnswer>>> Send)
            {
                this.Most = Most;
                this.Send = Send;
            }

            /// <summary>The answer, or default when Roblox gave none.</summary>
            public Task<TAnswer> Ask(TAsk Question)
            {
                lock (Joining)
                {
                    if (Open == null)
                    {
                        Dictionary<TAsk, TaskCompletionSource<TAnswer>> Group = Open = new Dictionary<TAsk, TaskCompletionSource<TAnswer>>();

                        _ = Task.Run(() => SendSoon(Group));
                    }

                    if (Open.TryGetValue(Question, out TaskCompletionSource<TAnswer> Waiting)) return Waiting.Task; // asked twice, sent once

                    Open.Add(Question, Waiting = new TaskCompletionSource<TAnswer>(TaskCreationOptions.RunContinuationsAsynchronously));

                    if (Open.Count >= Most) Open = null; // full: the next question starts a new group

                    return Waiting.Task;
                }
            }

            private async Task SendSoon(Dictionary<TAsk, TaskCompletionSource<TAnswer>> Group)
            {
                await Task.Delay(Window).ConfigureAwait(false);

                lock (Joining)
                    if (Open == Group) Open = null;

                // Nobody adds to the group any more, so it is read without the lock. Whatever happens, everyone in it gets an answer.
                try
                {
                    Dictionary<TAsk, TAnswer> Answers = await Send(Group.Keys.ToArray()).ConfigureAwait(false);

                    foreach (KeyValuePair<TAsk, TaskCompletionSource<TAnswer>> Each in Group) Each.Value.TrySetResult(Answers.GetValueOrDefault(Each.Key));
                }
                catch (Exception x)
                {
                    foreach (TaskCompletionSource<TAnswer> Each in Group.Values) Each.TrySetException(x);
                }
            }
        }

        #region Pictures

        internal readonly record struct Picture(long Id, string Type, string Size, string Format)
        {
            public string RequestId => $"{Id}:undefined:{Type}:{Size}:{Format}:regular"; // the form Roblox's own website uses
        }

        /// <summary>Tests replace it.</summary>
        internal static RestClient PicturesClient = Thumbnails.Client;

        private static readonly Gatherer<Picture, string> Pictures = new Gatherer<Picture, string>(100, FetchPictures);

        /// <summary>
        /// The address of a picture: empty when images are turned off, "UNK" when Roblox has none.
        /// Throws HttpRequestException when Roblox could not be asked.
        /// </summary>
        public static async Task<string> PictureLink(long Id, string Kind)
        {
            bool Wanted = AccountManager.General == null || !AccountManager.General.Get<bool>("DisableImages");

            return Wanted ? await Pictures.Ask(new Picture(Id, Kind, "150x150", null)).ConfigureAwait(false) ?? "UNK" : string.Empty;
        }

        private static async Task<Dictionary<Picture, string>> FetchPictures(Picture[] Wanted)
        {
            RestRequest Request = new RestRequest("v1/batch", Method.Post).AddJsonBody(Wanted.Select(Each => new { requestId = Each.RequestId, type = Each.Type, targetId = Each.Id, size = Each.Size, format = Each.Format }).ToArray());
            RestResponse Response = await PicturesClient.ExecuteAsync(Request).ConfigureAwait(false);

            if (!Response.IsSuccessful) throw new HttpRequestException($"Roblox did not give the pictures: {(int)Response.StatusCode} {Response.ErrorMessage}");

            return ReadPictures(Response.Content, Wanted);
        }

        /// <summary>Matches a reply to what was asked for. Pictures Roblox does not have are left out.</summary>
        internal static Dictionary<Picture, string> ReadPictures(string Content, Picture[] Wanted)
        {
            JArray Data;

            try { Data = Thumbnails.Data(Content ?? string.Empty); }
            catch (JsonException x) { throw new HttpRequestException("Roblox did not give the pictures: the reply could not be read", x); }

            if (Data == null) throw new HttpRequestException("Roblox did not give the pictures: the reply has none");

            Dictionary<string, JObject> ByRequest = new Dictionary<string, JObject>();
            Dictionary<long, JObject> ByTarget = new Dictionary<long, JObject>();

            foreach (JObject Each in Data.OfType<JObject>())
            {
                if (Each["requestId"]?.Type == JTokenType.String) ByRequest.TryAdd((string)Each["requestId"], Each);
                if (Each["targetId"]?.Type == JTokenType.Integer) ByTarget.TryAdd((long)Each["targetId"], Each);
            }

            Dictionary<Picture, string> Found = new Dictionary<Picture, string>();

            foreach (Picture Each in Wanted)
                if ((ByRequest.TryGetValue(Each.RequestId, out JObject Answer) || ByTarget.TryGetValue(Each.Id, out Answer))
                    && (Answer["errorCode"]?.Type != JTokenType.Integer || (long)Answer["errorCode"] == 0)
                    && Answer["imageUrl"]?.Type == JTokenType.String && (string)Answer["imageUrl"] is { Length: > 0 } Url)
                    Found[Each] = Url;

            return Found;
        }

        #endregion

        #region Places

        private const int MostRemembered = 200;

        /// <summary>Tests replace it.</summary>
        internal static RestClient GamesClient = CookieRotation.Client("https://games.roblox.com/");
        private static readonly Gatherer<long, PlaceInfo> SignedIn = new Gatherer<long, PlaceInfo>(50, FetchPlaces);
        private static readonly SemaphoreSlim PublicTurns = new SemaphoreSlim(4); // the public way takes two requests for each place

        private static readonly object Places = new object(); // held for the next two
        private static readonly Dictionary<long, PlaceInfo> Remembered = new();
        private static readonly Dictionary<long, Task<PlaceInfo>> OnTheirWay = new();

        /// <summary>What Roblox says about a place, or null when it does not say. Never throws. Every caller gets a copy of its own to change.</summary>
        public static async Task<PlaceInfo> PlaceDetails(long PlaceId)
        {
            if (PlaceId <= 0) return null;

            Task<PlaceInfo> Answer;

            lock (Places)
            {
                if (Remembered.TryGetValue(PlaceId, out PlaceInfo Known)) return Known.Copy();

                if (!OnTheirWay.TryGetValue(PlaceId, out Answer)) OnTheirWay[PlaceId] = Answer = Task.Run(() => FindPlace(PlaceId));
            }

            return (await Answer.ConfigureAwait(false))?.Copy();
        }

        private static async Task<PlaceInfo> FindPlace(long PlaceId)
        {
            PlaceInfo Found = null;

            try { Found = await SignedIn.Ask(PlaceId).ConfigureAwait(false) ?? await FetchPublicly(PlaceId).ConfigureAwait(false); }
            catch (Exception x) { Program.Logger.Error($"Failed to look up place {PlaceId}: {x.GetType().Name}"); }

            lock (Places)
            {
                OnTheirWay.Remove(PlaceId);

                // One without a name is asked about again next time
                if (!string.IsNullOrWhiteSpace(Found?.Name))
                {
                    if (Remembered.Count >= MostRemembered) Remembered.Clear(); // starting over is simplest: few people see this many places in one run

                    Remembered[PlaceId] = Found;
                }
            }

            return Found;
        }

        private static readonly Lazy<Task> FirstAccount = new Lazy<Task>(async () =>
        {
            for (int Waited = 0; Waited < 5000 && AccountManager.AnySignedIn == null; Waited += 100) await Task.Delay(100).ConfigureAwait(false);
        });

        /// <summary>Asks as the last used account: Roblox only answers this one when signed in. What it does not give is left out; it never throws.</summary>
        private static async Task<Dictionary<long, PlaceInfo>> FetchPlaces(long[] PlaceIds)
        {
            Dictionary<long, PlaceInfo> Found = new Dictionary<long, PlaceInfo>();

            try
            {
                // Recent games are loaded before the accounts. Waited for once per run, so without any account only the first lookup is slow.
                if (AccountManager.AnySignedIn == null) await FirstAccount.Value.ConfigureAwait(false);

                string Cookie = AccountManager.AnySignedIn?.SignInCookie;

                if (string.IsNullOrEmpty(Cookie)) return Found;

                RestRequest Request = new RestRequest("v1/games/multiget-place-details?placeIds=" + string.Join("&placeIds=", PlaceIds)).AddCookie(".ROBLOSECURITY", Cookie, "/", ".roblox.com");
                RestResponse Response = await GamesClient.ExecuteAsync(Request).ConfigureAwait(false);

                if (Response.IsSuccessful)
                {
                    foreach (PlaceInfo Each in JsonConvert.DeserializeObject<PlaceInfo[]>(Response.Content ?? string.Empty) ?? Array.Empty<PlaceInfo>())
                        if (!string.IsNullOrWhiteSpace(Each?.Name)) Found[Each.PlaceId] = Each;
                }
                else Program.Logger.Error($"Failed to look up {PlaceIds.Length} place(s) signed in: {(int)Response.StatusCode} {Response.StatusDescription}");
            }
            catch (Exception x) { Program.Logger.Error($"Failed to look up {PlaceIds.Length} place(s) signed in: {x.GetType().Name}"); } // not the message: a cookie .NET finds malformed is quoted in it

            return Found;
        }

        /// <summary>The way that needs no account. Null when Roblox does not say.</summary>
        private static async Task<PlaceInfo> FetchPublicly(long PlaceId)
        {
            await PublicTurns.WaitAsync().ConfigureAwait(false);

            try
            {
                long Universe = await RobloxPlaces.GetUniverseId(PlaceId).ConfigureAwait(false);

                if (Universe <= 0) return null;

                RestResponse Response = await GamesClient.ExecuteAsync(new RestRequest($"v1/games?universeIds={Universe}")).ConfigureAwait(false);

                if (Response.IsSuccessful) return ReadPublic(PlaceId, Universe, Response.Content);

                Program.Logger.Error($"Failed to look up place {PlaceId}: {(int)Response.StatusCode} {Response.ErrorMessage}");

                return null;
            }
            finally { PublicTurns.Release(); }
        }

        internal static PlaceInfo ReadPublic(long PlaceId, long Universe, string Content)
        {
            if (!Content.TryParseJson(out JObject Reply) || (Reply?["data"] as JArray)?.FirstOrDefault() is not JObject Game) return null;

            JObject Creator = Game["creator"] as JObject;
            string Name = (string)Game["name"], Description = (string)Game["description"];

            return new PlaceInfo
            {
                PlaceId = PlaceId,
                Name = Name,
                UntranslatedName = Name,
                About = Description,
                UntranslatedAbout = Description,
                Link = $"https://www.roblox.com/games/{PlaceId}",
                Creator = (string)Creator?["name"],
                CreatorId = (long?)Creator?["id"] ?? 0,
                CanBePlayed = true, // it does not say; joining a place that isn't tells the user itself
                Universe = Universe,
                StartPlace = (long?)Game["rootPlaceId"] ?? 0
            };
        }

        #endregion
    }
}
