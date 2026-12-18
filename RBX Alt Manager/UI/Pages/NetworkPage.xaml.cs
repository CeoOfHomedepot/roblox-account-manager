using Microsoft.Win32;
using RBX_Alt_Manager.Classes;
using RAM.NetRouting.Service;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// Relay routing: where it is set up, switched on and off, and where each Roblox client's connection is shown
    /// with its figures. The page only shows what <see cref="NetworkRouting"/> reports; the routing itself runs in
    /// a separate, elevated helper.
    /// </summary>
    public partial class NetworkPage : UserControl
    {
        public sealed class Row
        {
            public string Label { get; set; }
            public string Server { get; set; }
            public string Route { get; set; }
            public string Direct { get; set; }
            public string Relay { get; set; }
            public string Saved { get; set; }
            public string Jitter { get; set; }
            public string Loss { get; set; }
        }

        private bool RefreshQueued;

        public NetworkPage()
        {
            InitializeComponent();

            Loaded += (s, e) =>
            {
                ConfigurationBox.Text = NetworkRouting.ConfigurationPath;
                AlwaysBox.IsChecked = NetworkRouting.AlwaysRelay;

                NetworkRouting.Updated += QueueRefresh;

                // Knowing which account a client belongs to is the Performance tracker's job; it only runs while asked to.
                PerformanceManager.NetworkUiOpen = true;
                PerformanceManager.Wake();

                Refresh();
            };

            Unloaded += (s, e) =>
            {
                NetworkRouting.Updated -= QueueRefresh;

                PerformanceManager.NetworkUiOpen = false;
            };
        }

        /// <summary>Reports arrive on a background thread, once a second; the page redraws on its own thread.</summary>
        private void QueueRefresh()
        {
            if (RefreshQueued) return;

            RefreshQueued = true;

            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                RefreshQueued = false;

                if (IsLoaded) Refresh();
            }));
        }

        private static string Ms(double? Value) => Value == null ? string.Empty : Value.Value.ToString("0.#", CultureInfo.CurrentCulture) + " ms";

        private static string Percent(double? Value) => Value == null ? "–" : Value.Value.ToString("0.#", CultureInfo.CurrentCulture) + "%";

        private void Refresh()
        {
            RoutingStatus Status = NetworkRouting.Latest;
            bool Active = NetworkRouting.Active;

            ToggleButton.Content = Active ? "Stop routing" : "Start routing";
            ConfigurationBox.IsEnabled = BrowseButton.IsEnabled = AlwaysBox.IsEnabled = !Active;

            StateText.Text = NetworkRouting.Message ?? (Status == null ? string.Empty : $"Routing through {Status.Backend}. {Status.Relayed:N0} packets sent through the relays, {Status.Injected:N0} received" + (Status.Blocked > 0 ? $", {Status.Blocked:N0} blocked" : string.Empty) + ".");

            List<Row> Rows = new List<Row>();

            if (Status != null && Status.State == "running")
            {
                Dictionary<int, long> Users = PerformanceManager.Snapshot().Where(Instance => Instance.UserID > 0).GroupBy(Instance => Instance.Pid).ToDictionary(Group => Group.Key, Group => Group.First().UserID);

                foreach (InstanceStatus Instance in Status.Instances.OrderBy(Instance => Instance.Pid))
                {
                    string Name = Users.TryGetValue(Instance.Pid, out long UserID) ? AccountManager.AccountsList.FirstOrDefault(Account => Account.UserID == UserID)?.Username : null;
                    string Label = Name == null ? Instance.Pid.ToString() : $"{Instance.Pid} ({Name})";

                    if (Instance.Connections.Count == 0)
                    {
                        Rows.Add(new Row { Label = Label, Route = "Not in a game" });

                        continue;
                    }

                    foreach (ConnectionStatus Connection in Instance.Connections)
                    {
                        Rows.Add(new Row
                        {
                            Label = Label,
                            Server = Connection.Server,
                            Route = Connection.Route == "Relay" ? "Relays" : Connection.Route == "Pending" ? "Deciding…" : Connection.Route,
                            Direct = Ms(Connection.DirectPingMs),
                            Relay = Connection.RelayedPingMs != null ? Ms(Connection.RelayedPingMs) : Connection.RelayPingMs != null ? $"exit {Ms(Connection.RelayPingMs)} + ?" : string.Empty,
                            Saved = Connection.DirectPingMs is double Direct && Connection.RelayedPingMs is double Relayed ? (Direct - Relayed).ToString("+0.#;-0.#;0", CultureInfo.CurrentCulture) + " ms" : string.Empty,
                            Jitter = Ms(Connection.DirectJitterMs),
                            Loss = Connection.DirectLossPercent == null && Connection.RelayLossPercent == null ? string.Empty : $"{Percent(Connection.DirectLossPercent)} / {Percent(Connection.RelayLossPercent)}",
                        });
                    }
                }
            }

            ConnectionList.ItemsSource = Rows;

            EmptyText.Text = Rows.Count > 0 ? string.Empty
                : !Active ? "Routing is off. Roblox's traffic goes the normal way."
                : Status == null || Status.State != "running" ? string.Empty
                : "No Roblox client is running. Clients started from now on are routed from their first packet.";

            PathsText.Text = Status == null || Status.Paths.Count == 0 ? string.Empty
                : "Paths in use:  " + string.Join("   ·   ", Status.Paths.Select(Path => $"{Path.Name}: {(Path.Up ? (Path.RoundTripMs >= 0 ? Path.RoundTripMs + " ms" : "up") : "not answering")}, {Path.LossPercent.ToString("0.#", CultureInfo.CurrentCulture)}% lost"));

            BestText.Text = Status?.BestNow == null ? string.Empty : $"A game started now would use:  {Status.BestNow}";

            LogText.Text = File.Exists(NetworkRouting.SessionLogPath) ? $"Finished games are recorded in {Path.GetFileName(NetworkRouting.SessionLogPath)}, next to the manager: when, how long, which route, and the measurements. No account is named in it." : string.Empty;
        }

        private void Toggle_Click(object sender, RoutedEventArgs e)
        {
            if (NetworkRouting.Active)
            {
                if (NetworkRouting.Latest != null && NetworkRouting.Latest.Instances.Any(Instance => Instance.Connections.Any(Connection => Connection.Route == "Relay")) &&
                    MessageBox.Show("Games that are running through the relays will lose their connection when routing stops, because the game server knows them by the relay's address.\n\nStop routing?", "Stop routing", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                    return;

                NetworkRouting.Stop();
            }
            else
            {
                SaveConfigurationPath();

                NetworkRouting.Start();
            }

            Refresh();
        }

        private void Browse_Click(object sender, RoutedEventArgs e)
        {
            OpenFileDialog Picker = new OpenFileDialog { Title = "Choose your relay configuration", Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*" };

            if (Picker.ShowDialog(Window.GetWindow(this)) != true) return;

            ConfigurationBox.Text = Picker.FileName;

            SaveConfigurationPath();
        }

        private void Configuration_LostFocus(object sender, RoutedEventArgs e) => SaveConfigurationPath();

        private void SaveConfigurationPath()
        {
            string Text = ConfigurationBox.Text.Trim().Trim('"');

            if (Text != NetworkRouting.ConfigurationPath) NetworkRouting.ConfigurationPath = Text;
        }

        private void Always_Click(object sender, RoutedEventArgs e) => NetworkRouting.AlwaysRelay = AlwaysBox.IsChecked == true;
    }
}
