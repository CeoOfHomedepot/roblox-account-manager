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
        /// <summary>Clients for develop.roblox.com and games.roblox.com. Null until <see cref="Start"/>.</summary>
        public static RestClient DevelopClient { get; set; }
        public static RestClient GamesClient { get; set; }

        /// <summary>
        /// What the Servers tab listed last, and for which place. The web API reads both from other threads, so a list that is in
        /// here is never changed: another one takes its place.
        /// </summary>
        public static IReadOnlyList<GameServer> Listed { get; set; } = Array.Empty<GameServer>();
        public static long ListedPlace { get; set; }

        /// <summary>The favourite games. Read them with <see cref="FavoritesSnapshot"/>.</summary>
        public static List<FavoriteGame> Favorites { get; private set; } = new List<FavoriteGame>();

        /// <summary>A favourite was added, removed or renamed. May be raised on any thread.</summary>
        public static event Action FavoritesChanged;

        private static readonly Lock Guard = new Lock(); // the list of favourites and their file
        private static volatile bool Loaded;
        private static bool Unreadable; // the file could not be read, so it is kept under another name before it is written

        private static string FavoritesFile => Path.Combine(Program.DataFolder, "FavoriteGames.json");

        /// <summary>Makes the web clients. Called once, at start-up.</summary>
        public static void Start()
        {
            GamesClient = CookieRotation.Client("https://games.roblox.com/");
            DevelopClient = CookieRotation.Client("https://develop.roblox.com/");
        }

        /// <summary>Reads the favourites the first time it is called, on whichever thread needs them first; the others wait for it.</summary>
        public static void LoadFavorites()
        {
            if (Loaded) return;

            string Problem = null;

            lock (Guard)
            {
                if (Loaded) return;

                try
                {
                    string Saved = FavoritesFile;
                    string Text = File.Exists(Saved) ? File.ReadAllText(Saved) : null;
                    List<FavoriteGame> Found = Text == null ? null : JsonConvert.DeserializeObject<List<FavoriteGame>>(Text);

                    if (Found == null && Text != null && Text.Trim() != "null") throw new InvalidDataException("The file is empty or damaged."); // what a power cut can leave

                    if (Found != null)
                    {
                        Found.RemoveAll(Each => Each == null);

                        foreach (FavoriteGame Each in Found)
                            if (Each.Place is PlaceInfo Known) Known.Name = Each.Title; // what the user called it, not what the game was called back then

                        Favorites = Found;
                    }
                }
                catch (Exception x)
                {
                    Unreadable = true;
                    Problem = x.Message;

                    Program.Logger.Error($"Failed to load the favorite games: {x.Message}");
                }

                Loaded = true;
            }

            if (Problem != null) MessageBox.Show($"Failed to load favorite games!\n{Problem}", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Error); // without the lock: others may need the list meanwhile
        }

        /// <summary>A copy of the favourites that is safe to read while another thread adds or removes one.</summary>
        public static List<FavoriteGame> FavoritesSnapshot()
        {
            LoadFavorites();

            lock (Guard) return new List<FavoriteGame>(Favorites);
        }

        /// <summary>Saves the favourites, after <see cref="LoadFavorites"/>. When that fails the main window says so, and it can be tried again from there.</summary>
        public static void StoreFavorites()
        {
            const string What = "your favorite games";

            lock (Guard)
                try
                {
                    string Target = FavoritesFile;

                    if (Favorites.Count > 0 || File.Exists(Target))
                    {
                        if (Unreadable) { SetAside(Target); Unreadable = false; }

                        // Written next to it first, so a crash can't leave half a file. One without details could not be shown or joined.
                        string New = Target + ".tmp";

                        // Straight to the disk, or a power cut could leave the new name on a file without its contents.
                        using (FileStream To = new FileStream(New, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            To.Write(System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(Favorites.Where(Each => Each.Place != null))));
                            To.Flush(true);
                        }

                        Replace(New, Target);
                    }

                    SaveProblems.Saved(What);
                }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
                {
                    Program.Logger.Error($"Failed to save the favorite games: {x.Message}");
                    SaveProblems.Failed(What, x.Message, StoreFavorites);
                }
        }

        /// <summary>Other programs (virus scanners, backups) often have a file open for a moment just after it changed.</summary>
        private static void Replace(string New, string Target)
        {
            for (int Try = 1; ; Try++)
                try { File.Move(New, Target, true); return; }
                catch (Exception x) when (Try < 4 && (x is IOException || x is UnauthorizedAccessException)) { Thread.Sleep(25 * Try); }
        }

        /// <summary>Keeps a file that could not be read, as .bak or the first free name after it: the favourites in it may still be saved by hand.</summary>
        private static void SetAside(string Damaged)
        {
            if (!File.Exists(Damaged)) return;

            string Kept = Damaged + ".bak";

            for (int Number = 2; File.Exists(Kept); Number++) Kept = $"{Damaged}.bak{Number}";

            File.Copy(Damaged, Kept);
            Program.Logger.Info($"Kept the favorite games file that could not be read as {Path.GetFileName(Kept)}");
        }

        /// <summary>Adds a favourite, which saves itself once its details are there. False when the same place with the same private server is one already.</summary>
        public static bool AddFavorite(FavoriteGame Game)
        {
            LoadFavorites();

            string Private = Game.PrivateLink ?? string.Empty;

            lock (Guard)
            {
                if (Favorites.Exists(Each => Each.PlaceId == Game.PlaceId && (Each.PrivateLink ?? string.Empty) == Private)) return false;

                Game.WhenKnown = StoreFavorites;
                Favorites.Add(Game);
            }

            FavoritesChanged?.Invoke();

            return true;
        }

        public static void RemoveFavorite(FavoriteGame Game)
        {
            LoadFavorites();

            lock (Guard) Favorites.Remove(Game);

            StoreFavorites();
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

            return FavoritesSnapshot().FirstOrDefault(Each => Each.PlaceId == PlaceId && (Each.PrivateLink ?? string.Empty) == Private);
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

            FavoriteGame Favorite = new FavoriteGame(PlaceId, Private.Length > 0 ? $"{Name} (VIP)" : Name, Private);

            // Enough to save and show the favourite straight away; the full details replace this when Roblox answers.
            // Only if there are none yet: for a place looked up before, they can be there already.
            Interlocked.CompareExchange(ref Favorite.Place, PlaceInfo.Placeholder(PlaceId, Name), null);

            if (!AddFavorite(Favorite)) return null;

            StoreFavorites();

            return Favorite;
        }

        /// <summary>Gives a favourite another name. False, and nothing changed, without one.</summary>
        public static bool RenameFavorite(FavoriteGame Game, string Name)
        {
            Name = Name?.Trim();

            if (Game == null || string.IsNullOrEmpty(Name)) return false;

            Game.Title = Name;

            if (Game.Place is PlaceInfo Known) Known.Name = Name;

            StoreFavorites();
            FavoritesChanged?.Invoke();

            return true;
        }

        /// <summary>
        /// The link Copy Link gives for a favourite: its private server link when it has one, otherwise the game's page.
        /// (A private server saved as "VIP:" plus an access code has no link of its own, so it gets the game's page.)
        /// </summary>
        public static string FavoriteLink(FavoriteGame Game)
        {
            string Private = Game?.PrivateLink ?? string.Empty;

            return Private.Contains("privateServerLinkCode") ? Private : $"https://www.roblox.com/games/{Game?.PlaceId}/-";
        }

        /// <summary>Puts a favourite in the launch panel: its place, and its private server or none.</summary>
        public static void UseFavorite(FavoriteGame Game)
        {
            if (Game == null) return;

            AccountManager.State.PlaceId = Game.PlaceId.ToString();
            AccountManager.State.JobId = Game.PrivateLink ?? string.Empty;
        }
    }
}
