using RBX_Alt_Manager.UI.Theming;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace RBX_Alt_Manager.UI.Widgets
{
    /// <summary>
    /// A widget: a small live panel shown on the Dashboard or in the sidebar. A subclass builds its content and keeps it up to date.
    /// It is only asked to work while it is on screen: <see cref="Start"/> and <see cref="Stop"/> bracket that time, and <see cref="Tick"/> runs once a second in between.
    /// </summary>
    public abstract class Widget
    {
        public WidgetConfig Config { get; internal set; }

        /// <summary>True in the sidebar, where a widget is narrow and should show only its essentials.</summary>
        public bool Compact { get; internal set; }

        public WidgetTile Tile { get; internal set; }

        /// <summary>A widget that fills its tile edge to edge, with no caption (a picture).</summary>
        public virtual bool FullBleed => false;

        public abstract FrameworkElement Build();

        public virtual void Start() { }

        public virtual void Stop() { }

        /// <summary>Called on the interface thread once a second while the widget is on screen. <paramref name="Count"/> goes up by one each time.</summary>
        public virtual void Tick(long Count) { }

        /// <summary>Adds the widget's own settings to its settings dialog. Call <see cref="Changed"/> from each one.</summary>
        public virtual void BuildSettings(StackPanel Rows) { }

        /// <summary>Redraws the widget after one of its settings changed.</summary>
        protected void Changed() => Tile?.Rebuild();

        protected static Style Shared(string Key) => (Style)Application.Current.FindResource(Key);

        protected TextBlock Figure(string Text = "") => new TextBlock { Text = Text, Style = Shared("WidgetFigure"), FontSize = Compact ? 24 : 30 };

        protected static TextBlock Note(string Text = "") => new TextBlock { Text = Text, Style = Shared("WidgetNote") };

        /// <summary>A label on the left and a value on the right, for a short list of facts.</summary>
        protected static TextBlock Fact(Panel Rows, string Label)
        {
            DockPanel Row = new DockPanel { Margin = new Thickness(0, 2, 0, 0) };
            TextBlock Value = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right };

            DockPanel.SetDock(Value, Dock.Right);
            Row.Children.Add(Value);
            Row.Children.Add(Note(Label));
            Rows.Children.Add(Row);

            return Value;
        }

        protected static CheckBox Toggle(StackPanel Rows, string Title, bool On, Action<bool> Set)
        {
            CheckBox Box = new CheckBox { IsChecked = On, MinWidth = 0, Padding = new Thickness(0) };

            Box.Checked += (s, e) => Set(true);
            Box.Unchecked += (s, e) => Set(false);

            ThemeForms.Line(Rows, Title, Box);

            return Box;
        }
    }

    /// <summary>A kind of widget that can be added.</summary>
    public sealed class WidgetKind
    {
        public string Type, Title, Glyph, About, DefaultSize = WidgetConfig.Small;
        public Func<Widget> Create;
    }

    public static class WidgetCatalog
    {
        public static readonly WidgetKind[] Kinds =
        {
            new WidgetKind { Type = "Clock", Title = "Clock", Glyph = "", About = "The time and date", Create = () => new ClockWidget() },
            new WidgetKind { Type = "Accounts", Title = "Accounts", Glyph = "", About = "How many accounts you have, and how many are online or in a game", Create = () => new AccountsWidget() },
            new WidgetKind { Type = "Clients", Title = "Roblox clients", Glyph = "", About = "How many Roblox clients are open and the memory they use", Create = () => new ClientsWidget() },
            new WidgetKind { Type = "System", Title = "System", Glyph = "", About = "This PC's processor and memory use", Create = () => new SystemWidget() },
            new WidgetKind { Type = "Launch", Title = "Quick launch", Glyph = "", About = "Join the current place with the selected accounts", DefaultSize = WidgetConfig.Wide, Create = () => new LaunchWidget() },
            new WidgetKind { Type = "RecentGames", Title = "Recent games", Glyph = "", About = "Your recent games: click one to make it the place to join", DefaultSize = WidgetConfig.Tall, Create = () => new RecentGamesWidget() },
            new WidgetKind { Type = "Notes", Title = "Notes", Glyph = "", About = "A place to jot things down", DefaultSize = WidgetConfig.Wide, Create = () => new NotesWidget() },
            new WidgetKind { Type = "Picture", Title = "Picture", Glyph = "", About = "A picture or GIF of your choice", Create = () => new PictureWidget() }
        };

        public static WidgetKind Find(string Type) => Array.Find(Kinds, Kind => string.Equals(Kind.Type, Type, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The one-second heartbeat shared by every widget on screen. It only runs while there is a widget to tick and the window is not minimized.</summary>
    internal static class WidgetClock
    {
        private static readonly List<WidgetTile> Showing = new List<WidgetTile>();
        private static DispatcherTimer Timer;
        private static long Count;

        public static void Add(WidgetTile Tile)
        {
            if (Showing.Contains(Tile)) return;

            Showing.Add(Tile);

            if (Timer == null)
            {
                Timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
                Timer.Tick += (s, e) =>
                {
                    if (Application.Current?.MainWindow?.WindowState == WindowState.Minimized) return;

                    Count++;

                    foreach (WidgetTile Each in Showing.ToArray())
                        try { Each.Widget.Tick(Count); }
                        catch (Exception x) { Program.Logger.Error($"The {Each.Config.Type} widget failed to update: {x.Message}"); }
                };
            }

            Timer.Start();
        }

        public static void Remove(WidgetTile Tile)
        {
            Showing.Remove(Tile);

            if (Showing.Count == 0) Timer?.Stop();
        }
    }

    /// <summary>The frame around a widget: its caption, its content, and (while customizing) the buttons that move, resize, set up and remove it.</summary>
    public sealed class WidgetTile : Border
    {
        private const string DragFormat = "RamWidget";

        public WidgetConfig Config { get; }
        public Widget Widget { get; }

        private readonly WidgetKind Kind;
        private readonly bool InSidebar;
        private readonly DockPanel Header = new DockPanel();
        private readonly TextBlock Caption = new TextBlock();
        private readonly Border Body = new Border(), Tools = new Border();
        private Point? Pressed;

        private static Style Shared(string Key) => (Style)Application.Current.FindResource(Key);

        public WidgetTile(WidgetConfig Config, bool InSidebar)
        {
            this.Config = Config;
            this.InSidebar = InSidebar;

            Kind = WidgetCatalog.Find(Config.Type);
            Widget = Kind.Create();
            Widget.Config = Config;
            Widget.Compact = InSidebar;
            Widget.Tile = this;

            Style = Shared("WidgetTile");
            Padding = Widget.FullBleed ? new Thickness(0) : InSidebar ? new Thickness(12, 9, 12, 11) : new Thickness(14, 11, 14, 13);
            AllowDrop = true;

            if (InSidebar) Margin = new Thickness(4, 8, 4, 0);

            Grid Layers = new Grid();

            Layers.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Layers.RowDefinitions.Add(new RowDefinition());

            // Caption.
            TextBlock Icon = new TextBlock { Text = Kind.Glyph, Style = Shared("Glyph"), FontSize = 13, Margin = new Thickness(0, 0, 8, 0) };

            Icon.SetResourceReference(TextBlock.ForegroundProperty, "Ram.Widget.Accent");
            Caption.Style = Shared("WidgetTitle");
            Header.Margin = new Thickness(0, 0, 0, InSidebar ? 4 : 6);
            Header.Children.Add(Icon);
            Header.Children.Add(Caption);

            if (Widget.FullBleed)
            {
                Grid.SetRowSpan(Body, 2);

                Header.Visibility = Visibility.Collapsed;
                Body.SizeChanged += (s, e) => ClipBody();
            }
            else
                Grid.SetRow(Body, 1);

            Layers.Children.Add(Header);
            Layers.Children.Add(Body);

            // Customize buttons, laid over the caption's right-hand end.
            StackPanel Buttons = new StackPanel { Orientation = Orientation.Horizontal };

            Buttons.Children.Add(Tool("", InSidebar ? "Move up" : "Move earlier", () => WidgetStore.Shift(Config, -1)));
            Buttons.Children.Add(Tool("", InSidebar ? "Move down" : "Move later", () => WidgetStore.Shift(Config, 1)));

            if (!InSidebar) Buttons.Children.Add(SizeButton());

            Buttons.Children.Add(Tool("", "Name and settings", () => WidgetSettingsDialog.Show(this)));
            Buttons.Children.Add(Tool(InSidebar ? "" : "", InSidebar ? "Move to the Dashboard" : "Move to the sidebar", () => WidgetStore.SwitchPlace(Config)));
            Buttons.Children.Add(Tool("", "Remove this widget", () => WidgetStore.Remove(Config)));

            Tools.Child = Buttons;
            Tools.CornerRadius = new CornerRadius(6);
            Tools.Padding = new Thickness(2);
            Tools.Margin = Widget.FullBleed ? new Thickness(6) : new Thickness(0, -5, -7, 0);
            Tools.HorizontalAlignment = HorizontalAlignment.Right;
            Tools.VerticalAlignment = VerticalAlignment.Top;
            Tools.SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorTertiaryBrush");
            Grid.SetRowSpan(Tools, 2);
            Layers.Children.Add(Tools);

            Child = Layers;

            // WPF can raise Loaded more than once in a row, so the widget is only started if it is not already running:
            // starting twice would subscribe it twice to the events it listens to.
            bool Running = false;

            Loaded += (s, e) =>
            {
                if (Running) return;

                Running = true;

                if (Body.Child == null) Rebuild();

                try { Widget.Start(); }
                catch (Exception x) { Program.Logger.Error($"The {Config.Type} widget failed to start: {x.Message}"); }

                WidgetClock.Add(this);
            };

            Unloaded += (s, e) =>
            {
                if (!Running) return;

                Running = false;

                WidgetClock.Remove(this);

                try { Widget.Stop(); }
                catch (Exception x) { Program.Logger.Error($"The {Config.Type} widget failed to stop: {x.Message}"); }
            };

            Refresh();
        }

        /// <summary>Brings the caption and the customize buttons up to date.</summary>
        public void Refresh()
        {
            Caption.Text = string.IsNullOrWhiteSpace(Config.Title) ? Kind.Title : Config.Title;
            Tools.Visibility = WidgetZone.Editing ? Visibility.Visible : Visibility.Collapsed;
            Cursor = WidgetZone.Editing ? Cursors.SizeAll : null;

            System.Windows.Automation.AutomationProperties.SetName(this, Caption.Text + " widget");
        }

        /// <summary>Builds the content again if the widget was resized since it was built: widgets lay out differently by size.</summary>
        public void RebuildIfResized()
        {
            if (Body.Child != null && BuiltSize != Config.Size) Rebuild();
        }

        private string BuiltSize;

        /// <summary>Builds the widget's content again, after its settings or its size changed.</summary>
        public void Rebuild()
        {
            BuiltSize = Config.Size;

            try { Body.Child = Widget.Build(); }
            catch (Exception x)
            {
                Program.Logger.Error($"The {Config.Type} widget could not be built: {x}");

                Body.Child = new TextBlock { Text = "This widget could not be shown.", Style = Shared("WidgetNote"), TextWrapping = TextWrapping.Wrap };
            }
        }

        // A picture should follow the tile's rounded corners rather than poke out of them.
        private void ClipBody()
        {
            double Radius = Math.Max(0, CornerRadius.TopLeft - BorderThickness.Left);

            Body.Clip = new RectangleGeometry(new Rect(0, 0, Body.ActualWidth, Body.ActualHeight), Radius, Radius);
        }

        private static Button Tool(string Glyph, string Tip, Action Run)
        {
            Button Made = new Button { Style = Shared("IconButton"), Content = Glyph, Width = 26, Height = 26, ToolTip = Tip, Cursor = Cursors.Arrow };

            System.Windows.Automation.AutomationProperties.SetName(Made, Tip);

            Made.Click += (s, e) => Run();

            return Made;
        }

        private Button SizeButton()
        {
            Button Made = Tool("", "Size", () => { });
            ContextMenu Menu = new ContextMenu { PlacementTarget = Made, Placement = PlacementMode.Bottom };

            foreach ((string Size, string Label) in new[] { (WidgetConfig.Small, "Small"), (WidgetConfig.Wide, "Wide"), (WidgetConfig.Tall, "Tall"), (WidgetConfig.Large, "Large") })
            {
                MenuItem Item = new MenuItem { Header = Label, IsCheckable = true };

                Item.Click += (s, e) => WidgetStore.Resize(Config, Size);
                Menu.Items.Add(Item);
            }

            Made.Click += (s, e) =>
            {
                for (int Index = 0; Index < Menu.Items.Count; Index++) ((MenuItem)Menu.Items[Index]).IsChecked = WidgetConfig.Sizes[Index] == Config.Size;

                Menu.IsOpen = true;
            };

            return Made;
        }

        #region Dragging to rearrange

        private static bool OnControl(object Source)
        {
            for (DependencyObject Step = Source as DependencyObject; Step != null; Step = Step is Visual ? VisualTreeHelper.GetParent(Step) : LogicalTreeHelper.GetParent(Step))
            {
                if (Step is ButtonBase || Step is TextBoxBase) return true;
                if (Step is WidgetTile) return false;
            }

            return false;
        }

        protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnPreviewMouseLeftButtonDown(e);

            Pressed = WidgetZone.Editing && !OnControl(e.OriginalSource) ? e.GetPosition(this) : (Point?)null;
        }

        protected override void OnPreviewMouseMove(MouseEventArgs e)
        {
            base.OnPreviewMouseMove(e);

            if (Pressed == null || e.LeftButton != MouseButtonState.Pressed) return;

            Vector Moved = e.GetPosition(this) - Pressed.Value;

            if (Math.Abs(Moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(Moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;

            Pressed = null;
            Opacity = 0.45;

            try { DragDrop.DoDragDrop(this, new DataObject(DragFormat, Config.Id), DragDropEffects.Move); }
            finally { Opacity = 1; }
        }

        protected override void OnDragOver(DragEventArgs e)
        {
            base.OnDragOver(e);

            e.Effects = WidgetZone.Editing && e.Data.GetDataPresent(DragFormat) ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        }

        protected override void OnDrop(DragEventArgs e)
        {
            base.OnDrop(e);

            if (!WidgetZone.Editing || !(e.Data.GetData(DragFormat) is string Id)) return;

            WidgetStore.MoveTo(WidgetStore.Layout.Dashboard.Concat(WidgetStore.Layout.Sidebar).FirstOrDefault(Each => Each.Id == Id), Config);

            e.Handled = true;
        }

        #endregion
    }

    /// <summary>
    /// Lays widgets out on a grid of equal cells that fills the width: as many columns as fit, each widget taking one or two cells
    /// across and down. Widgets keep their order and drop into the first gap that is big enough.
    /// </summary>
    public sealed class WidgetPanel : Panel
    {
        private const double MinColumnWidth = 228, RowHeight = 152, Gap = 12;

        protected override Size MeasureOverride(Size Available)
        {
            double Width = double.IsInfinity(Available.Width) ? 960 : Available.Width;
            Rect[] Slots = Place(Width, out double Height);

            for (int Index = 0; Index < InternalChildren.Count; Index++) InternalChildren[Index].Measure(Slots[Index].Size);

            return new Size(Width, Height);
        }

        protected override Size ArrangeOverride(Size Final)
        {
            Rect[] Slots = Place(Final.Width, out _);

            for (int Index = 0; Index < InternalChildren.Count; Index++) InternalChildren[Index].Arrange(Slots[Index]);

            return Final;
        }

        private Rect[] Place(double Width, out double Height)
        {
            int Columns = Math.Max(1, (int)Math.Floor((Width + Gap) / (MinColumnWidth + Gap)));
            double Cell = Math.Max(1, (Width - Gap * (Columns - 1)) / Columns);

            List<bool[]> Taken = new List<bool[]>();
            Rect[] Slots = new Rect[InternalChildren.Count];

            bool Free(int Row, int Column, int Across, int Down)
            {
                for (int R = Row; R < Row + Down; R++)
                    for (int C = Column; C < Column + Across; C++)
                        if (R < Taken.Count && Taken[R][C])
                            return false;

                return true;
            }

            for (int Index = 0; Index < InternalChildren.Count; Index++)
            {
                WidgetConfig Config = (InternalChildren[Index] as WidgetTile)?.Config;
                int Across = Math.Min(Config?.Columns ?? 1, Columns), Down = Config?.Rows ?? 1;
                bool Placed = false;

                for (int Row = 0; !Placed; Row++)
                    for (int Column = 0; Column + Across <= Columns && !Placed; Column++)
                        if (Free(Row, Column, Across, Down))
                        {
                            while (Taken.Count < Row + Down) Taken.Add(new bool[Columns]);

                            for (int R = Row; R < Row + Down; R++)
                                for (int C = Column; C < Column + Across; C++)
                                    Taken[R][C] = true;

                            Slots[Index] = new Rect(Column * (Cell + Gap), Row * (RowHeight + Gap), Across * Cell + (Across - 1) * Gap, Down * RowHeight + (Down - 1) * Gap);
                            Placed = true;
                        }
            }

            Height = Taken.Count == 0 ? 0 : Taken.Count * RowHeight + (Taken.Count - 1) * Gap;

            return Slots;
        }
    }

    /// <summary>Keeps a panel filled with the widgets of one place (the Dashboard or the sidebar) as they are added, removed and rearranged.</summary>
    public sealed class WidgetZone
    {
        /// <summary>Whether the customize buttons are showing on every widget.</summary>
        public static bool Editing { get; private set; }

        public static event Action EditingChanged;

        public static void SetEditing(bool On)
        {
            if (Editing == On) return;

            Editing = On;

            EditingChanged?.Invoke();
        }

        private readonly Panel Host;
        private readonly bool Sidebar;
        private readonly Dictionary<string, WidgetTile> Tiles = new Dictionary<string, WidgetTile>();

        /// <summary>Raised after the widgets shown have changed.</summary>
        public event Action Rebuilt;

        public int Count => Host.Children.Count;

        // Both zones live as long as the main window, so the static events they listen to never need removing.
        public WidgetZone(Panel Host, bool Sidebar)
        {
            this.Host = Host;
            this.Sidebar = Sidebar;

            WidgetStore.Changed += Rebuild;
            EditingChanged += () => { foreach (WidgetTile Tile in Tiles.Values) Tile.Refresh(); };

            Rebuild();
        }

        private void Rebuild()
        {
            List<WidgetConfig> Wanted = Sidebar ? WidgetStore.Layout.Sidebar : WidgetStore.Layout.Dashboard;

            Host.Children.Clear();

            foreach (string Gone in Tiles.Keys.Where(Id => !Wanted.Any(Each => Each.Id == Id)).ToList()) Tiles.Remove(Gone);

            foreach (WidgetConfig Config in Wanted)
            {
                if (!Tiles.TryGetValue(Config.Id, out WidgetTile Tile)) Tiles[Config.Id] = Tile = new WidgetTile(Config, Sidebar);

                Tile.Refresh();
                Tile.RebuildIfResized(); // the clock's size, the accounts summary and quick launch's layout follow the tile's size

                Host.Children.Add(Tile);
            }

            Host.InvalidateMeasure();

            Rebuilt?.Invoke();
        }
    }

    /// <summary>A widget's name and its own settings.</summary>
    public static class WidgetSettingsDialog
    {
        public static void Show(WidgetTile Tile)
        {
            Style Shared(string Key) => (Style)Application.Current.FindResource(Key);

            WidgetKind Kind = WidgetCatalog.Find(Tile.Config.Type);
            StackPanel Rows = new StackPanel();

            TextBox Name = new TextBox { Width = 220, Text = Tile.Config.Title ?? string.Empty, MaxLength = 40 };

            Name.TextChanged += (s, e) =>
            {
                Tile.Config.Title = string.IsNullOrWhiteSpace(Name.Text) ? null : Name.Text.Trim();
                Tile.Refresh();

                WidgetStore.Save();
            };

            ThemeForms.Line(Rows, "Name", Name, $"Leave empty to call it \"{Kind.Title}\".");

            Tile.Widget.BuildSettings(Rows);

            Button Done = new Button { Content = "Done", MinWidth = 96, IsDefault = true, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0), Style = Shared("AccentButton") };

            StackPanel Body = new StackPanel { Margin = new Thickness(24, 18, 24, 20) };

            Body.Children.Add(new TextBlock { Text = Kind.About + ".", Style = Shared("Hint"), Margin = new Thickness(0, 0, 0, 8) });
            Body.Children.Add(Rows);
            Body.Children.Add(Done);

            Window Dialog = new Window
            {
                Title = Kind.Title + " widget",
                Width = 480,
                SizeToContent = SizeToContent.Height,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = Window.GetWindow(Tile),
                Icon = Ui.AppIcon,
                Content = Body
            };

            Done.Click += (s, e) => Dialog.Close();

            Dialog.ShowDialog();
        }
    }
}
