using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Classes;
using RestSharp;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Net;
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

        private readonly ObservableCollection<ServerData> Servers = new ObservableCollection<ServerData>();
        private readonly ListCollectionView ServersSorted;
        private readonly ServerOrder Order = new ServerOrder();

        private CancellationTokenSource ServerWork; // the running refresh or player search; there is only ever one
        private CancellationTokenSource RegionWork;
        private int PlaceTextPending;

        private static readonly Dictionary<int, string> JoinErrors = new Dictionary<int, string>
        {
            { 6, "Server Full" },
            { 11, "Server no longer available" },
            { 12, "No Access" }
        };

        public ServersPage()
        {
            InitializeComponent();

            string[] Arguments = Environment.GetCommandLineArgs(); // "-tab Favorites" (with "-page Servers") opens straight to a tab
            int Flag = Array.FindIndex(Arguments, Argument => string.Equals(Argument, "-tab", StringComparison.OrdinalIgnoreCase));

            if (Flag >= 0 && Flag + 1 < Arguments.Length)
                foreach (TabItem Tab in Tabs.Items)
                    if (string.Equals(Tab.Tag as string, Arguments[Flag + 1], StringComparison.OrdinalIgnoreCase))
                        Tabs.SelectedItem = Tab;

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

            MessageBox.Show("Enter a place ID in the launch panel on the Accounts page (or in the \"Other place ID\" box) first.", "Servers", MessageBoxButtons.OK, MessageBoxIcon.Information);

            return false;
        }

        private bool TryGetOtherPlace(out long PlaceId)
        {
            string Other = OtherPlaceBox.Text.Trim();

            PlaceId = 0;

            return Other.Length > 3 && long.TryParse(Other, out PlaceId);
        }

        /// <summary>The one selected account, or null after telling the user to select one.</summary>
        private static Account NeedAccount()
        {
            if (AccountManager.SelectedAccount == null)
                MessageBox.Show("Select one account on the Accounts page first.", "Servers", MessageBoxButtons.OK, MessageBoxIcon.Information);

            return AccountManager.SelectedAccount;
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

        private void OtherPlaceBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && ServerWork == null) Refresh_Click(sender, e);
        }

        private void FindPlayerBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && ServerWork == null) FindPlayer_Click(sender, e);
        }

        private async void Refresh_Click(object sender, RoutedEventArgs e)
        {
            if (ServerWork != null) { ServerWork.Cancel(); return; }

            if (!TryGetListedPlace(out long PlaceId)) return;

            CancellationTokenSource Work = BeginServerWork();
            string Note = null;

            ServerList.CurrentPlaceID = PlaceId;
            ServerList.servers.Clear();
            Servers.Clear();

            try
            {
                // A signed-in request is allowed far more often than an anonymous one, and private servers are only listed for their account.
                Account Viewer = AccountManager.SelectedAccount ?? AccountManager.LastValidAccount, Owner = AccountManager.SelectedAccount;
                string Cursor = null;

                ServersStatus.Text = "Loading servers…";

                do
                {
                    string Path = $"v1/games/{PlaceId}/servers/public?sortOrder=Asc&limit=100" + (Cursor == null ? "" : "&cursor=" + Cursor);
                    ServersInfo Page = await FetchServers(() => Viewer == null ? new RestRequest(Path) : Viewer.MakeRequest(Path), Work.Token);

                    if (Page?.data == null) { Note = Servers.Count == 0 ? $"Could not list the servers of {PlaceId} ({LastServerError})" : null; break; }

                    foreach (ServerData Server in Page.data)
                    {
                        Server.type = "Public";
                        Server.playerTokens = null; // only the player search needs these, and it fetches its own
                        Server.players = null;

                        ServerList.servers.Add(Server);
                        Servers.Add(Server);
                    }

                    Cursor = Page.nextPageCursor;

                    ServersStatus.Text = $"{Plural(Servers.Count, "server")}, loading more…";

                    if (Servers.Count >= MaxServers) { Note = $"Stopped at {MaxServers:N0} servers"; break; }
                }
                while (!string.IsNullOrEmpty(Cursor));

                if (Owner != null)
                {
                    int Position = 0;

                    Cursor = null;

                    do
                    {
                        string Path = $"v1/games/{PlaceId}/servers/VIP?sortOrder=Asc&limit=25" + (Cursor == null ? "" : "&cursor=" + Cursor);
                        ServersInfo Page = await FetchServers(() => Owner.MakeRequest(Path).AddHeader("Accept", "application/json"), Work.Token);

                        if (Page?.data == null) break;

                        foreach (ServerData Server in Page.data)
                        {
                            // Keep Roblox's job id: name is only filled in for servers this account owns, and is often empty.
                            Server.type = "VIP";

                            ServerList.servers.Add(Server);
                            Servers.Insert(Position++, Server); // private servers lead the list, there are only ever a few
                        }

                        Cursor = Page.nextPageCursor;
                    }
                    while (!string.IsNullOrEmpty(Cursor));
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception x)
            {
                Program.Logger.Error($"Failed to list the servers of {PlaceId}: {x}");

                Note = $"Could not list the servers: {x.Message}";
            }
            finally
            {
                EndServerWork(Work);
                ShowServerCount(Note);
            }
        }

        private string LastServerError;

        /// <summary>
        /// Fetches one page of a server list, waiting out Roblox's request limit when it is hit.
        /// Returns null when the request was refused for another reason (<see cref="LastServerError"/> says which).
        /// </summary>
        private async Task<ServersInfo> FetchServers(Func<RestRequest> Build, CancellationToken Token)
        {
            for (int Attempt = 0; Attempt < 10; Attempt++)
            {
                RestResponse Response = await ServerList.GamesClient.ExecuteAsync(Build(), Token);

                Token.ThrowIfCancellationRequested();

                if (Response.StatusCode == HttpStatusCode.OK)
                {
                    string Json = Response.Content;

                    return await Task.Run(() => JsonConvert.DeserializeObject<ServersInfo>(Json), Token);
                }

                if ((int)Response.StatusCode != 429)
                {
                    LastServerError = Response.StatusCode == 0 ? Response.ErrorMessage ?? "no connection" : $"{(int)Response.StatusCode} {Response.StatusDescription}";

                    return null;
                }

                string RetryAfter = Response.Headers?.FirstOrDefault(Header => string.Equals(Header.Name, "Retry-After", StringComparison.OrdinalIgnoreCase))?.Value?.ToString();
                int Wait = int.TryParse(RetryAfter, out int Seconds) ? Math.Max(1, Math.Min(Seconds, 60)) : 5;

                for (int Left = Wait; Left > 0; Left--)
                {
                    ServersStatus.Text = (Servers.Count > 0 ? Plural(Servers.Count, "server") + ". " : "") + $"Roblox is limiting requests, continuing in {Left}s…";

                    await Task.Delay(1000, Token);
                }
            }

            LastServerError = "Roblox kept limiting requests";

            return null;
        }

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
            if (ItemAt<ServerData>(e.OriginalSource) is ServerData Server) Use(Server);
        }

        private void UseServer_Click(object sender, RoutedEventArgs e)
        {
            if (ServersView.SelectedItem is ServerData Server) Use(Server);
        }

        /// <summary>
        /// True when the listed servers belong to a place of the game other than its main one (the "Other place ID" box),
        /// with the main place in the launch panel. A public server there is not launched into directly: the account is
        /// booked into it, and lands there when it joins the main place.
        /// </summary>
        private bool ListedIsOtherPlace(out long Listed)
        {
            Listed = ServerList.CurrentPlaceID;

            if (!TryGetOtherPlace(out long Other) || Other != Listed) return false;

            return TryGetLaunchPlace(out long Main) && Main != Listed;
        }

        /// <summary>Makes the launch panel's place the one the listed servers belong to, unless it already is.</summary>
        private static void UseListedPlace(long Listed)
        {
            if (Listed > 0 && !(TryGetLaunchPlace(out long Current) && Current == Listed)) AccountManager.State.PlaceId = Listed.ToString();
        }

        private async void Use(ServerData Server)
        {
            bool Vip = Server.JoinsByAccessCode;

            if (!Vip && ListedIsOtherPlace(out long Listed))
            {
                // As Join Server does: book the selected accounts into the server, and leave the main place to be launched.
                List<Account> Joiners = AccountManager.SelectedAccounts.ToList();

                if (Joiners.Count == 0)
                {
                    MessageBox.Show("This server is in another place of the game, which cannot be launched into directly. Select the accounts that should join it on the Accounts page first: they are booked into the server, then land there when they launch the game.", "Servers", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                AccountManager.State.JobId = string.Empty;
                ServersStatus.Text = $"Booking {Plural(Joiners.Count, "account")} into this server…";

                string JobId = Server.id;
                List<string> Problems = await Task.Run(() =>
                {
                    List<string> Failed = new List<string>();

                    foreach (Account Joiner in Joiners)
                    {
                        string Result = Joiner.SetServer(Listed, JobId, out bool Successful);

                        if (!Successful) Failed.Add($"{Joiner.Username}: {Result}");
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
            UseListedPlace(ServerList.CurrentPlaceID);

            AccountManager.State.JobId = Vip ? "VIP:" + Server.accessCode : Server.id;

            ServersStatus.Text = "Server put in the launch panel";
        }

        private void CopyJobId_Click(object sender, RoutedEventArgs e)
        {
            if (ServersView.SelectedItem is ServerData Server) Ui.Copy(Server.id);
        }

        private async void JoinServer_Click(object sender, RoutedEventArgs e)
        {
            if (!(ServersView.SelectedItem is ServerData Server)) return;

            Account Joiner = NeedAccount();

            if (Joiner == null) return;

            bool Vip = Server.JoinsByAccessCode;
            long Listed = ServerList.CurrentPlaceID;

            if (!Vip && ListedIsOtherPlace(out Listed))
            {
                // A place other than the game's main one cannot be launched into directly:
                // the account is booked into the server and then lands there when it joins the game.
                bool Successful = false;
                string Result = await Task.Run(() => Joiner.SetServer(Listed, Server.id, out Successful));

                if (!Successful) MessageBox.Show(Result);
                else ServersStatus.Text = $"{Joiner.Username} is set to join this server";
            }
            else if (Listed > 0)
            {
                // A server (a private server's access code above all) only works with the place it was listed for.
                string Result = await Task.Run(() => Joiner.JoinServer(Listed, Vip ? Server.accessCode : Server.id, false, Vip));

                if (!Result.Contains("Success")) MessageBox.Show(Result);
            }
        }

        private void LoadRegion_Click(object sender, RoutedEventArgs e)
        {
            int Index = ServersView.SelectedIndex;

            if (Index < 0) return;

            Account Viewer = AccountManager.SelectedAccount ?? AccountManager.LastValidAccount;

            if (Viewer == null)
            {
                MessageBox.Show("Select an account on the Accounts page first. Roblox only tells a signed-in account where a server is.", "Servers", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            List<ServerData> Batch = new List<ServerData>();

            for (int i = Index; i < Math.Min(Index + 16, ServersSorted.Count); i++) // more than 16 at once gets rate limited
            {
                ServerData Server = (ServerData)ServersSorted.GetItemAt(i);

                Batch.Add(Server);

                if (Server.regionLoaded) continue;

                Server.region = "Loading";
                Server.NotifyChanged();
            }

            RegionWork?.Cancel();
            RegionWork = new CancellationTokenSource();

            CancellationToken Token = RegionWork.Token;
            long Listed = ServerList.CurrentPlaceID;

            // When the listed place is not the one in the launch panel, the launch panel's is taken to be the game's main place.
            long Lobby = TryGetLaunchPlace(out long LaunchPlace) && LaunchPlace != Listed ? LaunchPlace : 0;

            Task.Run(() => LoadRegions(Viewer, Batch, Lobby, Listed, Token));
        }

        private static async Task LoadRegions(Account Viewer, List<ServerData> Batch, long Lobby, long Listed, CancellationToken Token)
        {
            try
            {
                if (!Viewer.GetCSRFToken(out _)) return;

                if (Lobby != 0)
                    await AccountManager.GameJoinClient.ExecuteAsync(Viewer.MakeRequest("v1/join-game", Method.Post).AddHeader("Content-Type", "application/json").AddJsonBody(new { placeId = Lobby }), Token);

                using (Ping Pinger = new Ping())
                    foreach (ServerData Server in Batch)
                    {
                        Token.ThrowIfCancellationRequested();

                        if (!Server.regionLoaded || string.IsNullOrEmpty(Server.ip))
                        {
                            await ResolveRegion(Viewer, Server, Lobby != 0, Listed, Token);

                            Server.NotifyChanged();

                            if (!Server.regionLoaded) continue;
                        }

                        for (int Attempt = 0; Attempt < 5 && !Token.IsCancellationRequested; Attempt++)
                        {
                            PingReply Reply = await Pinger.SendPingAsync(Server.ip, 400);

                            if (Reply.Status != IPStatus.Success) continue;

                            Server.ping = Convert.ToInt32(Reply.RoundtripTime);
                            Server.NotifyChanged();

                            break;
                        }
                    }
            }
            catch (OperationCanceledException) { }
            catch (Exception x) { Program.Logger.Error($"Failed to load server regions: {x}"); }
            finally
            {
                foreach (ServerData Server in Batch)
                    if (Server.region == "Loading")
                    {
                        Server.region = Token.IsCancellationRequested ? string.Empty : "Failed";
                        Server.NotifyChanged();
                    }
            }
        }

        // Asks Roblox for the server's join details (which include its address) without launching, then looks the address up.
        private static async Task ResolveRegion(Account Viewer, ServerData Server, bool ViaLobby, long PlaceId, CancellationToken Token)
        {
            RestRequest Request;

            if (Server.JoinsByAccessCode) // a private server only gives its address to a request that carries its access code
                Request = Viewer.MakeRequest("v1/join-private-game", Method.Post).AddJsonBody(new { placeId = PlaceId, accessCode = Server.accessCode, linkCode = string.Empty });
            else if (string.IsNullOrEmpty(Server.id)) { Server.region = "No job id"; return; }
            else if (ViaLobby) Request = Viewer.MakeRequest("v1/join-game-instance", Method.Post).AddJsonBody(new { gameId = Server.id, placeId = PlaceId, isTeleport = true });
            else Request = Viewer.MakeRequest("v1/join-game-instance", Method.Post).AddJsonBody(new { gameId = Server.id, placeId = PlaceId });

            Request.AddHeader("Content-Type", "application/json");

            RestResponse Response = await AccountManager.GameJoinClient.ExecuteAsync(Request, Token);

            Token.ThrowIfCancellationRequested();

            if (Response.StatusCode != HttpStatusCode.OK) { Server.region = $"{Response.StatusCode}"; return; }

            JObject Join = JObject.Parse(Response.Content);
            JObject Script = Join["joinScript"] as JObject;
            string Address = Script?["MachineAddress"]?.Value<string>();

            if (string.IsNullOrEmpty(Address))
            {
                if (!JoinErrors.TryGetValue(Join["status"]?.Value<int>() ?? 0, out string Reason)) Reason = Join["status"]?.Value<string>() ?? "?";

                string Message = Join["message"]?.Value<string>();

                Server.region = $"{(string.IsNullOrEmpty(Message) ? "Error:" : Message)} {Reason}";

                return;
            }

            string Port = Script["ServerPort"]?.Value<string>() ?? string.Empty;

            // Roblox now often gives the server's address inside its own network (10.x, 192.168.x, ...), which says nothing
            // about where it is and cannot be pinged. The address players really connect to is then in UdmuxEndpoints
            // (or ServerConnections).
            if (!IsPublicAddress(Address))
            {
                JToken Endpoint = new[] { Script["UdmuxEndpoints"], Script["ServerConnections"] }
                    .OfType<JArray>()
                    .SelectMany(Each => Each)
                    .FirstOrDefault(Each => IsPublicAddress(EndpointField(Each, "Address")));

                if (Endpoint == null) { Server.region = "Unknown (Roblox gave no public address)"; return; }

                Address = EndpointField(Endpoint, "Address");
                Port = EndpointField(Endpoint, "Port") ?? Port;
            }

            string Lookup = AccountManager.General.Get<string>("IPApiLink");

            if (string.IsNullOrEmpty(Lookup)) Lookup = AccountManager.DefaultRegionLookup;

            if (!Lookup.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || !Lookup.Contains("<ip>"))
            {
                Server.region = "Region lookup needs an https:// address with <ip> in it";
                return;
            }

            JObject Location = JObject.Parse(await Http.Client.GetStringAsync(Lookup.Replace("<ip>", Uri.EscapeDataString(Address)), Token));

            // ipwho.is names some fields differently from ip-api.com; keep the old names working in saved region formats
            void Alias(string Old, JToken Value) { if (Location[Old] == null && Value != null) Location[Old] = Value; }

            Alias("countryCode", Location["country_code"]);
            Alias("regionName", Location["region"]);
            Alias("lat", Location["latitude"]);
            Alias("lon", Location["longitude"]);
            Alias("isp", Location["connection"]?["isp"]);
            Alias("org", Location["connection"]?["org"]);
            Alias("timezone", Location["timezone"] is JObject Zone ? Zone["id"] : null);

            Location["address"] = Address;
            Location["port"] = Port;

            string Format = AccountManager.General.Get<string>("ServerRegionFormat");

            if (string.IsNullOrEmpty(Format)) Format = "<city>, <countryCode>";

            string Region = Format;

            foreach (Match Field in Regex.Matches(Format, @"<(\w+)>"))
                Region = Region.Replace(Field.Value, Location[Field.Groups[1].Value]?.Value<string>() ?? "?");

            Server.ip = Address;
            Server.region = Region;
            Server.regionLoaded = true;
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

        private async void FindPlayer_Click(object sender, RoutedEventArgs e)
        {
            string Username = FindPlayerBox.Text.Trim();

            if (ServerWork != null || Username.Length == 0) return;

            if (!TryGetListedPlace(out long PlaceId)) return;

            CancellationTokenSource Work = BeginServerWork();
            string Note = null;

            try
            {
                ServersStatus.Text = $"Looking up {Username}…";

                // Roblox does not say who is in a server, only what their avatar pictures are, so the search compares pictures.
                (string Headshot, string Error) = await Task.Run(() => GetHeadshot(Username), Work.Token);

                if (Headshot == null) { MessageBox.Show(Error, "Find player", MessageBoxButtons.OK, MessageBoxIcon.Error); return; }

                Account Viewer = AccountManager.SelectedAccount ?? AccountManager.LastValidAccount;
                ServerData Found = null;
                string Cursor = null;
                int Searched = 0;

                do
                {
                    string Path = $"v1/games/{PlaceId}/servers/public?limit=100" + (Cursor == null ? "" : "&cursor=" + Cursor);
                    ServersInfo Page = await FetchServers(() => Viewer == null ? new RestRequest(Path) : Viewer.MakeRequest(Path), Work.Token);

                    if (Page?.data == null) { Note = $"Could not search the servers of {PlaceId} ({LastServerError})"; break; }

                    Found = await MatchPlayer(Page.data, Headshot, Work.Token);
                    Searched += Page.data.Count;
                    Cursor = Page.nextPageCursor;

                    ServersStatus.Text = $"Searched {Plural(Searched, "server")} for {Username}…";

                    if (Found == null && !string.IsNullOrEmpty(Cursor)) await Task.Delay(750, Work.Token);
                }
                while (Found == null && !string.IsNullOrEmpty(Cursor));

                if (Found != null)
                {
                    Found.type = "Public";
                    Found.playerTokens = null;
                    Found.players = null;

                    ServerList.CurrentPlaceID = PlaceId;
                    ServerList.servers.Clear();
                    ServerList.servers.Add(Found);

                    Servers.Clear();
                    Servers.Add(Found);

                    ServersView.SelectedItem = Found;

                    Note = $"{Username} is in this server";
                }
                else Note ??= $"{Username} was not found in {Plural(Searched, "public server")}";
            }
            catch (OperationCanceledException) { }
            catch (Exception x)
            {
                Program.Logger.Error($"Failed to search for {Username}: {x}");

                Note = $"The search failed: {x.Message}";
            }
            finally
            {
                EndServerWork(Work);
                ShowServerCount(Note);
            }
        }

        private static (string Headshot, string Error) GetHeadshot(string Username)
        {
            if (!AccountManager.GetUserID(Username, out long UserId, out _)) return (null, $"Failed to get the user ID of {Username}");

            RestResponse Response = ServerList.ThumbClient.Execute(new RestRequest($"v1/users/avatar-headshot?size=48x48&format=png&userIds={UserId}", Method.Get));

            if (Response.StatusCode != HttpStatusCode.OK) return (null, $"Failed to get the avatar picture of {Username}\n\n{Response.StatusCode}: {Response.Content}");

            string Url = JsonConvert.DeserializeObject<AvatarRoot>(Response.Content)?.data?.FirstOrDefault()?.imageUrl;

            return string.IsNullOrEmpty(Url) ? (null, $"{Username} has no avatar picture to search for yet") : (Url, null);
        }

        /// <summary>Asks for the avatar pictures of everyone in a page of servers, 100 players per request, and returns the server holding the wanted one.</summary>
        private static async Task<ServerData> MatchPlayer(List<ServerData> Page, string Headshot, CancellationToken Token)
        {
            List<TokenRequest> Pending = new List<TokenRequest>(100);
            Dictionary<string, ServerData> Owners = new Dictionary<string, ServerData>();

            async Task<ServerData> Send()
            {
                for (int Attempt = 0; Attempt < 4; Attempt++)
                {
                    RestResponse Response = await ServerList.ThumbClient.ExecuteAsync(new RestRequest("v1/batch", Method.Post).AddJsonBody(Pending.ToArray()), Token);

                    Token.ThrowIfCancellationRequested();

                    if (Response.StatusCode == HttpStatusCode.OK)
                    {
                        TokenAvatar Match = JsonConvert.DeserializeObject<TokenAvatarRoot>(Response.Content)?.data?.Find(Avatar => Avatar.imageUrl == Headshot);

                        return Match != null && Owners.TryGetValue(Match.requestId, out ServerData Owner) ? Owner : null;
                    }

                    await Task.Delay(2000, Token); // most likely rate limited
                }

                return null;
            }

            foreach (ServerData Server in Page)
            {
                if (Server.playerTokens == null) continue;

                foreach (string PlayerToken in Server.playerTokens)
                {
                    TokenRequest Request = new TokenRequest(PlayerToken);

                    Owners[Request.requestId] = Server;
                    Pending.Add(Request);

                    if (Pending.Count < 100) continue;

                    ServerData Found = await Send();

                    if (Found != null) return Found;

                    Pending.Clear();
                    Owners.Clear();
                }
            }

            return Pending.Count > 0 ? await Send() : null;
        }

        /// <summary>Orders the server list by the clicked column.</summary>
        private sealed class ServerOrder : IComparer
        {
            public string Column;
            public bool Descending;

            public int Compare(object First, object Second)
            {
                ServerData A = (ServerData)First, B = (ServerData)Second;
                int Result;

                switch (Column)
                {
                    case "playing": Result = A.playing.CompareTo(B.playing); break;
                    case "ping": Result = A.ping.CompareTo(B.ping); break;
                    case "region": Result = string.Compare(A.region, B.region, StringComparison.OrdinalIgnoreCase); break;
                    case "type": Result = string.Compare(A.type, B.type, StringComparison.Ordinal); break;
                    default: Result = string.Compare(A.id, B.id, StringComparison.Ordinal); break;
                }

                return Descending ? -Result : Result;
            }
        }

        #endregion
    }
}
