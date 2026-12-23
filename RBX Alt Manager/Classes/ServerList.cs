using Newtonsoft.Json;
using RBX_Alt_Manager.Classes;
using RestSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager
{
    /// <summary>
    /// Shared state behind the Servers page: the Roblox web clients, the last server list that was fetched, and the favourite games.
    /// It lives outside the page because the web server and the shuffle feature use it even when the page was never opened.
    /// </summary>
    public static class ServerList
    {
        public static RestClient ThumbClient => Classes.Thumbnails.Client;
        public static RestClient DevelopClient;
        public static RestClient GamesClient;

        /// <summary>The servers found by the last refresh.</summary>
        public static List<ServerData> servers = new List<ServerData>();

        /// <summary>The place the last refresh was for.</summary>
        public static long CurrentPlaceID = 0;

        public static List<FavoriteGame> Favorites { get; private set; } = new List<FavoriteGame>();

        /// <summary>The favourites list changed. May be raised on any thread.</summary>
        public static event Action FavoritesChanged;

        private static readonly string FavGamesFN = Path.Combine(Program.DataFolder, "FavoriteGames.json");
        private static readonly object SaveLock = new object();

        public static void Start()
        {
            GamesClient = Classes.CookieRotation.Client("https://games.roblox.com/");
            DevelopClient = Classes.CookieRotation.Client("https://develop.roblox.com/");
        }

        private static bool FavoritesLoaded;

        /// <summary>Reads FavoriteGames.json the first time the favourites are needed. Later calls do nothing.</summary>
        public static void LoadFavorites()
        {
            Exception Problem = null;

            lock (SaveLock)
            {
                if (FavoritesLoaded) return;

                FavoritesLoaded = true;

                if (!File.Exists(FavGamesFN)) return;

                try
                {
                    Favorites = JsonConvert.DeserializeObject<List<FavoriteGame>>(File.ReadAllText(FavGamesFN)) ?? new List<FavoriteGame>();

                    foreach (FavoriteGame Game in Favorites)
                        if (Game.Details != null) Game.Details.name = Game.Name; // show the name the favourite was saved (or renamed) with
                }
                catch (Exception x) { Problem = x; }
            }

            if (Problem != null) MessageBox.Show("Failed to load favorite games!\n" + Problem);
        }

        /// <summary>A copy of the favourites that is safe to read while another thread adds or removes one.</summary>
        public static List<FavoriteGame> FavoritesSnapshot()
        {
            LoadFavorites();

            lock (SaveLock) return new List<FavoriteGame>(Favorites);
        }

        public static void SaveFavorites()
        {
            lock (SaveLock)
            {
                if (Favorites.Count == 0 && !File.Exists(FavGamesFN)) { SaveProblems.Saved("your favorite games"); return; }

                // Favourites whose details never loaded cannot be shown or joined, so they are not kept.
                try
                {
                    File.WriteAllText(FavGamesFN, JsonConvert.SerializeObject(Favorites.Where(Game => Game.Details != null).ToList()));
                    SaveProblems.Saved("your favorite games");
                }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
                {
                    Program.Logger.Error($"Failed to save the favorites: {x.Message}");
                    SaveProblems.Failed("your favorite games", x.Message, SaveFavorites);
                }
            }
        }

        /// <summary>Adds a favourite unless the same place with the same private server (or none) is already there.</summary>
        public static bool AddFavorite(FavoriteGame Game)
        {
            LoadFavorites(); // otherwise a later load would replace the list and drop this one

            lock (SaveLock)
            {
                string Private = Game.PrivateServer ?? string.Empty;

                if (Favorites.Exists(Existing => Existing.PlaceID == Game.PlaceID && (Existing.PrivateServer ?? string.Empty) == Private)) return false;

                Game.Callback = SaveFavorites; // saves once the game's details have arrived
                Favorites.Add(Game);
            }

            FavoritesChanged?.Invoke();

            return true;
        }

        public static void RemoveFavorite(FavoriteGame Game)
        {
            LoadFavorites();

            lock (SaveLock) Favorites.Remove(Game);

            SaveFavorites();
            FavoritesChanged?.Invoke();
        }

        // The favourite actions below are shared by the Accounts page's launch panel and the Servers page's Favorites tab,
        // so the two lists behave the same.

        /// <summary>What a favourite keeps of the launch panel's Job ID box: all of it for a private server, nothing for a public one.</summary>
        public static string FavoritePrivateServer(string JobText)
        {
            JobText = (JobText ?? string.Empty).Trim();

            return LaunchLink.IsPrivateServerText(JobText) ? JobText : string.Empty;
        }

        /// <summary>The favourite that is exactly this: the same place, and the same private server (or none).</summary>
        public static FavoriteGame FindFavorite(long PlaceId, string JobText)
        {
            if (PlaceId <= 0) return null;

            string Private = FavoritePrivateServer(JobText);

            return FavoritesSnapshot().FirstOrDefault(Each => Each.PlaceID == PlaceId && (Each.PrivateServer ?? string.Empty) == Private);
        }

        /// <summary>
        /// Saves a place (and the private server in JobText, if it holds one) as a favourite. KnownName is used when it is a real
        /// name; otherwise Roblox is asked, and "Place 123" stands in when it does not say. Returns null when it was already a favourite.
        /// </summary>
        public static async Task<FavoriteGame> AddFavoriteAsync(long PlaceId, string JobText, string KnownName, CancellationToken Cancel = default)
        {
            if (PlaceId <= 0) return null;

            string Private = FavoritePrivateServer(JobText);

            if (FindFavorite(PlaceId, Private) != null) return null;

            string Name = (KnownName ?? string.Empty).Trim();

            if (Name.Length == 0 || Name == "Unknown" || Name == PlaceId.ToString() || Name == $"Place {PlaceId}")
            {
                string Found = (await RobloxPlaces.GetName(PlaceId, Cancel)).Trim();

                Name = Found.Length > 0 ? Found : $"Place {PlaceId}";
            }

            FavoriteGame Favorite = new FavoriteGame(Private.Length > 0 ? $"{Name} (VIP)" : Name, PlaceId, Private)
            {
                // Enough to save and show the favourite straight away; the full details replace this when Roblox answers.
                Details = GameDetails.Unknown(PlaceId, Name)
            };

            if (!AddFavorite(Favorite)) return null;

            SaveFavorites();

            return Favorite;
        }

        /// <summary>Renames a favourite. The name is trimmed, and a blank one changes nothing. True when it was renamed.</summary>
        public static bool RenameFavorite(FavoriteGame Game, string NewName)
        {
            NewName = (NewName ?? string.Empty).Trim();

            if (Game == null || NewName.Length == 0) return false;

            lock (SaveLock)
            {
                Game.Name = NewName;

                if (Game.Details != null) Game.Details.name = NewName;
            }

            SaveFavorites();
            FavoritesChanged?.Invoke();

            return true;
        }

        /// <summary>
        /// The link Copy Link gives for a favourite: its private server link when it has one, otherwise the game's page.
        /// (A private server saved as "VIP:" plus an access code has no link of its own, so it gets the game's page.)
        /// </summary>
        public static string FavoriteLink(FavoriteGame Game)
        {
            string Private = Game?.PrivateServer ?? string.Empty;

            return Private.Contains("privateServerLinkCode") ? Private : $"https://www.roblox.com/games/{Game?.PlaceID}/-";
        }

        /// <summary>Puts a favourite in the launch panel: its place, and its private server or no server at all.</summary>
        public static void UseFavorite(FavoriteGame Game)
        {
            if (Game == null) return;

            AccountManager.State.PlaceId = Game.PlaceID.ToString();
            AccountManager.State.JobId = Game.PrivateServer ?? string.Empty;
        }
    }
}
