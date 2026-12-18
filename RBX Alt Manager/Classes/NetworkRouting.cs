using RAM.NetRouting.Service;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading.Tasks;

namespace RBX_Alt_Manager
{
    /// <summary>
    /// Relay routing of Roblox's game traffic, as the manager sees it.
    ///
    /// The routing itself needs administrator rights (it uses a network driver), and the manager must not have them:
    /// Roblox clients it starts would inherit them. So the work is done by a second copy of this program, started
    /// elevated with <see cref="HelperSwitch"/>, which has no window and no access to accounts. It reports what it
    /// is doing over a pipe, once a second, and takes one instruction: stop.
    /// </summary>
    public static class NetworkRouting
    {
        public const string HelperSwitch = "--netroute-helper";

        private static readonly object Sync = new object();
        private static RoutingClient Client;
        private static RoutingSessionLog Sessions;

        /// <summary>Raised on a background thread whenever <see cref="Latest"/> or <see cref="Message"/> changes.</summary>
        public static event Action Updated;

        /// <summary>The helper's last report, or null when routing is off.</summary>
        public static RoutingStatus Latest { get; private set; }

        /// <summary>What to tell the user about the state of routing when there is no report to show.</summary>
        public static string Message { get; private set; } = "Routing is off.";

        public static bool Active => Client != null;

        /// <summary>Where finished games are recorded: next to the manager's other data files.</summary>
        public static string SessionLogPath => Path.Combine(Environment.CurrentDirectory, "RelaySessions.jsonl");

        public static string ConfigurationPath
        {
            get => AccountManager.General.Exists("RelayConfiguration") ? AccountManager.General.Get("RelayConfiguration") : string.Empty;
            set { AccountManager.General.Set("RelayConfiguration", value ?? string.Empty); AccountManager.SaveSettings(); }
        }

        /// <summary>Always use the relays, and block game traffic while they cannot be reached, instead of falling back to the normal route.</summary>
        public static bool AlwaysRelay
        {
            get => !AccountManager.General.Exists("RelayAlways") || AccountManager.General.Get<bool>("RelayAlways");
            set { AccountManager.General.Set("RelayAlways", value ? "true" : "false"); AccountManager.SaveSettings(); }
        }

        /// <summary>Starts the helper. Windows asks for administrator rights; the answer decides whether routing starts.</summary>
        public static void Start()
        {
            lock (Sync)
            {
                if (Client != null) return;

                string Configuration = ConfigurationPath;

                if (string.IsNullOrWhiteSpace(Configuration) || !File.Exists(Configuration))
                {
                    Say("Choose your relay configuration file first.");

                    return;
                }

                string Pipe = "ram-netrouting-" + Guid.NewGuid().ToString("N");

                ProcessStartInfo Helper = new ProcessStartInfo(Environment.ProcessPath) { Verb = "runas", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden };

                foreach (string Argument in new[] { HelperSwitch, Pipe, Path.GetFullPath(Configuration), Environment.ProcessId.ToString(), WindowsIdentity.GetCurrent().User?.Value ?? string.Empty, AlwaysRelay ? "always" : "fallback" })
                    Helper.ArgumentList.Add(Argument);

                try { Process.Start(Helper)?.Dispose(); }
                catch (Win32Exception)
                {
                    Say("Routing was not started: it needs administrator rights, and the Windows prompt was not answered with Yes.");

                    return;
                }

                Sessions = new RoutingSessionLog(SessionLogPath);

                RoutingClient Started = Client = new RoutingClient(Pipe);

                Started.StatusReceived += Status => OnStatus(Started, Status);
                Started.Disconnected += Reason => OnGone(Started, Reason);

                Say("Starting…");

                Task.Run(() => Started.RunAsync(TimeSpan.FromSeconds(30)));
            }

            Program.Logger.Info("Relay routing: helper started");
        }

        /// <summary>Asks the helper to stop. Normal routing is back the moment it does; games running through a relay lose their connection.</summary>
        public static void Stop() => Client?.RequestStop();

        private static void OnStatus(RoutingClient From, RoutingStatus Status)
        {
            if (!ReferenceEquals(From, Client)) return;

            foreach (string Line in Status.Log) Program.Logger.Info($"Relay routing: {Line}");

            if (Status.State == "stopped") return; // the disconnect that follows says so

            Latest = Status;
            Message = Status.State == "failed" ? Status.Error ?? "Routing could not be started." : null;

            try { Sessions?.Observe(Status); } catch (Exception x) { Program.Logger.Error($"Relay routing: the session log could not be written: {x.Message}"); }

            Raise();
        }

        private static void OnGone(RoutingClient From, string Reason)
        {
            lock (Sync)
            {
                if (!ReferenceEquals(From, Client)) return;

                Client = null;
            }

            // A failure the helper explained is worth more than "the helper stopped".
            string Explained = Latest?.State == "failed" ? Latest.Error : null;

            try { Sessions?.Flush(); } catch { }

            From.Dispose();

            Latest = null;

            Program.Logger.Info($"Relay routing: {Explained ?? Reason}");

            Say(Explained ?? Reason);
        }

        private static void Say(string Text)
        {
            Message = Text;

            Raise();
        }

        private static void Raise()
        {
            try { Updated?.Invoke(); } catch (Exception x) { Program.Logger.Error($"Relay routing: a view failed to update: {x.Message}"); }
        }

        /// <summary>Called when the manager closes. The helper would notice the manager is gone anyway; this is the polite way.</summary>
        public static void Shutdown()
        {
            try { Sessions?.Flush(); } catch { }

            Client?.RequestStop();
        }

        /// <summary>
        /// The helper's whole life: this is what the elevated copy of the program runs instead of the manager.
        /// It reads the relay configuration and nothing else of the manager's: no accounts, no settings.
        /// </summary>
        public static int RunHelper(string[] Arguments)
        {
            if (Arguments.Length < 6) return 2;

            int.TryParse(Arguments[3], out int Parent);

            RoutingHost Host = new RoutingHost(new RoutingHostOptions
            {
                PipeName = Arguments[1],
                RelayConfiguration = Arguments[2],
                ParentProcessId = Parent,
                AllowUser = Arguments[4],
                Force = Arguments[5] == "always",
            });

            return Host.RunAsync().GetAwaiter().GetResult();
        }
    }
}
