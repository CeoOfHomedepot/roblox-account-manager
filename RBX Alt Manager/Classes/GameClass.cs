using Newtonsoft.Json;
using RBX_Alt_Manager.Classes;
using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager
{
    /// <summary>
    /// What Roblox says about a place. RecentGames.json and FavoriteGames.json hold it as well, and other versions of the app read
    /// those: the names in quotes, and the order the members are in, must stay as they are.
    /// </summary>
    [JsonObject(ItemNullValueHandling = NullValueHandling.Ignore)] // Roblox sends null for what it doesn't know, also for numbers
    public class PlaceInfo
    {
        private static readonly Regex Tags = new Regex(@" ?\[[^\]]*\] ?"), Unusual = new Regex(@"[^A-Za-z0-9% ._]");

        private string Shown = string.Empty;

        [JsonProperty("placeId")] public long PlaceId { get; set; }
        [JsonProperty("description")] public string About { get; set; }
        [JsonProperty("sourceName")] public string UntranslatedName { get; set; }
        [JsonProperty("sourceDescription")] public string UntranslatedAbout { get; set; }
        [JsonProperty("url")] public string Link { get; set; }
        [JsonProperty("builder")] public string Creator { get; set; }
        [JsonProperty("builderId")] public long CreatorId { get; set; }
        [JsonProperty("hasVerifiedBadge")] public bool CreatorIsVerified { get; set; }
        [JsonProperty("isPlayable")] public bool CanBePlayed { get; set; }
        [JsonProperty("reasonProhibited")] public string WhyNot { get; set; }
        [JsonProperty("universeId")] public long Universe { get; set; }
        [JsonProperty("universeRootPlaceId")] public long StartPlace { get; set; }
        [JsonProperty("price")] public long Robux { get; set; }
        [JsonProperty("imageToken")] public string PictureToken { get; set; }

        /// <summary>The name without tags such as "[UPDATE]" and without emoji, for lists and the place box.</summary>
        [JsonProperty("filteredName")] public string PlainName { get; set; } = string.Empty;

        [JsonProperty("name")]
        public string Name
        {
            get => Shown;
            set
            {
                Shown = value ?? string.Empty;
                PlainName = Unusual.Replace(Tags.Replace(Shown, string.Empty), string.Empty);
            }
        }

        /// <summary>Stands in for a place Roblox gave no details of.</summary>
        public static PlaceInfo Placeholder(long Id = 0, string Called = RecentGame.NoName) => new PlaceInfo { PlaceId = Id, Name = Called };

        internal PlaceInfo Copy() => (PlaceInfo)MemberwiseClone();
    }

    /// <summary>A recently played game. What it is gets looked up in the background.</summary>
    public class RecentGame
    {
        internal const string NoName = "Unknown";

        [JsonProperty("Details")] public PlaceInfo Place;

        /// <summary>Run once, when it is known what the place is.</summary>
        [JsonIgnore] public Action WhenKnown;

        /// <summary>For reading a saved game, which brings its own details.</summary>
        public RecentGame() { }

        /// <param name="Otherwise">What to call it if Roblox does not say.</param>
        public RecentGame(long Id, string Otherwise = NoName) => Task.Run(() => LookUp(Id, Otherwise)); // away from the interface thread, which loads the favourites

        /// <summary>Whether the name still has to be found.</summary>
        [JsonIgnore] public bool HasUnknownName => !IsName(Place?.Name);

        private static bool IsName(string Text) => !string.IsNullOrWhiteSpace(Text) && Text != NoName;

        private async Task LookUp(long Id, string Otherwise)
        {
            PlaceInfo Found = null;

            try { Found = await GroupedLookups.PlaceDetails(Id).ConfigureAwait(false); }
            catch (Exception x) { Program.Logger.Error($"Failed to look up place {Id}: {x.Message}"); }

            if (Found != null) Place = Found;
            else Interlocked.CompareExchange(ref Place, PlaceInfo.Placeholder(Id, Otherwise), null); // a saved game keeps the details it was saved with

            Tell();
        }

        /// <summary>Asks Roblox again about a game whose name was not found before. True when it is known now.</summary>
        public async Task<bool> RefreshDetails()
        {
            if (Place is not { PlaceId: > 0 and long Id } || !HasUnknownName) return false;

            PlaceInfo Found = await GroupedLookups.PlaceDetails(Id).ConfigureAwait(false);

            if (!IsName(Found?.Name)) return false;

            Place = Found;

            return true;
        }

        /// <summary>
        /// Waits until there are details, looking every so many milliseconds, then runs <see cref="WhenKnown"/> unless that was done already.
        /// It looks instead of waiting for the lookup, because details can also be filled in from a file or by the caller.
        /// </summary>
        public async Task UntilKnown(int LookEvery = 60)
        {
            LookEvery = Math.Max(1, LookEvery);

            while (Volatile.Read(ref Place) == null) await Task.Delay(LookEvery).ConfigureAwait(false);

            Tell();
        }

        // Taken out as it is run: the lookup and UntilKnown both get here, and a favourite needs saving only once
        private void Tell()
        {
            try { Interlocked.Exchange(ref WhenKnown, null)?.Invoke(); }
            catch (Exception x) { Program.Logger.Error($"Failed after looking up place {Place?.PlaceId}: {x.Message}"); }
        }
    }

    /// <summary>A favourite game: a place under a name the user can change, and maybe a private server of it.</summary>
    public class FavoriteGame : RecentGame
    {
        [JsonProperty("Name")] public string Title = "???";
        [JsonProperty("PrivateServer")] public string PrivateLink = string.Empty;
        [JsonProperty("PlaceID")] public long PlaceId;

        /// <summary>For reading a saved favourite: its name and details are filled in right after, and newer details looked up.</summary>
        [JsonConstructor]
        public FavoriteGame(long PlaceId) : base(PlaceId) => this.PlaceId = PlaceId;

        /// <param name="PrivateLink">The private server it is for, or empty for the game itself.</param>
        public FavoriteGame(long PlaceId, string Title, string PrivateLink) : base(PlaceId, Title) =>
            (this.PlaceId, this.Title, this.PrivateLink) = (PlaceId, Title, PrivateLink);
    }
}
