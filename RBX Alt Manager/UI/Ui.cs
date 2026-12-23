using RBX_Alt_Manager.Classes;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace RBX_Alt_Manager.UI
{
    /// <summary>Small helpers for talking to the interface from anywhere in the app.</summary>
    public static class Ui
    {
        public static Dispatcher Dispatcher => Application.Current?.Dispatcher;

        /// <summary>Runs on the interface thread and waits for it. Safe to call from any thread, including the interface thread itself.</summary>
        public static void Invoke(Action Work)
        {
            Dispatcher Target = Dispatcher;

            if (Target == null || Target.CheckAccess()) Work();
            else if (!Target.HasShutdownStarted) Target.Invoke(Work);
        }

        /// <summary>Queues work for the interface thread without waiting for it.</summary>
        public static void Post(Action Work)
        {
            Dispatcher Target = Dispatcher;

            if (Target != null && !Target.HasShutdownStarted) Target.BeginInvoke(Work);
        }

        /// <summary>
        /// The window for a dialog that is about to open to sit on top of: whichever of ours is active, otherwise the main window.
        /// Never the quick search: that would close under the dialog, and take it along or leave another program in front after it.
        /// </summary>
        public static Window ActiveWindow
        {
            get
            {
                if (Application.Current == null) return null;

                QuickSearch.PutAway();

                Window Active = Application.Current.Windows.OfType<Window>().FirstOrDefault(Candidate => Candidate.IsActive && Candidate.IsVisible);

                if (Active != null) return Active;

                Window Main = Application.Current.MainWindow;

                return Main != null && Main.IsVisible ? Main : null;
            }
        }

        private static bool OwnersReturn;

        /// <summary>
        /// Makes the window that another one sits on top of the one in use again when that other one closes. Left to itself, Windows
        /// brings another program to the front instead once the closing window has had a message or dialog of its own, and the whole
        /// app seems to minimize.
        /// </summary>
        internal static void ReturnToOwners()
        {
            if (OwnersReturn) return;

            OwnersReturn = true;

            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((Sender, Args) =>
            {
                if (!(Sender is Window Opened)) return;

                Opened.Closing -= ActivateOwner; // it can load more than once
                Opened.Closing += ActivateOwner;
            }));
        }

        private static void ActivateOwner(object Sender, System.ComponentModel.CancelEventArgs e)
        {
            Window Closing = (Window)Sender;

            // Only from the window in use: one that closes behind another program must not bring the app up. The owner of a modal
            // dialog can't be used yet; WPF goes back to that one itself.
            if (e.Cancel || !Closing.IsActive || !(Closing.Owner is Window Owner) || !Owner.IsVisible || Owner.WindowState == WindowState.Minimized) return;

            if (IsWindowEnabled(new WindowInteropHelper(Owner).Handle)) Owner.Activate();
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowEnabled(IntPtr Window);

        /// <summary>Copies text to the clipboard. The clipboard is shared with every other program and is sometimes briefly locked, so this retries.</summary>
        public static void Copy(string Text)
        {
            if (string.IsNullOrEmpty(Text)) return;

            Invoke(() =>
            {
                for (int Attempt = 0; Attempt < 5; Attempt++)
                    try { Clipboard.SetDataObject(Text, true); return; }
                    catch (System.Runtime.InteropServices.COMException) { Thread.Sleep(40); }
            });
        }

        /// <summary>
        /// Copies a cookie, password or launch ticket. Unlike <see cref="Copy"/> it is kept out of Windows clipboard history and
        /// cloud clipboard sync, is gone when the app closes, and is cleared after <see cref="SecretLifetime"/> if it is still there.
        /// </summary>
        public static void CopySecret(string Text)
        {
            if (string.IsNullOrEmpty(Text)) return;

            Invoke(() =>
            {
                DataObject Data = new DataObject();

                Data.SetText(Text);
                Data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[] { 0, 0, 0, 0 }));
                Data.SetData("CanIncludeInClipboardHistory", new MemoryStream(new byte[] { 0, 0, 0, 0 }));
                Data.SetData("CanUploadToCloudClipboard", new MemoryStream(new byte[] { 0, 0, 0, 0 }));

                for (int Attempt = 0; Attempt < 5; Attempt++)
                    try
                    {
                        Clipboard.SetDataObject(Data, false); // false: not left behind on the clipboard when the app exits
                        break;
                    }
                    catch (System.Runtime.InteropServices.COMException) { Thread.Sleep(40); }

                DispatcherTimer Clear = new DispatcherTimer { Interval = SecretLifetime };

                Clear.Tick += (s, e) =>
                {
                    Clear.Stop();

                    try { if (Clipboard.ContainsText() && Clipboard.GetText() == Text) Clipboard.Clear(); } // only if nothing else was copied since
                    catch (System.Runtime.InteropServices.COMException) { }
                };

                Clear.Start();
            });
        }

        public static readonly TimeSpan SecretLifetime = TimeSpan.FromSeconds(30);

        public static string ClipboardText()
        {
            try { return Clipboard.ContainsText() ? Clipboard.GetText() : null; }
            catch (System.Runtime.InteropServices.COMException) { return null; }
        }

        /// <summary>Every control of a type that currently exists inside another (only rows that are on screen exist in a virtualized list).</summary>
        public static System.Collections.Generic.IEnumerable<T> Descendants<T>(DependencyObject Root) where T : DependencyObject
        {
            if (Root == null) yield break;

            for (int i = 0, Count = VisualTreeHelper.GetChildrenCount(Root); i < Count; i++)
            {
                DependencyObject Child = VisualTreeHelper.GetChild(Root, i);

                if (Child is T Match) yield return Match;
                else
                    foreach (T Deeper in Descendants<T>(Child))
                        yield return Deeper;
            }
        }

        private static ImageSource _AppIcon;

        /// <summary>The app's icon, for windows created in code. Loaded once and shared.</summary>
        public static ImageSource AppIcon
        {
            get
            {
                if (_AppIcon == null)
                    try
                    {
                        System.Windows.Media.Imaging.BitmapFrame Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/Roblox Account Manager;component/Resources/app_icon.ico", UriKind.Absolute));

                        Icon.Freeze();

                        _AppIcon = Icon;
                    }
                    catch (Exception x) { Program.Logger.Error($"Could not load the window icon: {x.Message}"); }

                return _AppIcon;
            }
        }

        /// <summary>A brush that will never change, so it can be shared by every control and across threads.</summary>
        public static SolidColorBrush Frozen(byte R, byte G, byte B)
        {
            SolidColorBrush Brush = new SolidColorBrush(Color.FromRgb(R, G, B));

            Brush.Freeze();

            return Brush;
        }
    }

    /// <summary>Icon characters from Segoe Fluent Icons.</summary>
    public static class Glyphs
    {
        public const string Accounts = "";
        public const string Servers = "";
        public const string Performance = "";
        public const string Control = "";
        public const string Settings = "";
        public const string Add = "";
        public const string Delete = "";
        public const string Refresh = "";
        public const string Shuffle = "";
        public const string History = "";
        public const string Save = "";
        public const string Search = "";
        public const string Play = "";
        public const string More = "";
        public const string Copy = "";
        public const string Favorite = "";
        public const string Info = "";
        public const string Warning = "";
        public const string Error = "";
        public const string Question = "";
        public const string Folder = "";
        public const string Globe = "";
        public const string Clear = "";
    }

    #region Converters

    public sealed class NullToCollapsedConverter : IValueConverter
    {
        public object Convert(object Value, Type TargetType, object Parameter, CultureInfo Culture) => Value == null || (Value is string Text && Text.Length == 0) ? Visibility.Collapsed : Visibility.Visible;
        public object ConvertBack(object Value, Type TargetType, object Parameter, CultureInfo Culture) => throw new NotSupportedException();
    }

    /// <summary>Text that may name an account, with its name hidden while usernames are.</summary>
    public sealed class HideNamesConverter : IValueConverter
    {
        public static readonly HideNamesConverter Instance = new HideNamesConverter();

        public object Convert(object Value, Type TargetType, object Parameter, CultureInfo Culture) => HiddenNames.Hide(Value as string);
        public object ConvertBack(object Value, Type TargetType, object Parameter, CultureInfo Culture) => throw new NotSupportedException();
    }

    /// <summary>Group names may start with a number that only exists to order them ("001 Mains"); it is not shown.</summary>
    public sealed class GroupTitleConverter : IValueConverter
    {
        public static readonly GroupTitleConverter Instance = new GroupTitleConverter();

        private static readonly Regex OrderPrefix = new Regex(@"^\d{1,3}\s?", RegexOptions.Compiled);

        public static string Title(string GroupName)
        {
            if (string.IsNullOrEmpty(GroupName)) return "Default";

            string Stripped = OrderPrefix.Replace(GroupName, string.Empty);

            return Stripped.Length > 0 ? Stripped : GroupName;
        }

        public object Convert(object Value, Type TargetType, object Parameter, CultureInfo Culture) => Title(Value as string);
        public object ConvertBack(object Value, Type TargetType, object Parameter, CultureInfo Culture) => throw new NotSupportedException();
    }

    /// <summary>The dot colour for an account's Roblox presence (transparent while offline or unknown).</summary>
    public sealed class PresenceBrushConverter : IValueConverter
    {
        public static readonly PresenceBrushConverter Instance = new PresenceBrushConverter();

        private static readonly Brush Online = Ui.Frozen(0, 162, 255), InGame = Ui.Frozen(2, 183, 87), InStudio = Ui.Frozen(120, 96, 235);

        public static Brush For(UserPresence Presence)
        {
            if (Presence == null || AccountManager.General == null || !AccountManager.General.Get<bool>("ShowPresence")) return Brushes.Transparent;

            switch (Presence.userPresenceType)
            {
                case UserPresenceType.Online: return Online;
                case UserPresenceType.InGame: return InGame;
                case UserPresenceType.InStudio: return InStudio;
                default: return Brushes.Transparent;
            }
        }

        public object Convert(object Value, Type TargetType, object Parameter, CultureInfo Culture) => For(Value as UserPresence);
        public object ConvertBack(object Value, Type TargetType, object Parameter, CultureInfo Culture) => throw new NotSupportedException();
    }

    /// <summary>
    /// The "aging" dot: an account that has not been used for 20 days starts yellow and turns red over the following 10,
    /// as a reminder that its cookie will expire if it is left alone.
    /// </summary>
    public sealed class AgingBrushConverter : IValueConverter
    {
        public static readonly AgingBrushConverter Instance = new AgingBrushConverter();

        private static readonly Brush[] Steps = BuildSteps();

        private static Brush[] BuildSteps()
        {
            Brush[] Built = new Brush[6]; // a handful of shared brushes instead of one per row

            for (int Step = 0; Step < Built.Length; Step++)
            {
                double Mix = Step / (double)(Built.Length - 1);

                Built[Step] = Ui.Frozen((byte)(255 + (250 - 255) * Mix), (byte)(204 + (26 - 204) * Mix), (byte)(77 + (13 - 77) * Mix));
            }

            return Built;
        }

        public object Convert(object Value, Type TargetType, object Parameter, CultureInfo Culture)
        {
            if (!(Value is DateTime LastUse) || LastUse.Year < 2000 || AccountManager.General == null || AccountManager.General.Get<bool>("DisableAgingAlert")) return Brushes.Transparent;

            double DaysOver = (DateTime.Now - LastUse).TotalDays - 20;

            if (DaysOver <= 0) return Brushes.Transparent;

            return Steps[(int)Math.Round(Math.Min(DaysOver / 10, 1) * (Steps.Length - 1))];
        }

        public object ConvertBack(object Value, Type TargetType, object Parameter, CultureInfo Culture) => throw new NotSupportedException();
    }

    /// <summary>"3 days ago" style text for a date.</summary>
    public sealed class RelativeTimeConverter : IValueConverter
    {
        public static readonly RelativeTimeConverter Instance = new RelativeTimeConverter();

        public object Convert(object Value, Type TargetType, object Parameter, CultureInfo Culture)
        {
            if (!(Value is DateTime When) || When.Year < 2000) return string.Empty;

            TimeSpan Ago = DateTime.Now - When;

            if (Ago.TotalMinutes < 1) return "Just now";
            if (Ago.TotalHours < 1) return $"{(int)Ago.TotalMinutes} min ago";
            if (Ago.TotalDays < 1) return $"{(int)Ago.TotalHours} h ago";
            if (Ago.TotalDays < 60) return $"{(int)Ago.TotalDays} d ago";

            return When.ToString("d", Culture);
        }

        public object ConvertBack(object Value, Type TargetType, object Parameter, CultureInfo Culture) => throw new NotSupportedException();
    }

    #endregion
}
