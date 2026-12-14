using Newtonsoft.Json;
using RestSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RBX_Alt_Manager
{
    /// <summary>
    /// Shared state behind the Servers page: the Roblox web clients, the last server list that was fetched, and the favourite games.
    /// It lives outside the page because the web server and the shuffle feature use it even when the page was never opened.
    /// </summary>
    public static class ServerList
    {
        public static RestClient RobloxClient;
        public static RestClient ThumbClient;
        public static RestClient DevelopClient;
        public static RestClient GamesClient;

        /// <summary>The servers found by the last refresh.</summary>
        public static List<ServerData> servers = new List<ServerData>();

        /// <summary>The place the last refresh was for.</summary>
        public static long CurrentPlaceID = 0;

        public static List<FavoriteGame> Favorites { get; private set; } = new List<FavoriteGame>();

        /// <summary>The favourites list changed. May be raised on any thread.</summary>
        public static event Action FavoritesChanged;

        private static readonly string FavGamesFN = Path.Combine(Environment.CurrentDirectory, "FavoriteGames.json");
        private static readonly object SaveLock = new object();

        public static void Start()
        {
            RobloxClient = new RestClient("https://roblox.com/");
            ThumbClient = new RestClient("https://thumbnails.roblox.com/");
            GamesClient = new RestClient("https://games.roblox.com/");
            DevelopClient = new RestClient("https://develop.roblox.com/");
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
                if (Favorites.Count == 0 && !File.Exists(FavGamesFN)) return;

                // Favourites whose details never loaded cannot be shown or joined, so they are not kept.
                File.WriteAllText(FavGamesFN, JsonConvert.SerializeObject(Favorites.Where(Game => Game.Details != null).ToList()));
            }
        }

        /// <summary>Adds a favourite unless the same place is already there (private servers are always added).</summary>
        public static bool AddFavorite(FavoriteGame Game)
        {
            LoadFavorites(); // otherwise a later load would replace the list and drop this one

            lock (SaveLock)
            {
                if (string.IsNullOrEmpty(Game.PrivateServer) && Favorites.Exists(Existing => Existing.PlaceID == Game.PlaceID && string.IsNullOrEmpty(Existing.PrivateServer))) return false;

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
    }
}
