using RBX_Alt_Manager.Classes;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Threading;

namespace RBX_Alt_Manager.UI.Widgets
{
    /// <summary>One widget the user has placed: which kind it is, where its size and own settings are kept.</summary>
    public sealed class WidgetConfig
    {
        public const string Small = "Small", Wide = "Wide", Tall = "Tall", Large = "Large";

        public static readonly string[] Sizes = { Small, Wide, Tall, Large };

        public string Id = Guid.NewGuid().ToString("N");
        public string Type;

        /// <summary>The user's own name for it. Null shows the widget's usual name.</summary>
        public string Title;

        public string Size = Small;

        public Dictionary<string, string> Settings = new Dictionary<string, string>();

        public string Get(string Key, string Fallback = null) => Settings != null && Settings.TryGetValue(Key, out string Value) ? Value : Fallback;

        public bool Flag(string Key, bool Fallback = false) => Get(Key) is string Value ? Value == "true" : Fallback;

        public void Set(string Key, string Value)
        {
            Settings ??= new Dictionary<string, string>();

            if (Value == null) Settings.Remove(Key);
            else Settings[Key] = Value;

            WidgetStore.Save();
        }

        public void Set(string Key, bool Value) => Set(Key, Value ? "true" : "false");

        [JsonIgnore] public int Columns => Size == Wide || Size == Large ? 2 : 1;
        [JsonIgnore] public int Rows => Size == Tall || Size == Large ? 2 : 1;
    }

    public sealed class WidgetLayout
    {
        /// <summary>The widgets on the Dashboard page, in reading order.</summary>
        public List<WidgetConfig> Dashboard = new List<WidgetConfig>();

        /// <summary>The widgets stacked in the main window's sidebar, top to bottom.</summary>
        public List<WidgetConfig> Sidebar = new List<WidgetConfig>();
    }

    /// <summary>Where the widgets are and how they are set up. Kept in Widgets.json next to the app.</summary>
    public static class WidgetStore
    {
        private static readonly string FilePath = Path.Combine(Program.DataFolder, "Widgets.json");

        private static WidgetLayout Loaded;
        private static DispatcherTimer SaveTimer;

        /// <summary>Raised on the interface thread when a widget is added, removed, moved or resized.</summary>
        public static event Action Changed;

        public static WidgetLayout Layout => Loaded ??= Load();

        private static WidgetLayout Load()
        {
            if (File.Exists(FilePath))
                try
                {
                    WidgetLayout Read = JsonConvert.DeserializeObject<WidgetLayout>(File.ReadAllText(FilePath));

                    if (Read != null)
                    {
                        Read.Dashboard ??= new List<WidgetConfig>();
                        Read.Sidebar ??= new List<WidgetConfig>();

                        Read.Dashboard.RemoveAll(Widget => Widget == null || WidgetCatalog.Find(Widget.Type) == null);
                        Read.Sidebar.RemoveAll(Widget => Widget == null || WidgetCatalog.Find(Widget.Type) == null);

                        return Read;
                    }
                }
                catch (Exception x) when (x is JsonException || x is IOException || x is UnauthorizedAccessException) { Program.Logger.Error($"Could not read Widgets.json: {x.Message}"); }

            // First run: a board that shows what widgets can do.
            return new WidgetLayout
            {
                Dashboard =
                {
                    // In this order the board packs into a full 3 x 3 block at the default window size.
                    new WidgetConfig { Type = "Clock" },
                    new WidgetConfig { Type = "Accounts" },
                    new WidgetConfig { Type = "RecentGames", Size = WidgetConfig.Tall },
                    new WidgetConfig { Type = "Clients" },
                    new WidgetConfig { Type = "System" },
                    new WidgetConfig { Type = "Launch", Size = WidgetConfig.Wide },
                    new WidgetConfig { Type = "Notes" }
                }
            };
        }

