using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Classes;
using RestSharp;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace RBX_Alt_Manager.UI
{
    // The tabs that show tiles: game search, favourites, the places of a universe, and outfits.
    public partial class ServersPage
    {
        private readonly ObservableCollection<ThumbTile> Games = new ObservableCollection<ThumbTile>();
        private readonly ObservableCollection<ThumbTile> Favorites = new ObservableCollection<ThumbTile>();
        private readonly ObservableCollection<ThumbTile> Places = new ObservableCollection<ThumbTile>();
        private readonly ObservableCollection<ThumbTile> Outfits = new ObservableCollection<ThumbTile>();

        // Each list has at most one request (and its thumbnail downloads) running; starting another or leaving the page cancels it.
        private CancellationTokenSource GamesWork, FavoritesWork, UniverseWork, OutfitsWork;

        private readonly string SessionId = Guid.NewGuid().ToString(); // Roblox's search wants one per visitor; it identifies nothing
        private string GamesTerm = string.Empty, GamesNext;
        private int ThumbPixels = 104;
        private int FavoritesPending;

        // The start place of the universe on the Universe tab, and its name, once Roblox has said.
        private long UniverseRootPlace;
        private string UniverseRootName;

        // Pictures of tiles stay while the page is left only briefly; after a while away they go and are fetched again on return.
        private static readonly TimeSpan KeepPicturesAway = TimeSpan.FromMinutes(3);
        private System.Windows.Threading.DispatcherTimer ForgetPictures;

        private void InitializeTiles()
        {
            ForgetPictures = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background) { Interval = KeepPicturesAway };
            ForgetPictures.Tick += (s, e) =>
            {
                ForgetPictures.Stop();

                foreach (ObservableCollection<ThumbTile> List in new[] { Games, Favorites, Places, Outfits })
                    foreach (ThumbTile Tile in List) Tile.Image = null;
            };

            GamesTiles.ItemsSource = Games;
            GamesGrid.ItemsSource = Games;
            FavoritesTiles.ItemsSource = Favorites;
            FavoritesGrid.ItemsSource = Favorites;
            PlacesTiles.ItemsSource = Places;
            OutfitsTiles.ItemsSource = Outfits;

            ShowAsList(AccountManager.General.Get<bool>("ServersListView"));
        }

        /// <summary>Back on the page: fetches the pictures of tiles that have none, because they were let go or their download was cut short by leaving.</summary>
        private void RefillTilePictures()
        {
            ForgetPictures.Stop();

            static bool Missing(ObservableCollection<ThumbTile> List) => List.Any(Tile => Tile.Image == null && Tile.PictureId > 0);

            if (Missing(Games)) _ = TileImages.Load(Games.ToList(), TileImages.GameIcons, ThumbPixels, Restart(ref GamesWork).Token);
            if (Missing(Favorites)) _ = TileImages.Load(Favorites.ToList(), TileImages.PlaceIcons, ThumbPixels, Restart(ref FavoritesWork).Token);
            if (Missing(Places)) _ = TileImages.Load(Places.ToList(), TileImages.PlaceIcons, ThumbPixels, Restart(ref UniverseWork).Token);
            if (Missing(Outfits)) _ = TileImages.Load(Outfits.ToList(), TileImages.Outfits, ThumbPixels, Restart(ref OutfitsWork).Token);
        }

        private void CancelTileWork()
        {
            GamesWork?.Cancel();
            FavoritesWork?.Cancel();
            UniverseWork?.Cancel();
            OutfitsWork?.Cancel();
        }

        private static CancellationTokenSource Restart(ref CancellationTokenSource Work)
        {
            Work?.Cancel();

            return Work = new CancellationTokenSource();
        }

        private void AsList_Click(object sender, RoutedEventArgs e)
        {
            bool AsList = ((System.Windows.Controls.Primitives.ToggleButton)sender).IsChecked == true;

            AccountManager.General.Set("ServersListView", AsList ? "true" : "false");
            AccountManager.SaveSettings();

            ShowAsList(AsList);
        }

        // Games and favourites can be shown as tiles or as a plain list; the hidden one builds no rows.
        private void ShowAsList(bool AsList)
        {
            GamesAsList.IsChecked = FavoritesAsList.IsChecked = AsList;

            GamesTiles.Visibility = FavoritesTiles.Visibility = AsList ? Visibility.Collapsed : Visibility.Visible;
            GamesGrid.Visibility = FavoritesGrid.Visibility = AsList ? Visibility.Visible : Visibility.Collapsed;
        }

        private static ListView ListOf(object MenuItemSender) => ((MenuItemSender as MenuItem)?.Parent as ContextMenu)?.PlacementTarget as ListView;

        private static ThumbTile TileOf(object MenuItemSender) => ListOf(MenuItemSender)?.SelectedItem as ThumbTile;

        #region Shared menu actions

        // Every selected account goes in, one after another; the Accounts page shows how far the launch is.
        private void JoinGame_Click(object sender, RoutedEventArgs e)
        {
            ThumbTile Tile = TileOf(sender);

            if (Tile == null) return;

            List<Account> Joiners = AccountManager.PickedAccounts.ToList();

            if (Joiners.Count == 0)
            {
                MessageBox.Show("Select one or more accounts on the Accounts page first.", "Servers", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            long PlaceId = Tile.TargetId;
            string Name = Tile.Name;

            // A place of a universe other than its start place cannot be launched into directly in most games:
            // players reach it when the start place teleports them there.
            if (ReferenceEquals(ListOf(sender), PlacesTiles) && UniverseRootPlace > 0 && PlaceId != UniverseRootPlace)
            {
                string Root = string.IsNullOrEmpty(UniverseRootName) ? $"place {UniverseRootPlace}" : UniverseRootName;

                if (MessageBox.Show($"{Name} is not the start place of its game, and Roblox usually only lets players into it from the start place.\n\nYes: join the start place, {Root}, instead.\nNo: try {Name} anyway.", "Join Game", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    PlaceId = UniverseRootPlace;
                    Name = UniverseRootName;
                }
            }

            if (Tile.Favorite != null) ServerList.UseFavorite(Tile.Favorite); // the launch panel shows where they went, as it does for the Accounts page's favorites

            AccountManager.Instance.Launch(Joiners, PlaceId, Tile.Favorite?.PrivateLink, Name);

            if (Joiners.Count > 1) MainWindow.Instance.Navigate(AppPage.Accounts);
        }

        private async void AddGameToFavorites_Click(object sender, RoutedEventArgs e)
        {
            if (TileOf(sender) is ThumbTile Tile) await AddFavorite(Tile.TargetId, string.Empty, Tile.Name);
        }

        private void CopyPlaceId_Click(object sender, RoutedEventArgs e)
        {
            if (TileOf(sender) is ThumbTile Tile) Ui.Copy(Tile.TargetId.ToString());
        }

        private void CopyName_Click(object sender, RoutedEventArgs e)
        {
            if (TileOf(sender) is ThumbTile Tile) Ui.Copy(Tile.Name);
        }

        private void CopyLink_Click(object sender, RoutedEventArgs e)
        {
            if (TileOf(sender) is ThumbTile Tile) Ui.Copy(Tile.Favorite != null ? ServerList.FavoriteLink(Tile.Favorite) : $"https://www.roblox.com/games/{Tile.TargetId}/-");
        }

        // Clicking a game, a place or a favourite puts it in the launch panel.
        private void GameList_Click(object sender, MouseButtonEventArgs e)
        {
            if (!(ItemAt<ThumbTile>(e.OriginalSource) is ThumbTile Tile)) return;

            if (PickingGame)
            {
                ((AccountsPage)MainWindow.Instance.ShowPage(AppPage.Accounts)).GamePicked(Tile.TargetId);
                return;
            }

            // A server or private server picked for the last place would otherwise go with the new one.
            AccountManager.State.PlaceId = Tile.TargetId.ToString();
            AccountManager.State.JobId = string.Empty;
        }

        private bool PickingGame; // for the welcome, until the page is left

        /// <summary>For the welcome: shows the most played games. A click on any game goes back to the Accounts page with it.</summary>
        internal void PickGame()
        {
            PickingGame = true;
            Tabs.SelectedItem = TabGames;
            GameSearchBox.Clear();

            GameSearch_Click(this, null);
        }

        #endregion

        #region Games tab

        private async void GameSearch_Click(object sender, RoutedEventArgs e) => await SearchGames(false);

        private async void GamesMore_Click(object sender, RoutedEventArgs e) => await SearchGames(true);

        private async Task SearchGames(bool More)
        {
            CancellationTokenSource Work = Restart(ref GamesWork);

            if (!More)
            {
                Games.Clear(); // the pictures go with the tiles

                GamesTerm = GameSearchBox.Text.Trim();
                GamesNext = null;
            }

            GamesMoreButton.Visibility = Visibility.Collapsed;
            GamesEmpty.Visibility = Visibility.Collapsed;
            GamesStatus.Text = "Searching…";

            try
            {
                // Roblox retired the endpoints the old search used; these are the ones its own website uses now.
                string Path = GamesTerm.Length == 0
                    ? $"explore-api/v1/get-sort-content?sessionId={SessionId}&sortId=top-playing-now"
                    : $"search-api/omni-search?searchQuery={Uri.EscapeDataString(GamesTerm)}&sessionId={SessionId}&pageType=all" + (string.IsNullOrEmpty(GamesNext) ? "" : "&pageToken=" + Uri.EscapeDataString(GamesNext));

                RestResponse Response = await AccountManager.ApisClient.ExecuteAsync(new RestRequest(Path), Work.Token);

                if (Work.IsCancellationRequested) return;

                if (Response.StatusCode != HttpStatusCode.OK)
                {
                    GamesStatus.Text = Response.StatusCode == 0 ? $"Search failed: {Response.ErrorMessage}" : $"Search failed ({(int)Response.StatusCode} {Response.StatusDescription})";
                    return;
                }

                string Json = Response.Content;
                (List<ThumbTile> Found, string Next) = await Task.Run(() => ParseGames(Json));

                if (Work.IsCancellationRequested) return;

                foreach (ThumbTile Tile in Found) Games.Add(Tile);

                GamesNext = Next;
                // The most-played list is one page: its request takes no page token, so "Load more" only fetched the same games again.
                GamesMoreButton.Visibility = GamesTerm.Length == 0 || string.IsNullOrEmpty(Next) || Found.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
                GamesStatus.Text = (GamesTerm.Length == 0 ? $"The {Plural(Games.Count, "game")} with the most players right now" : $"{Plural(Games.Count, "game")} for \"{GamesTerm}\"")
                    + (PickingGame ? "  ·  Click a game to choose it" : string.Empty);

                _ = TileImages.Load(Games.ToList(), TileImages.GameIcons, ThumbPixels, Work.Token); // all of them: this cancelled any earlier pictures still loading (those already shown are skipped)
            }
            catch (OperationCanceledException) { }
            catch (Exception x)
            {
                Program.Logger.Error($"Game search failed: {x}");

                GamesStatus.Text = $"Search failed: {x.Message}";
            }
            finally
            {
                if (!Work.IsCancellationRequested)
                {
                    GamesEmptyTitle.Text = "No games found";
                    GamesEmpty.Visibility = Games.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                }
            }
        }

        private static (List<ThumbTile>, string) ParseGames(string Json)
        {
            JObject Root = JObject.Parse(Json);
            List<ThumbTile> Found = new List<ThumbTile>();

            // "games" is the most-played list; a search groups its results, one game to a group.
            IEnumerable<JToken> Entries = Root["games"] as JArray ??
                (Root["searchResults"] as JArray)?.Where(Group => Group["contentGroupType"]?.Value<string>() == "Game").SelectMany(Group => Group["contents"] as JArray ?? new JArray()) ??
                Enumerable.Empty<JToken>();

            foreach (JToken Entry in Entries)
            {
                long PlaceId = Entry["rootPlaceId"]?.Value<long?>() ?? 0;

                if (PlaceId == 0) continue;

                long Playing = Entry["playerCount"]?.Value<long?>() ?? 0;
                double Up = Entry["totalUpVotes"]?.Value<double?>() ?? 0, Down = Entry["totalDownVotes"]?.Value<double?>() ?? 0;
                int Likes = Up > 0 ? (int)(Up / (Up + Down) * 100) : 0;

                Found.Add(new ThumbTile
                {
                    TargetId = PlaceId,
                    PictureId = Entry["universeId"]?.Value<long?>() ?? 0,
                    Name = Entry["name"]?.Value<string>() ?? PlaceId.ToString(),
                    Playing = Playing,
                    LikePercent = Likes,
                    Detail = $"{Playing:N0} playing" + (Likes > 0 ? $" · {Likes}%" : "")
                });
            }

            return (Found, Root["nextPageToken"]?.Value<string>());
        }

        #endregion

        #region Favorites tab

        // Favourites can change from any thread; one redraw covers a burst, and only while the tab has been opened.
        private void QueueFavorites()
        {
            if (Interlocked.Exchange(ref FavoritesPending, 1) == 1) return;

            Ui.Post(() =>
            {
                Interlocked.Exchange(ref FavoritesPending, 0);

                if (IsLoaded && FavoritesOpen) ShowFavorites();
            });
        }

        private void ShowFavorites()
        {
            // Tiles that are already there keep their pictures.
            Dictionary<FavoriteGame, ThumbTile> Existing = Favorites.Where(Tile => Tile.Favorite != null).ToDictionary(Tile => Tile.Favorite);

            Favorites.Clear();

            foreach (FavoriteGame Favorite in ServerList.FavoritesSnapshot())
            {
                if (!Existing.TryGetValue(Favorite, out ThumbTile Tile))
                    Tile = new ThumbTile { TargetId = Favorite.PlaceId, PictureId = Favorite.PlaceId, Favorite = Favorite };

                Tile.Name = Favorite.Title;
                Tile.Detail = string.IsNullOrEmpty(Favorite.PrivateLink) ? string.Empty : "Private server";

                Favorites.Add(Tile);
            }

            FavoritesEmpty.Visibility = Favorites.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            FavoritesStatus.Text = Favorites.Count == 0 ? string.Empty : $"{Plural(Favorites.Count, "favorite")}  ·  click one to put it in the launch panel";

            _ = TileImages.Load(Favorites.ToList(), TileImages.PlaceIcons, ThumbPixels, Restart(ref FavoritesWork).Token);
        }

        private void FavoriteList_Click(object sender, MouseButtonEventArgs e)
        {
            if (!(ItemAt<ThumbTile>(e.OriginalSource) is ThumbTile Tile) || Tile.Favorite == null) return;

            ServerList.UseFavorite(Tile.Favorite);
        }

        // The same add the Accounts page's launch panel uses (ServerList.AddFavoriteAsync), so both save a favorite the same way.
        private async Task AddFavorite(long PlaceId, string JobText, string KnownName)
        {
            FavoriteGame Added = await ServerList.AddFavoriteAsync(PlaceId, JobText, KnownName);

            if (Added == null)
            {
                MessageBox.Show($"{(string.IsNullOrWhiteSpace(KnownName) ? $"Place {PlaceId}" : KnownName)} is already a favorite.", "Favorites", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            GamesStatus.Text = UniverseStatus.Text = $"Added {Added.Title} to the favorites";
        }

        private async void FavoriteCurrent_Click(object sender, RoutedEventArgs e)
        {
            string JobText = AccountManager.State.JobId ?? string.Empty;
            LaunchLink PrivateLink = LaunchLink.Parse(JobText);

            long PlaceId;

            // A private server link carries its own place; a "VIP:" access code goes with the launch panel's place.
            if (PrivateLink?.Kind == LaunchLinkKind.PrivateServer && PrivateLink.PlaceId > 0) PlaceId = PrivateLink.PlaceId;
            else if (!TryGetLaunchPlace(out PlaceId))
            {
                MessageBox.Show("Choose a game in the launch panel on the Accounts page first.", "Favorites", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string KnownName = TryGetLaunchPlace(out long LaunchPlace) && LaunchPlace == PlaceId ? AccountManager.State.PlaceName : null;

            await AddFavorite(PlaceId, JobText, KnownName);
        }

        private void RenameFavorite_Click(object sender, RoutedEventArgs e)
        {
            ThumbTile Tile = TileOf(sender);

            if (Tile?.Favorite == null) return;

            if (ServerList.RenameFavorite(Tile.Favorite, InputDialog.Ask("Name", "Rename favorite", Tile.Name))) Tile.Name = Tile.Favorite.Title;
        }

        private void RemoveFavorite_Click(object sender, RoutedEventArgs e)
        {
            ThumbTile Tile = TileOf(sender);

            if (Tile?.Favorite == null) return;

            if (MessageBox.Show($"Remove {Tile.Name} from the favorites?", "Remove Favorite", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                ServerList.RemoveFavorite(Tile.Favorite);
        }

        #endregion

        #region Universe tab

        private async void GetUniverse_Click(object sender, RoutedEventArgs e)
        {
            string Typed = UniversePlaceBox.Text.Trim();
            long PlaceId;

            if (Typed.Length == 0 && TryGetLaunchPlace(out PlaceId)) UniversePlaceBox.Text = PlaceId.ToString();
            else if (!long.TryParse(Typed, out PlaceId)) { UniverseStatus.Text = "Enter a place ID first"; return; }

            UniverseStatus.Text = "Looking up the universe…";

            try
            {
                long UniverseId = await RobloxPlaces.GetUniverseId(PlaceId);

                if (UniverseId <= 0) { UniverseStatus.Text = $"Roblox knows no universe for place {PlaceId}"; return; }

                UniverseBox.Text = UniverseId.ToString();
                UniverseStatus.Text = $"Place {PlaceId} belongs to universe {UniverseId}";
            }
            catch (Exception x) { UniverseStatus.Text = $"Lookup failed: {x.Message}"; }
        }

        private async void ViewUniverse_Click(object sender, RoutedEventArgs e)
        {
            if (!long.TryParse(UniverseBox.Text.Trim(), out long UniverseId)) { UniverseStatus.Text = "Enter a universe ID first (or get it from a place ID)"; return; }

            CancellationTokenSource Work = Restart(ref UniverseWork);

            Places.Clear();
            PlacesEmpty.Visibility = Visibility.Collapsed;
            UniverseStatus.Text = "Loading places…";
            UniverseRootPlace = 0;
            UniverseRootName = null;

            try
            {
                long Root = await RobloxPlaces.GetRootPlace(UniverseId, Work.Token);

                if (Work.IsCancellationRequested) return;

                UniverseRootPlace = Root;

                string Cursor = string.Empty;

                do
                {
                    RestResponse Response = await ServerList.DevelopClient.ExecuteAsync(new RestRequest($"v1/universes/{UniverseId}/places?sortOrder=Asc&limit=100&cursor={Cursor}"), Work.Token);

                    if (Work.IsCancellationRequested) return;

                    if (!Response.IsSuccessful) { UniverseStatus.Text = $"Could not list the places ({(int)Response.StatusCode} {Response.StatusDescription})"; return; }

                    JObject Page = JObject.Parse(Response.Content);
                    List<ThumbTile> Found = new List<ThumbTile>();

                    if (Page["data"] is JArray Data)
                        foreach (JToken Place in Data)
                        {
                            long PlaceId = Place["id"]?.Value<long?>() ?? 0;

                            if (PlaceId == 0) continue;

                            string Name = Place["name"]?.Value<string>() ?? PlaceId.ToString();

                            if (PlaceId == Root) UniverseRootName = Name;

                            Found.Add(new ThumbTile { TargetId = PlaceId, PictureId = PlaceId, Name = Name, Detail = PlaceId == Root ? $"{PlaceId} · start place" : PlaceId.ToString() });
                        }

                    foreach (ThumbTile Tile in Found) Places.Add(Tile);

                    _ = TileImages.Load(Found, TileImages.PlaceIcons, ThumbPixels, Work.Token);

                    Cursor = Page["nextPageCursor"]?.Value<string>();
                }
                while (!string.IsNullOrEmpty(Cursor) && Places.Count < 1000);

                UniverseStatus.Text = Places.Count == 0 ? $"Universe {UniverseId} has no places Roblox will list" : $"{Plural(Places.Count, "place")} in universe {UniverseId}";
            }
            catch (OperationCanceledException) { }
            catch (Exception x)
            {
                Program.Logger.Error($"Failed to list the places of universe {UniverseId}: {x}");

                UniverseStatus.Text = $"Could not list the places: {x.Message}";
            }
            finally
            {
                if (!Work.IsCancellationRequested) PlacesEmpty.Visibility = Places.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        #endregion

        #region Outfits tab

        private async void ViewOutfits_Click(object sender, RoutedEventArgs e)
        {
            string Username = OutfitUserBox.Text.Trim();

            if (Username == string.Empty) return;

            CancellationTokenSource Work = Restart(ref OutfitsWork);

            Outfits.Clear();
            OutfitsEmpty.Visibility = Visibility.Collapsed;
            OutfitsStatus.Text = $"Looking up {Username}…";

            try
            {
                long UserId = await Task.Run(() => AccountManager.FindUserId(Username).Id);

                if (Work.IsCancellationRequested) return;

                if (UserId <= 0) { OutfitsStatus.Text = $"There is no user called {Username}"; return; }

                // 50 is the most outfits an account can save, so one page holds them all.
                RestResponse Response = await AccountManager.AvatarClient.ExecuteAsync(new RestRequest($"v1/users/{UserId}/outfits?page=1&itemsPerPage=50"), Work.Token);

                if (Work.IsCancellationRequested) return;

                if (!Response.IsSuccessful) { OutfitsStatus.Text = $"Could not list the outfits ({(int)Response.StatusCode} {Response.StatusDescription})"; return; }

                if (JObject.Parse(Response.Content)["data"] is JArray Data)
                    foreach (JToken Outfit in Data)
                    {
                        long OutfitId = Outfit["id"]?.Value<long?>() ?? 0;

                        if (OutfitId != 0) Outfits.Add(new ThumbTile { TargetId = OutfitId, PictureId = OutfitId, Name = Outfit["name"]?.Value<string>() ?? OutfitId.ToString() });
                    }

                OutfitsStatus.Text = Outfits.Count == 0 ? $"{Username} has no saved outfits" : $"{Plural(Outfits.Count, "outfit")} saved by {Username}  ·  right-click one to wear or copy it";

                _ = TileImages.Load(Outfits.ToList(), TileImages.Outfits, ThumbPixels, Work.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception x)
            {
                Program.Logger.Error($"Failed to list the outfits of {Username}: {x}");

                OutfitsStatus.Text = $"Could not list the outfits: {x.Message}";
            }
            finally
            {
                if (!Work.IsCancellationRequested) OutfitsEmpty.Visibility = Outfits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private static async Task<string> GetOutfitJson(long OutfitId)
        {
            RestResponse Response = await AccountManager.AvatarClient.ExecuteAsync(new RestRequest($"v1/outfits/{OutfitId}/details", Method.Get));

            return Response.IsSuccessful ? Response.Content : null;
        }

        private async void WearOutfit_Click(object sender, RoutedEventArgs e)
        {
            if (TileOf(sender) is ThumbTile Tile) await Wear(Tile);
        }

        private async void OutfitsTiles_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (ItemAt<ThumbTile>(e.OriginalSource) is ThumbTile Tile) await Wear(Tile);
        }

        private async Task Wear(ThumbTile Tile)
        {
            Account Wearer = NeedAccount();

            if (Wearer == null) return;

            OutfitsStatus.Text = $"Putting {Tile.Name} on {AccountManager.DisplayName(Wearer)}…";

            try
            {
                string Json = await GetOutfitJson(Tile.TargetId);

                if (Json == null) { OutfitsStatus.Text = $"Could not load the outfit {Tile.Name}"; return; }

                await Task.Run(() => Wearer.WearAvatar(Json));

                OutfitsStatus.Text = $"{AccountManager.DisplayName(Wearer)} is now wearing {Tile.Name}";
            }
            catch (Exception x) { OutfitsStatus.Text = $"Could not wear {Tile.Name}: {x.Message}"; }
        }

        private async void CopyOutfitJson_Click(object sender, RoutedEventArgs e)
        {
            if (!(TileOf(sender) is ThumbTile Tile)) return;

            string Json = await GetOutfitJson(Tile.TargetId);

            if (Json == null) { OutfitsStatus.Text = $"Could not load the outfit {Tile.Name}"; return; }

            Ui.Copy(Json);

            OutfitsStatus.Text = $"Copied {Tile.Name} as JSON";
        }

        private async void WearCustom_Click(object sender, RoutedEventArgs e)
        {
            Account Wearer = NeedAccount();

            if (Wearer == null) return;

            string Json = InputDialog.Ask("Avatar JSON", "Wear Avatar", Kind: InputKind.Block, AcceptLabel: "Wear");

            if (string.IsNullOrWhiteSpace(Json)) return;

            if (!Json.TryParseJson(out JObject _)) { MessageBox.Show("That is not valid avatar JSON.", "Wear Avatar", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }

            try
            {
                await Task.Run(() => Wearer.WearAvatar(Json));

                OutfitsStatus.Text = $"The avatar was sent to {AccountManager.DisplayName(Wearer)}";
            }
            catch (Exception x) { OutfitsStatus.Text = $"Could not wear the avatar: {x.Message}"; }
        }

        #endregion
    }
}
