using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Classes;
using RestSharp;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// The server browser, game search, favourite games, and the universe and outfit tools.
    /// This file holds the page itself and the Servers tab; the tabs that show tiles are in ServersPage.Games.cs.
    /// </summary>
    public partial class ServersPage : UserControl
    {
        // A refresh stops here. Listing everything a huge game has would take hours at Roblox's request limits and hold all of it in memory.
        private const int MaxServers = 25000;

        private readonly ObservableCollection<GameServer> Servers = new ObservableCollection<GameServer>();
        private readonly ListCollectionView ServersSorted;
        private readonly ServerOrder Order = new ServerOrder();

        private CancellationTokenSource ServerWork; // the running refresh or player search; there is only ever one
        private CancellationTokenSource RegionWork;
        private int PlaceTextPending;

        /// <summary>What Roblox's answer to a join means, by its status, when it gives no server.</summary>
        private static readonly Dictionary<int, string> RefusedJoins = new Dictionary<int, string> { [6] = "Server Full", [11] = "Server no longer available", [12] = "No Access" };

        public ServersPage()
        {
            InitializeComponent();

            string[] Arguments = Environment.GetCommandLineArgs(); // "-tab Favorites" (with "-page Servers") opens straight to a tab
            string Wanted = Arguments.SkipWhile(Each => !Each.Equals("-tab", StringComparison.OrdinalIgnoreCase)).ElementAtOrDefault(1);

            if (Wanted != null && Tabs.Items.OfType<TabItem>().FirstOrDefault(Each => Wanted.Equals(Each.Tag as string, StringComparison.OrdinalIgnoreCase)) is TabItem Asked) Tabs.SelectedItem = Asked;

            ServersSorted = new ListCollectionView(Servers);
            ServersView.ItemsSource = ServersSorted;

            InitializeTiles();

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        // The page only listens to the rest of the app while it is on screen, and nothing keeps downloading after it is left.
        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            AccountManager.State.PropertyChanged += State_PropertyChanged;
            ServerList.FavoritesChanged += QueueFavorites;

            ThumbPixels = (int)Math.Min(150, Math.Ceiling(104 * VisualTreeHelper.GetDpi(this).DpiScaleX));

            RefillTilePictures();
            ShowPlace();

            if (FavoritesOpen) ShowFavorites();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            AccountManager.State.PropertyChanged -= State_PropertyChanged;
            ServerList.FavoritesChanged -= QueueFavorites;

            ServerWork?.Cancel();
            RegionWork?.Cancel();

            CancelTileWork();
            ForgetPictures.Start();
            PickingGame = false;
        }

        private bool FavoritesOpen => Tabs != null && ReferenceEquals(Tabs.SelectedItem, TabFavorites);

        private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(e.OriginalSource is TabControl)) return; // the lists inside the tabs raise this event too

            if (FavoritesOpen && IsLoaded) ShowFavorites();
        }

        #region Shared helpers

        /// <summary>The place in the launch panel, which may be typed as an id, a game link or the name of a recent game.</summary>
        private static bool TryGetLaunchPlace(out long PlaceId) => AccountManager.State.TryGetPlace(out PlaceId);

        /// <summary>The place the Servers tab works on: the "other place" box when it is filled in, otherwise the launch panel's.</summary>
        private bool TryGetListedPlace(out long PlaceId)
        {
            if (TryGetOtherPlace(out PlaceId)) return true;
            if (TryGetLaunchPlace(out PlaceId)) return true;

            MessageBox.Show("Choose a game in the launch panel on the Accounts page (or type a place ID in the \"Other place ID\" box) first.", "Servers", MessageBoxButtons.OK, MessageBoxIcon.Information);

            return false;
        }

        /// <summary>The place in the "Other place ID" box, when there is one.</summary>
        private bool TryGetOtherPlace(out long PlaceId)
        {
            string Typed = OtherPlaceBox.Text.Trim();

            PlaceId = 0;

            return Typed.Length > 3 && long.TryParse(Typed, NumberStyles.None, CultureInfo.InvariantCulture, out PlaceId);
        }

        /// <summary>The one selected account, or null after telling the user to select one.</summary>
        private static Account NeedAccount()
        {
            if (AccountManager.PickedAccount == null)
                MessageBox.Show("Select one account on the Accounts page first.", "Servers", MessageBoxButtons.OK, MessageBoxIcon.Information);

            return AccountManager.PickedAccount;
        }

        /// <summary>The row (or tile) a mouse event happened on, or null when it was on empty space or a scroll bar.</summary>
        private static T ItemAt<T>(object Source) where T : class
        {
            DependencyObject Node = Source as DependencyObject;

            while (Node != null && !(Node is ListViewItem))
                Node = Node is Visual ? VisualTreeHelper.GetParent(Node) : LogicalTreeHelper.GetParent(Node);

            return (Node as ListViewItem)?.DataContext as T;
        }

        // A list's menu only makes sense on one of its rows.
        private void List_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            if (((ListView)sender).SelectedItem == null) e.Handled = true;
        }

        // The first column of a list with columns takes whatever width the others leave.
        private void Grid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!(sender is ListView List) || !(List.View is GridView Grid) || Grid.Columns.Count == 0) return;

            double Free = List.ActualWidth - Grid.Columns.Skip(1).Sum(Each => Each.ActualWidth) - SystemParameters.VerticalScrollBarWidth - 14;

            if (Free > 0) Grid.Columns[0].Width = Math.Max(160, Free);
        }

        private static string Plural(int Count, string Noun) => $"{Count:N0} {Noun}{(Count == 1 ? "" : "s")}";

        #endregion

        #region Servers tab

        private void State_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(LaunchState.PlaceId) && e.PropertyName != nameof(LaunchState.PlaceName)) return;

            // The place name arrives from whichever thread looked it up, and typing changes the id on every key.
            if (Interlocked.Exchange(ref PlaceTextPending, 1) == 1) return;

            Ui.Post(() =>
            {
                Interlocked.Exchange(ref PlaceTextPending, 0);

                ShowPlace();
            });
        }

        private void ShowPlace()
        {
            string Id = AccountManager.State.PlaceId, Name = AccountManager.State.PlaceName;

            ServersPlaceText.Text = string.IsNullOrWhiteSpace(Id) ? "No place in the launch panel" : string.IsNullOrEmpty(Name) ? $"Launch panel place: {Id}" : $"Launch panel place: {Name} ({Id})";
        }

        private void ShowServerCount(string Note = null)
        {
            ServersEmpty.Visibility = Servers.Count == 0 && ServerWork == null ? Visibility.Visible : Visibility.Collapsed;
            ServersStatus.Text = Note ?? (Servers.Count == 0 ? string.Empty : Plural(Servers.Count, "server"));
        }

        private CancellationTokenSource BeginServerWork()
        {
            RegionWork?.Cancel();

            ServerWork = new CancellationTokenSource();

            RefreshButton.Content = "Cancel";
            FindPlayerButton.IsEnabled = false;
            ServersEmpty.Visibility = Visibility.Collapsed;

            return ServerWork;
        }

        private void EndServerWork(CancellationTokenSource Work)
        {
            if (ReferenceEquals(ServerWork, Work)) ServerWork = null;

            Work.Dispose();

            RefreshButton.Content = "Refresh";
            FindPlayerButton.IsEnabled = true;
        }

        /// <summary>Enter in any of the page's boxes does what the button beside it does.</summary>
        private void Box_KeyDown(object Box, KeyEventArgs Pressed)
        {
            if (Pressed.Key != Key.Enter) return;

            if (Box == GameSearchBox) GameSearch_Click(Box, Pressed);
            else if (Box == UniversePlaceBox) GetUniverse_Click(Box, Pressed);
            else if (Box == UniverseBox) ViewUniverse_Click(Box, Pressed);
            else if (Box == OutfitUserBox) ViewOutfits_Click(Box, Pressed);
            else if (ServerWork != null) return; // the button would cancel what is running
            else if (Box == OtherPlaceBox) Refresh_Click(Box, Pressed);
            else FindPlayer_Click(Box, Pressed);
        }

        /// <summary>Lists the place's servers, a page at a time. The button cancels while something is already being listed or searched.</summary>
        private async void Refresh_Click(object sender, RoutedEventArgs e)
        {
            if (ServerWork != null) { ServerWork.Cancel(); return; }
            if (!TryGetListedPlace(out long PlaceId)) return;

            Account Viewer = AccountManager.PickedAccount;
            CancellationTokenSource Work = BeginServerWork();
            string Note = null;

            Servers.Clear();
            Publish(PlaceId);
            ServersStatus.Text = "Loading servers…";

            try
            {
                string Error = await PublicServers.ForEachPage(ListQuery(PlaceId, Viewer ?? AccountManager.AnySignedIn, "Asc"), Page =>
                {
                    foreach (GameServer Each in Page.Servers.Take(MaxServers - Servers.Count))
                    {
                        if (Each == null) continue;

                        Each.PlayerTokens = null; // only a player search needs them, and they are most of what a server takes in memory

                        Servers.Add(Each);
                    }

                    Publish(PlaceId);

                    if (Servers.Count >= MaxServers) { Note = $"Stopped at {Plural(MaxServers, "server")}"; return false; }

                    ServersStatus.Text = $"{Plural(Servers.Count, "server")}, loading more…";

                    return true;
                }, Work.Token);

                if (Error != null)
                {
                    Program.Logger.Warn($"Listing the servers of {PlaceId} stopped: {Error}");

                    if (Servers.Count == 0) Note = $"Could not list the servers of {PlaceId} ({Error})";
                }

                if (Viewer != null) await ListPrivateServers(PlaceId, Viewer, Work.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception x)
            {
                Program.Logger.Error($"Listing the servers of {PlaceId} failed: {x.Message}");
                Note = $"Could not list the servers: {x.Message}";
            }
            finally
            {
                EndServerWork(Work);
                ShowServerCount(Note);
            }
        }

        /// <summary>Puts the private servers the account can see above the public ones, in the order Roblox gives them.</summary>
        private async Task ListPrivateServers(long PlaceId, Account Viewer, CancellationToken Token)
        {
            ServerQuery Query = ListQuery(PlaceId, Viewer, "Asc");

            Query.Private = true;
            Query.Limit = 25;
            Query.AcceptJson = true;

            int Above = 0;

            string Error = await PublicServers.ForEachPage(Query, Page =>
            {
                foreach (GameServer Each in Page.Servers)
                {
                    if (Each == null) continue;

                    Each.IsPrivate = true;
                    Servers.Insert(Above++, Each);
                }

                Publish(PlaceId);

                return true;
            }, Token);

            if (Error != null) Program.Logger.Warn($"Listing the private servers of {PlaceId} stopped: {Error}");
        }

        /// <summary>Gives the rest of the app what is listed now. As a copy, since the web API reads it while more is being listed here.</summary>
        private void Publish(long PlaceId)
        {
            ServerList.Listed = Servers.ToArray();
            ServerList.ListedPlace = PlaceId;
        }

        /// <summary>
        /// A server list request for this page: up to 10 tries when Roblox limits requests, counting the wait down in the status line.
        /// Null SortOrder leaves it to Roblox.
        /// </summary>
        private ServerQuery ListQuery(long PlaceId, Account Viewer, string SortOrder) => new ServerQuery
        {
            PlaceId = PlaceId,
            SortOrder = SortOrder,
            Viewer = Viewer,
            RateLimitAttempts = 10,
            RateLimitWait = Left => ServersStatus.Text = (Servers.Count > 0 ? Plural(Servers.Count, "server") + ". " : "") + $"Roblox is limiting requests, continuing in {Left}s…"
        };

        private void ServerHeader_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is GridViewColumnHeader Header) || !(Header.Tag is string Column)) return;

            // Click cycles a column through ascending, descending and back to the order Roblox listed them in.
            if (Order.Column != Column) { Order.Column = Column; Order.Descending = false; }
            else if (!Order.Descending) Order.Descending = true;
            else Order.Column = null;

            foreach (GridViewColumn Each in ((GridView)ServersView.View).Columns)
                if (Each.Header is GridViewColumnHeader Other && Other.Tag is string Name)
                {
                    string Title = ((string)Other.Content).TrimEnd(' ', '▲', '▼');

                    Other.Content = Name == Order.Column ? $"{Title} {(Order.Descending ? '▼' : '▲')}" : Title;
                }

            ServersSorted.CustomSort = Order.Column == null ? null : Order;
        }

        private void ServersView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (ItemAt<GameServer>(e.OriginalSource) is GameServer Server) Use(Server);
        }

        private void UseServer_Click(object sender, RoutedEventArgs e)
        {
            if (ServersView.SelectedItem is GameServer Server) Use(Server);
        }

        /// <summary>
        /// True when the listed servers belong to a place of the game other than its main one (the "Other place ID" box),
        /// with the main place in the launch panel. A public server there is not launched into directly: the account is
        /// booked into it, and lands there when it joins the main place.
        /// </summary>
        private bool ListedIsOtherPlace(out long Listed)
        {
            Listed = ServerList.ListedPlace;

            if (!TryGetOtherPlace(out long Other) || Other != Listed) return false;

            return TryGetLaunchPlace(out long Main) && Main != Listed;
        }

        /// <summary>Makes the launch panel's place the one the listed servers belong to, unless it already is.</summary>
        private static void UseListedPlace(long Listed)
        {
            if (Listed > 0 && !(TryGetLaunchPlace(out long Current) && Current == Listed)) AccountManager.State.PlaceId = Listed.ToString();
        }

        /// <summary>False, after telling the user, for one with neither an id nor an access code: launching that would end up in any public server.</summary>
        private static bool CanBeJoined(GameServer Server)
        {
            if (Server.JoinsByAccessCode || !string.IsNullOrEmpty(Server.JobId)) return true;

            MessageBox.Show("Roblox did not say how to join this server.", "Servers", MessageBoxButtons.OK, MessageBoxIcon.Warning);

            return false;
        }

        private async void Use(GameServer Server)
        {
            if (!CanBeJoined(Server)) return;

            bool Vip = Server.JoinsByAccessCode;

            if (!Vip && ListedIsOtherPlace(out long Listed))
            {
                // As Join Server does: book the selected accounts into the server, and leave the main place to be launched.
                List<Account> Joiners = AccountManager.PickedAccounts.ToList();

                if (Joiners.Count == 0)
                {
                    MessageBox.Show("This server is in another place of the game, which cannot be launched into directly. Select the accounts that should join it on the Accounts page first: they are booked into the server, then land there when they launch the game.", "Servers", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                AccountManager.State.JobId = string.Empty;
                ServersStatus.Text = $"Booking {Plural(Joiners.Count, "account")} into this server…";

                string JobId = Server.JobId;
                List<string> Problems = await Task.Run(() =>
                {
                    List<string> Failed = new List<string>();

                    foreach (Account Joiner in Joiners)
                    {
                        (bool Booked, string Result) = Joiner.BookServer(Listed, JobId);

                        if (!Booked) Failed.Add($"{AccountManager.DisplayName(Joiner)}: {Result}");
                    }

                    return Failed;
                });

                if (Problems.Count > 0) MessageBox.Show(string.Join("\n\n", Problems), "Servers", MessageBoxButtons.OK, MessageBoxIcon.Warning);

                ServersStatus.Text = Problems.Count == Joiners.Count
                    ? "No account could be booked into this server"
                    : $"{Plural(Joiners.Count - Problems.Count, "account")} set to join this server. Launch the game from the launch panel now";

                return;
            }

            // A server, private or not, goes with the place it was listed for.
            UseListedPlace(ServerList.ListedPlace);

            AccountManager.State.JobId = Vip ? "VIP:" + Server.AccessCode : Server.JobId;

            ServersStatus.Text = "Server put in the launch panel";
        }

        private void CopyJobId_Click(object sender, RoutedEventArgs e)
        {
            if (ServersView.SelectedItem is GameServer Server) Ui.Copy(Server.JobId);
        }

        private async void JoinServer_Click(object sender, RoutedEventArgs e)
        {
            if (!(ServersView.SelectedItem is GameServer Server) || !(NeedAccount() is Account Joiner)) return;

            bool ByCode = Server.JoinsByAccessCode;

            if (!CanBeJoined(Server)) return;

            if (!ByCode && ListedIsOtherPlace(out long Listed))
            {
                (bool Booked, string Answer) = await Task.Run(() => Joiner.BookServer(Listed, Server.JobId));

                if (Booked) ServersStatus.Text = $"{AccountManager.DisplayName(Joiner)} is set to join this server";
                else MessageBox.Show(Answer, "Servers", MessageBoxButtons.OK, MessageBoxIcon.Warning);

                return;
            }

            long PlaceId = ServerList.ListedPlace; // not the launch panel's: a private server's code only works for its own place

            if (PlaceId <= 0 || !AccountManager.FitsOrAsk(new List<Account> { Joiner })) return;

            Joiner.LaunchedByUserAt = AccountManager.Resume();

            string Result = await Task.Run(() => Joiner.JoinServer(PlaceId, ByCode ? Server.AccessCode : Server.JobId, false, ByCode));

            if (Result != "Success") MessageBox.Show(Result, "Servers", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private const int RegionsAtOnce = 16; // more than this and Roblox starts refusing
        private const string RegionLoading = "Loading", RegionFailed = "Failed";

        private List<GameServer> RegionRows = new List<GameServer>(); // what RegionWork is about

        /// <summary>Looks up where the selected server and the ones below it are, and how far away.</summary>
        private async void LoadRegion_Click(object sender, RoutedEventArgs e)
        {
            if (!(ServersView.SelectedItem is GameServer First)) return;

            Account Viewer = AccountManager.PickedAccount ?? AccountManager.AnySignedIn;

            if (Viewer == null)
            {
                MessageBox.Show("Select an account on the Accounts page first. Roblox only tells a signed-in account where a server is.", "Servers", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            RegionWork?.Cancel();
            ForgetLoading();

            CancellationTokenSource Work = RegionWork = new CancellationTokenSource();
            List<GameServer> Rows = RegionRows = ServersSorted.Cast<GameServer>().SkipWhile(Each => Each != First).Take(RegionsAtOnce).ToList();
            RegionLookup Lookup = new RegionLookup(Viewer, ServerList.ListedPlace, TryGetLaunchPlace(out long Main) && Main != ServerList.ListedPlace ? Main : 0, Work.Token);

            foreach (GameServer Each in Rows)
                if (!Each.RegionKnown) SetRegion(Each, RegionLoading);

            await Task.Run(() => LoadRegions(Rows, Lookup));

            if (ReferenceEquals(RegionWork, Work))
            {
                ForgetLoading(); // cancelled halfway
                RegionWork = null;
                RegionRows = new List<GameServer>();
            }

            Work.Dispose();
        }

        private void ForgetLoading()
        {
            foreach (GameServer Each in RegionRows)
                if (Each.Region == RegionLoading) SetRegion(Each, string.Empty);
        }

        private static void SetRegion(GameServer Row, string Text)
        {
            Row.Region = Text;
            Row.NotifyChanged();
        }

        /// <summary>What every server of one lookup needs. Main is the game's main place when the servers are in another place of it, else 0.</summary>
        private sealed record RegionLookup(Account Viewer, long PlaceId, long Main, CancellationToken Token)
        {
            public readonly string Address = Setting("IPApiLink", AccountManager.DefaultRegionLookup), Format = Setting("ServerRegionFormat", AccountManager.DefaultRegionFormat);

            private static string Setting(string Name, string Otherwise) => AccountManager.General.Get(Name) is string Saved && !string.IsNullOrWhiteSpace(Saved) ? Saved : Otherwise;
        }

        /// <summary>One server after another. Never throws: a server that fails says so in its row, and the rest go on.</summary>
        private static async Task LoadRegions(List<GameServer> Rows, RegionLookup Lookup)
        {
            try
            {
                if (!Lookup.Viewer.TryFetchToken(out _)) throw new InvalidOperationException("Roblox gave the account no security token");

                // Roblox only tells about a server in another place of the game to someone who is on the way there
                if (Lookup.Main > 0) await AskToJoin(Lookup, "v1/join-game", new { placeId = Lookup.Main });
            }
            catch (OperationCanceledException) when (Lookup.Token.IsCancellationRequested) { return; }
            catch (Exception x)
            {
                Program.Logger.Error($"Could not look up server regions: {x.Message}");

                foreach (GameServer Each in Rows)
                    if (Each.Region == RegionLoading && !Lookup.Token.IsCancellationRequested) SetRegion(Each, RegionFailed);

                return;
            }

            foreach (GameServer Each in Rows)
                try
                {
                    Lookup.Token.ThrowIfCancellationRequested();

                    if (!Each.RegionKnown || string.IsNullOrEmpty(Each.Address)) await ResolveRegion(Each, Lookup);
                    if (!string.IsNullOrEmpty(Each.Address)) await Ping(Each, Lookup.Token);
                }
                catch (OperationCanceledException) when (Lookup.Token.IsCancellationRequested) { return; }
                catch (Exception x)
                {
                    Program.Logger.Error($"Could not look up the region of server {Each.JobId}: {x.Message}");

                    if (!Each.RegionKnown) SetRegion(Each, RegionFailed);
                }
        }

        private static async Task<RestResponse> AskToJoin(RegionLookup Lookup, string Path, object Body)
        {
            RestResponse Answer = await AccountManager.GameJoinClient.ExecuteAsync(Lookup.Viewer.MakeRequest(Path, Method.Post).AddHeader("Content-Type", "application/json").AddJsonBody(Body), Lookup.Token);

            Lookup.Token.ThrowIfCancellationRequested();

            return Answer;
        }

        /// <summary>Asks Roblox for the server's address, as a client does before it joins (nothing is launched), then looks up where that is.</summary>
        private static async Task ResolveRegion(GameServer Row, RegionLookup Lookup)
        {
            RestResponse Answer;

            if (Row.JoinsByAccessCode) Answer = await AskToJoin(Lookup, "v1/join-private-game", new { placeId = Lookup.PlaceId, accessCode = Row.AccessCode, linkCode = "" });
            else if (string.IsNullOrEmpty(Row.JobId)) { SetRegion(Row, "No job id"); return; }
            else if (Lookup.Main > 0) Answer = await AskToJoin(Lookup, "v1/join-game-instance", new { gameId = Row.JobId, placeId = Lookup.PlaceId, isTeleport = true });
            else Answer = await AskToJoin(Lookup, "v1/join-game-instance", new { gameId = Row.JobId, placeId = Lookup.PlaceId });

            if (Answer.StatusCode == 0) throw new HttpRequestException($"Roblox could not be reached: {Answer.ErrorMessage}");
            if (Answer.StatusCode != HttpStatusCode.OK) { SetRegion(Row, Answer.StatusCode.ToString()); return; }
            if (!Answer.Content.TryParseJson(out JObject Reply) || Reply == null) throw new HttpRequestException("Roblox's answer could not be read"); // it holds tickets to join with, so it is never logged

            (string Address, string Port, string Problem) = ServerAddress(Reply);

            if (Address == null) { SetRegion(Row, Problem); return; }

            if (!Lookup.Address.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || !Lookup.Address.Contains("<ip>")) // over http, anyone on the network could read or change it
            {
                SetRegion(Row, "Region lookup needs an https:// address with <ip> in it");
                return;
            }

            // One that stops halfway must not hold up the servers after this one: the client's own limit ends with the headers
            using CancellationTokenSource Limit = CancellationTokenSource.CreateLinkedTokenSource(Lookup.Token);

            Limit.CancelAfter(TimeSpan.FromSeconds(15));

            using HttpResponseMessage Found = await Http.Client.GetAsync(Lookup.Address.Replace("<ip>", Uri.EscapeDataString(Address)), HttpCompletionOption.ResponseHeadersRead, Limit.Token);

            Found.EnsureSuccessStatusCode();
            await Found.Content.LoadIntoBufferAsync(256 * 1024, Limit.Token); // more than that is no answer about one address

            JObject Where = JObject.Parse(await Found.Content.ReadAsStringAsync(Limit.Token));

            AddOlderNames(Where);
            Where["address"] = Address;
            Where["port"] = Port;

            Row.Address = Address;
            Row.RegionKnown = true;
            SetRegion(Row, Short(FillIn(Lookup.Format, Where)));
        }

        /// <summary>The public address in Roblox's answer to a join, or a null Address with what to show instead.</summary>
        private static (string Address, string Port, string Problem) ServerAddress(JObject Reply)
        {
            JObject Script = Reply["joinScript"] as JObject;
            string Address = EndpointField(Script, "MachineAddress");

            if (string.IsNullOrEmpty(Address))
            {
                string Message = Reply["message"] is JValue { Type: JTokenType.String } Said && ((string)Said).Length > 0 ? (string)Said : "Error:";
                string Status = Reply["status"] is JValue { Type: not JTokenType.Null } Given ? Given.ToString(CultureInfo.InvariantCulture) : "?";

                return (null, null, $"{Message} {(int.TryParse(Status, NumberStyles.Integer, CultureInfo.InvariantCulture, out int Number) && RefusedJoins.TryGetValue(Number, out string Reason) ? Reason : Status)}");
            }

            if (IsPublicAddress(Address)) return (Address.Trim(), EndpointField(Script, "ServerPort"), null);

            // Often it is one inside Roblox's own network, which says nothing about where that is
            foreach (string List in new[] { "UdmuxEndpoints", "ServerConnections" })
                if (Script[List] is JArray Others)
                    foreach (JToken Other in Others)
                        if (EndpointField(Other, "Address") is string Outside && IsPublicAddress(Outside)) return (Outside.Trim(), EndpointField(Other, "Port"), null);

            return (null, null, "Unknown (Roblox gave no public address)");
        }

        /// <summary>Region formats saved when another service was used have that one's names in them.</summary>
        private static void AddOlderNames(JObject Where)
        {
            void Add(string Name, JToken Value) { if (Value != null && Where[Name] == null) Where[Name] = Value.DeepClone(); }

            Add("countryCode", Where["country_code"]);
            Add("regionName", Where["region"]);
            Add("lat", Where["latitude"]);
            Add("lon", Where["longitude"]);

            if (Where["connection"] is JObject Provider)
            {
                Add("isp", Provider["isp"]);
                Add("org", Provider["org"]);
            }

            if (Where["timezone"] is JObject Zone) Where["timezone"] = Zone["id"]?.DeepClone();
        }

        /// <summary>Puts each field in place of its name between "&lt;" and "&gt;", in one go: a value that looks like a name stays as it is.</summary>
        private static string FillIn(string Format, JObject Fields) => Regex.Replace(Format, "<([^<>]+)>", Name =>
            Fields[Name.Groups[1].Value] is JValue { Value: not null } Field && Field.ToString(CultureInfo.InvariantCulture) is { Length: > 0 } Text ? Text : "?");

        /// <summary>One line that fits the table, whatever the service sent.</summary>
        private static string Short(string Text)
        {
            const int Longest = 200;

            return Regex.Replace(Text.Length > Longest ? Text.Substring(0, Longest) + "…" : Text, @"\p{Cc}+", " ");
        }

        private static async Task Ping(GameServer Row, CancellationToken Token)
        {
            if (!IPAddress.TryParse(Row.Address, out IPAddress Address)) return;

            using Ping Sender = new Ping();

            for (int Try = 0; Try < 5; Try++)
                try
                {
                    PingReply Reply = await Sender.SendPingAsync(Address, TimeSpan.FromMilliseconds(400), cancellationToken: Token);

                    if (Reply.Status != IPStatus.Success) continue;

                    Row.PingMs = (int)Math.Max(1, Reply.RoundtripTime); // 0 shows as nothing
                    Row.NotifyChanged();

                    return;
                }
                catch (PingException) { } // no network just now
        }

        private static string EndpointField(JToken Endpoint, string Name) =>
            (Endpoint as JObject)?.Properties().FirstOrDefault(Each => string.Equals(Each.Name, Name, StringComparison.OrdinalIgnoreCase))?.Value?.ToString();

        /// <summary>False for an address that only means something inside a private network: 10/8, 172.16/12, 192.168/16, 100.64/10 (carrier NAT), loopback, link-local and their IPv6 equivalents.</summary>
        private static bool IsPublicAddress(string Text)
        {
            if (string.IsNullOrWhiteSpace(Text) || !IPAddress.TryParse(Text.Trim(), out IPAddress Address)) return false;

            if (Address.IsIPv4MappedToIPv6) Address = Address.MapToIPv4();

            if (IPAddress.IsLoopback(Address) || Address.Equals(IPAddress.Any) || Address.Equals(IPAddress.IPv6Any)) return false;

            if (Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                byte First = Address.GetAddressBytes()[0];

                return !(Address.IsIPv6LinkLocal || Address.IsIPv6SiteLocal || (First & 0xFE) == 0xFC); // fc00::/7 is private
            }

            byte[] Bytes = Address.GetAddressBytes();

            return !(Bytes[0] == 10
                || (Bytes[0] == 172 && Bytes[1] >= 16 && Bytes[1] <= 31)
                || (Bytes[0] == 192 && Bytes[1] == 168)
                || (Bytes[0] == 100 && Bytes[1] >= 64 && Bytes[1] <= 127)
                || (Bytes[0] == 169 && Bytes[1] == 254)
                || Bytes[0] == 0);
        }

        /// <summary>
        /// Finds the server a player is in. Roblox doesn't say who is in a server, but it does give the pictures of their avatars,
        /// so the player's own picture is looked for in each.
        /// </summary>
        private async void FindPlayer_Click(object sender, RoutedEventArgs e)
        {
            string Wanted = FindPlayerBox.Text.Trim();

            if (ServerWork != null || Wanted.Length == 0 || !TryGetListedPlace(out long PlaceId)) return;

            CancellationTokenSource Work = BeginServerWork();
            string Note = null;

            ServersStatus.Text = $"Looking up {Wanted}…";

            try
            {
                (string Headshot, string Problem) = await Task.Run(() => GetHeadshot(Wanted)).WaitAsync(Work.Token); // cancelled at once: what was asked ends by itself

                Work.Token.ThrowIfCancellationRequested();

                if (Headshot == null)
                {
                    MessageBox.Show(Problem, "Find player", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }

                ServerQuery Query = ListQuery(PlaceId, AccountManager.PickedAccount ?? AccountManager.AnySignedIn, null);

                Query.PageDelay = TimeSpan.FromMilliseconds(750); // each page also takes several picture requests

                GameServer Found = null;
                int Searched = 0;

                string Error = await PublicServers.ForEachPage(Query, async Page =>
                {
                    Page.Servers.RemoveAll(Each => Each == null);

                    Found = await MatchPlayer(Page.Servers, Headshot, Work.Token);
                    Searched += Page.Servers.Count;

                    ServersStatus.Text = $"Searched {Plural(Searched, "server")} for {Wanted}…";

                    return Found == null;
                }, Work.Token);

                if (Found != null)
                {
                    Found.PlayerTokens = null;

                    Servers.Clear();
                    Servers.Add(Found);
                    Publish(PlaceId);

                    ServersView.SelectedItem = Found;
                    Note = $"{Wanted} is in this server";
                }
                else Note = Error != null ? $"Could not search the servers of {PlaceId} ({Error})" : $"{Wanted} was not found in {Plural(Searched, "public server")}";
            }
            catch (OperationCanceledException) { }
            catch (Exception x)
            {
                Program.Logger.Error($"Searching the servers of {PlaceId} failed: {x.Message}");
                Note = $"The search failed: {x.Message}";
            }
            finally
            {
                EndServerWork(Work);
                ShowServerCount(Note);
            }
        }

        /// <summary>The address of a player's avatar picture, or why there is none. Asks Roblox and waits, so not on the interface thread.</summary>
        private static (string Headshot, string Error) GetHeadshot(string Username)
        {
            long UserId = AccountManager.FindUserId(Username).Id;

            if (UserId < 0) return (null, $"Failed to get the user ID of {Username}");

            // The size and format MatchPlayer asks for as well: the addresses are only the same when the pictures are
            RestResponse Answer = Thumbnails.Client.Execute(Thumbnails.Request(Thumbnails.Headshots, new[] { UserId }, "48x48", "png", Circular: null));

            if (Answer.StatusCode != HttpStatusCode.OK) return (null, $"Failed to get the avatar picture of {Username}\n\n{Answer.StatusCode}: {Answer.Content}");

            string Picture = JsonConvert.DeserializeObject<PlayerPictures>(Answer.Content)?.Pictures?.FirstOrDefault()?.Link;

            return string.IsNullOrEmpty(Picture) ? (null, $"{Username} has no avatar picture to search for yet") : (Picture, null);
        }

        /// <summary>Asks for the avatar pictures of everyone in a page of servers, 100 players per request, and returns the server holding the wanted one.</summary>
        private static async Task<GameServer> MatchPlayer(List<GameServer> Page, string Headshot, CancellationToken Cancel)
        {
            Dictionary<string, GameServer> Waiting = new Dictionary<string, GameServer>(PlayersAtOnce); // where each player token is from

            foreach (GameServer Server in Page)
                foreach (string Token in Server.PlayerTokens ?? new List<string>())
                {
                    if (string.IsNullOrEmpty(Token)) continue;

                    Waiting[Token] = Server;

                    if (Waiting.Count == PlayersAtOnce)
                    {
                        if (await WhoHas(Waiting, Headshot, Cancel) is GameServer Found) return Found;

                        Waiting.Clear();
                    }
                }

            return Waiting.Count > 0 ? await WhoHas(Waiting, Headshot, Cancel) : null;
        }

        private const int PlayersAtOnce = 100; // the most Roblox takes in one request

        /// <summary>The server of the player with this picture, or null when it is none of these players or Roblox keeps refusing.</summary>
        private static async Task<GameServer> WhoHas(Dictionary<string, GameServer> Players, string Headshot, CancellationToken Cancel)
        {
            object[] Questions = Players.Keys.Select(PlayerPicture.Question).ToArray();

            for (int TriesLeft = 4; TriesLeft > 0; TriesLeft--)
            {
                RestResponse Answer = await Thumbnails.Client.ExecuteAsync(new RestRequest("v1/batch", Method.Post).AddJsonBody(Questions), Cancel);

                Cancel.ThrowIfCancellationRequested();

                if (Answer.StatusCode is HttpStatusCode.OK)
                {
                    string AskedAs = JsonConvert.DeserializeObject<PlayerPictures>(Answer.Content)?.Pictures?.Find(Each => Each.Link == Headshot)?.AskedAs;

                    return AskedAs == null ? null : Players.FirstOrDefault(Each => PlayerPicture.IdFor(Each.Key) == AskedAs).Value;
                }

                await Task.Delay(2000, Cancel); // most likely rate limited
            }

            return null;
        }

        /// <summary>Orders the server list by the clicked column.</summary>
        private sealed class ServerOrder : IComparer
        {
            public string Column;
            public bool Descending;

            public int Compare(object First, object Second)
            {
                GameServer A = (GameServer)First, B = (GameServer)Second;
                int Result;

                switch (Column)
                {
                    case "playing": Result = A.PlayerCount.CompareTo(B.PlayerCount); break;
                    case "ping": Result = A.PingMs.CompareTo(B.PingMs); break;
                    case "region": Result = string.Compare(A.Region, B.Region, StringComparison.OrdinalIgnoreCase); break;
                    case "type": Result = string.Compare(A.Kind, B.Kind, StringComparison.Ordinal); break;
                    default: Result = string.Compare(A.JobId, B.JobId, StringComparison.Ordinal); break;
                }

                return Descending ? -Result : Result;
            }
        }

        #endregion
    }
}
