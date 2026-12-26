using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace RBX_Alt_Manager
{
    /// <summary>
    /// Picks the server an account is sent to when Job ID shuffle is on. A place's list is kept for a minute, so that launching
    /// many accounts reads it once instead of once per account.
    /// </summary>
    public static class ShuffledServers
    {
        private readonly record struct Search(long PlaceId, bool Emptiest, int Pages);

        private sealed class Listing
        {
            public readonly DateTime Read = DateTime.UtcNow;
            public GameServer[] Servers;
            public readonly Dictionary<string, int> Sent = new Dictionary<string, int>(); // accounts this list has already sent to each server

            public bool IsFresh => DateTime.UtcNow - Read < TimeSpan.FromMinutes(1);

            /// <summary>Whether there is still room, with the accounts that were sent there counted in.</summary>
            public bool HasRoom(GameServer Server) => Server.PlayerCount + Sent.GetValueOrDefault(Server.JobId) < Server.Slots;
        }

        private static readonly Dictionary<Search, Listing> Listings = new Dictionary<Search, Listing>(); // locked while used, and what is in it too

        /// <summary>The job id of a server with room, or an empty string when there is none.</summary>
        /// <param name="Emptiest">The one with the fewest players instead of any.</param>
        public static async Task<string> Pick(long PlaceId, bool Emptiest)
        {
            // The first page is sorted emptiest first, so that one is enough to find the emptiest
            Search Wanted = new Search(PlaceId, Emptiest, Emptiest ? 1 : Math.Max(1, AccountManager.General.Get<int>("ShufflePageCount")));

            Listing Use = Kept(Wanted);

            if (Use == null)
            {
                Use = new Listing { Servers = await Read(Wanted) };

                if (Use.Servers.Length > 0) Use = Keep(Wanted, Use);
            }

            lock (Listings)
            {
                GameServer Chosen;

                if (Emptiest) Chosen = Use.Servers.FirstOrDefault(Use.HasRoom); // the next one only once this is full
                else
                {
                    GameServer[] Roomy = Use.Servers.Where(Use.HasRoom).ToArray();

                    Chosen = Roomy.Length > 0 ? Roomy[Random.Shared.Next(Roomy.Length)] : null;
                }

                if (Chosen == null) return string.Empty;

                Use.Sent[Chosen.JobId] = Use.Sent.GetValueOrDefault(Chosen.JobId) + 1;

                return Chosen.JobId;
            }
        }

        /// <summary>Gives back the place an account was counted into, when its launch stopped before Roblox started.</summary>
        public static void GiveBack(long PlaceId, string JobId)
        {
            if (!string.IsNullOrEmpty(JobId))
                lock (Listings)
                {
                    Listing From = Listings.FirstOrDefault(Each => Each.Key.PlaceId == PlaceId && Each.Value.Sent.ContainsKey(JobId)).Value;

                    if (From != null && --From.Sent[JobId] <= 0) From.Sent.Remove(JobId);
                }
        }

        private static Listing Kept(Search Wanted)
        {
            lock (Listings) return Listings.TryGetValue(Wanted, out Listing Found) && Found.IsFresh ? Found : null;
        }

        /// <summary>Keeps a list for the next account, and gives the one to use: of two launches that read it at once, the first one's, so that neither loses the other's counts.</summary>
        private static Listing Keep(Search Wanted, Listing New)
        {
            lock (Listings)
            {
                foreach ((Search Old, Listing Each) in Listings)
                    if (!Each.IsFresh) Listings.Remove(Old); // or every place ever shuffled would be kept

                return Listings.TryAdd(Wanted, New) ? New : Listings[Wanted];
            }
        }

        private static async Task<GameServer[]> Read(Search Wanted)
        {
            List<GameServer> Found = new List<GameServer>();

            await PublicServers.ForEachPage(new ServerQuery { PlaceId = Wanted.PlaceId, SortOrder = "Asc", MaxPages = Wanted.Pages }, Page =>
            {
                foreach (GameServer Each in Page.Servers)
                    if (Each?.JobId != null && Each.PlayerCount > 0 && Each.PlayerCount != Each.Slots && Each.Slots > 1)
                    {
                        Each.PlayerTokens = null; // only the id and the counts are used
                        Found.Add(Each);
                    }

                return true;
            });

            return Found.ToArray();
        }
    }
}