        /// <summary>Saves a moment from now, so a burst of changes (typing a note, dragging widgets around) becomes one write.</summary>
        public static void Save()
        {
            if (SaveTimer == null)
            {
                SaveTimer = new DispatcherTimer(DispatcherPriority.Background, Ui.Dispatcher) { Interval = TimeSpan.FromMilliseconds(600) };
                SaveTimer.Tick += (s, e) => Flush();
            }

            SaveTimer.Stop();
            SaveTimer.Start();
        }

        /// <summary>Writes pending changes now. Called when the app closes.</summary>
        public static void Flush()
        {
            if (SaveTimer == null || !SaveTimer.IsEnabled || Loaded == null) return;

            SaveTimer.Stop();
            Write();
        }

        private static void Write()
        {
            try
            {
                File.WriteAllText(FilePath, JsonConvert.SerializeObject(Loaded, Formatting.Indented));
                SaveProblems.Saved("the dashboard");
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
            {
                Program.Logger.Error($"Could not save Widgets.json: {x.Message}");
                SaveProblems.Failed("the dashboard", x.Message, () => Ui.Invoke(Write));
            }
        }

        private static void Rearranged()
        {
            Changed?.Invoke();

            Save();
        }

        private static List<WidgetConfig> ListOf(WidgetConfig Widget) => Layout.Sidebar.Contains(Widget) ? Layout.Sidebar : Layout.Dashboard;

        public static bool InSidebar(WidgetConfig Widget) => Layout.Sidebar.Contains(Widget);

        public static WidgetConfig Add(string Type, bool ToSidebar = false)
        {
            WidgetKind Kind = WidgetCatalog.Find(Type);

            if (Kind == null) return null;

            WidgetConfig Made = new WidgetConfig { Type = Type, Size = ToSidebar ? WidgetConfig.Small : Kind.DefaultSize };

            (ToSidebar ? Layout.Sidebar : Layout.Dashboard).Add(Made);

            Rearranged();

            return Made;
        }

        public static void Remove(WidgetConfig Widget)
        {
            if (ListOf(Widget).Remove(Widget)) Rearranged();
        }

        /// <summary>Moves a widget one place earlier (-1) or later (+1) among its neighbours.</summary>
        public static void Shift(WidgetConfig Widget, int Direction)
        {
            List<WidgetConfig> Home = ListOf(Widget);
            int From = Home.IndexOf(Widget), To = From + Direction;

            if (From < 0 || To < 0 || To >= Home.Count) return;

            Home.RemoveAt(From);
            Home.Insert(To, Widget);

            Rearranged();
        }

        /// <summary>Puts a widget where another one is, pushing that one along. Used when a widget is dragged onto another.</summary>
        public static void MoveTo(WidgetConfig Widget, WidgetConfig Target)
        {
            if (Widget == null || Target == null || ReferenceEquals(Widget, Target)) return;

            List<WidgetConfig> From = ListOf(Widget), To = ListOf(Target);

            From.Remove(Widget);
            To.Insert(Math.Max(0, To.IndexOf(Target)), Widget);

            Rearranged();
        }

        /// <summary>Sends a widget from the Dashboard to the sidebar or back.</summary>
        public static void SwitchPlace(WidgetConfig Widget)
        {
            bool WasInSidebar = Layout.Sidebar.Remove(Widget);

            if (!WasInSidebar) Layout.Dashboard.Remove(Widget);

            (WasInSidebar ? Layout.Dashboard : Layout.Sidebar).Add(Widget);

            Rearranged();
        }

        public static void Resize(WidgetConfig Widget, string Size)
        {
            Widget.Size = Size;

            Rearranged();
        }

        /// <summary>Puts back the board a new install starts with.</summary>
        public static void Reset()
        {
            try { if (File.Exists(FilePath)) File.Delete(FilePath); }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Program.Logger.Error($"Could not delete Widgets.json: {x.Message}"); }

            Loaded = Load();

            Rearranged();
        }
    }
}
