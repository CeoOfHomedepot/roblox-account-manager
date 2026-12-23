using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.UI.Theming;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// The app's icon next to the clock (the notification area): a click opens the window, a right-click opens a menu
    /// that also works while the window is hidden.
    ///
    /// Written on Shell_NotifyIcon directly (the app is WPF only), with a hidden window of its own for the icon's
    /// messages. Everything here runs on the interface thread, and nothing runs until the icon is used.
    /// </summary>
    internal sealed class TrayIcon : IDisposable
    {
        public const string ShowKey = "ShowTrayIcon";
        public const string CloseToTrayKey = "CloseToTray";
        public const string StartHiddenKey = "StartInTray";

        private const int CallbackMessage = 0x8000 + 0x42; // WM_APP + 0x42
        private const int MostPresets = 30, MostWindows = 40; // a longer menu is no use

        private static TrayIcon Current;

        /// <summary>Whether the icon is really there.</summary>
        public static bool IsShowing => Current?.Added == true;

        /// <summary>Closing the window hides it instead. Only while the icon is really there, or the app would be out of reach.</summary>
        public static bool CloseHides => IsShowing && Setting(CloseToTrayKey);

        /// <summary>Whether an app that Windows started stays next to the clock instead of opening its window.</summary>
        public static bool StartsHidden => IsShowing && Setting(StartHiddenKey);

        private static bool Setting(string Key) => AccountManager.General.Get<bool>(Key);

        private readonly HwndSource Source;
        private readonly uint TaskbarCreated;
        private IntPtr Icon;
        private bool Added, MenuOpen;

        /// <summary>Adds or removes the icon to match the setting. Call at start-up and when the setting changes.</summary>
        public static void Apply()
        {
            if (!Setting(ShowKey)) Remove();
            else if (Current == null)
                try { Current = new TrayIcon(); }
                catch (Exception x) { Program.Logger.Error($"Could not create the tray icon: {x.Message}"); }
        }

        /// <summary>Takes the icon away: the app is closing, or the setting was turned off.</summary>
        public static void Remove()
        {
            Current?.Dispose();
            Current = null;
        }

        private TrayIcon()
        {
            // Not a message-only window: the menu needs one that can be in front, or it won't close on a click elsewhere,
            // and only a top-level window is told that the taskbar started again.
            Source = new HwndSource(new HwndSourceParameters(MessageBox.DefaultCaption + " tray", 0, 0)
            {
                WindowStyle = unchecked((int)0x80000000), // WS_POPUP, never shown
                ExtendedWindowStyle = 0x00000080 // WS_EX_TOOLWINDOW: no taskbar button
            });

            Source.AddHook(WndProc);

            TaskbarCreated = RegisterWindowMessage("TaskbarCreated"); // Explorer restarted: every icon has to be added again

            // While the app runs as administrator, Windows would block these messages from Explorer, which does not
            ChangeWindowMessageFilterEx(Source.Handle, CallbackMessage, MSGFLT_ALLOW, IntPtr.Zero);
            ChangeWindowMessageFilterEx(Source.Handle, TaskbarCreated, MSGFLT_ALLOW, IntPtr.Zero);

            Add();
        }

        private void Add()
        {
            if (Icon == IntPtr.Zero) Icon = LoadIcon();

            NOTIFYICONDATA Data = NewData();

            Shell_NotifyIcon(NIM_DELETE, ref Data); // TaskbarCreated also comes on some display changes, with the icon still there: adding it would fail

            Data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP;
            Data.uCallbackMessage = CallbackMessage;
            Data.hIcon = Icon;
            Data.szTip = MessageBox.DefaultCaption;

            // A busy taskbar (signing in, Explorer starting again) can add the icon and still report a failure: then it can be changed
            Added = Shell_NotifyIcon(NIM_ADD, ref Data) || Shell_NotifyIcon(NIM_MODIFY, ref Data);

            if (!Added)
            {
                Program.Logger.Warn("The tray icon could not be added (the taskbar may still be starting); it is added when the taskbar says it is ready");
                return;
            }

            Data.uVersion = NOTIFYICON_VERSION_4;
            Shell_NotifyIcon(NIM_SETVERSION, ref Data);
        }

        /// <summary>The icon built into the exe, at the size used next to the clock.</summary>
        private static IntPtr LoadIcon()
        {
            uint Size = (uint)Math.Max(16, GetSystemMetricsForDpi(SM_CXSMICON, GetDpiForSystem()));

            SHDefExtractIcon(Environment.ProcessPath, 0, 0, out IntPtr Icon, IntPtr.Zero, Size); // Windows' "large" one, at the size asked for

            return Icon;
        }

        /// <summary>Shows a Windows notification from the icon. Notifier decides when. False when the taskbar did not take it.</summary>
        public static bool Notify(string Title, string Text)
        {
            if (!IsShowing) return false;

            NOTIFYICONDATA Data = Current.NewData();

            Data.uFlags = NIF_INFO | NIF_SHOWTIP; // without the second, the icon can lose its tooltip
            Data.szInfoTitle = Title;
            Data.szInfo = Text; // both are cut off at the room they have

            return Shell_NotifyIcon(NIM_MODIFY, ref Data);
        }

        private NOTIFYICONDATA NewData() => new NOTIFYICONDATA { cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(), hWnd = Source.Handle, uID = 1 };

        private IntPtr WndProc(IntPtr Window, int Message, IntPtr WParam, IntPtr LParam, ref bool Handled)
        {
            if (TaskbarCreated != 0 && Message == TaskbarCreated) Add();
            else if (Message == CallbackMessage)
            {
                Handled = true;

                switch ((int)(LParam.ToInt64() & 0xFFFF))
                {
                    case NIN_SELECT:
                    case NIN_KEYSELECT:
                    case NIN_BALLOONUSERCLICK: // a notification was clicked
                        Ui.Post(() => MainWindow.Instance?.BringUp());
                        break;

                    case WM_CONTEXTMENU:
                        ShowMenu();
                        break;
                }
            }

            return IntPtr.Zero;
        }

        public void Dispose()
        {
            NOTIFYICONDATA Data = NewData();

            Shell_NotifyIcon(NIM_DELETE, ref Data);
            Added = false;

            if (Icon != IntPtr.Zero) DestroyIcon(Icon);

            Source.Dispose();
        }

        #region Menu

        /// <summary>
        /// The standard Windows popup menu, which always closes on a click elsewhere and works with the keyboard. A WPF menu
        /// opened from here sometimes closed by itself at once, and this menu is the way to quit while the window is hidden.
        /// </summary>
        private void ShowMenu()
        {
            if (MenuOpen) return;

            if (ComponentDispatcher.IsThreadModal) // a dialog is waiting for an answer: the menu must not get round it
            {
                MainWindow.Instance?.BringUp();
                return;
            }

            List<Action> Commands = new List<Action>(); // the menu's ids are places in this list, from 1
            IntPtr Root = CreatePopupMenu();

            MenuOpen = true;

            try
            {
                Fill(Root, Commands);
                SetMenuDefaultItem(Root, 1, 0); // Open, in bold: what a click on the icon does

                UseDarkMenus(ThemeEngine.IsDark);

                GetCursorPos(out POINT At);
                SetForegroundWindow(Source.Handle); // or the menu would not close on a click elsewhere; WM_NULL after it is part of the same documented pattern

                int Picked = TrackPopupMenuEx(Root, TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_NONOTIFY | (GetSystemMetrics(SM_MENUDROPALIGNMENT) != 0 ? TPM_RIGHTALIGN : 0), At.X, At.Y, Source.Handle, IntPtr.Zero);

                PostMessage(Source.Handle, 0, IntPtr.Zero, IntPtr.Zero);

                if (Picked > 0) Ui.Post(Commands[Picked - 1]);
            }
            finally
            {
                DestroyMenu(Root); // and the submenus in it
                MenuOpen = false;
            }
        }

        /// <summary>Puts the entries in the menu as they are right now, and what each one does in the list.</summary>
        private static void Fill(IntPtr Root, List<Action> Commands)
        {
            void Add(IntPtr Menu, string Text, Action Clicked)
            {
                Commands.Add(Clicked);
                AppendMenu(Menu, MF_STRING, Commands.Count, Text.Replace("&", "&&")); // a single & would underline the next letter
            }

            void AddList(string Title, string WhenEmpty, IEnumerable<(string Text, Action Clicked)> Entries)
            {
                IntPtr Menu = CreatePopupMenu();

                AppendMenu(Root, MF_POPUP, Menu, Title);

                foreach ((string Text, Action Clicked) in Entries) Add(Menu, Text, Clicked);

                if (GetMenuItemCount(Menu) == 0) AppendMenu(Menu, MF_GRAYED, 0, WhenEmpty);
            }

            Add(Root, "Open", () => MainWindow.Instance?.BringUp());
            AppendMenu(Root, MF_SEPARATOR, 0, null);

            bool Launching = AccountManager.Progress.Active; // another launch would cut it short, and with the window hidden nobody would see that

            AddList("Launch preset", Launching ? "Accounts are still being launched" : "No presets saved yet", LaunchPresets.Snapshot().Take(Launching ? 0 : MostPresets)
                .Select(Preset => (Preset.Name, (Action)(() => AccountsPage.RunPreset(Preset)))));
            AddList("Show Roblox window", "No Roblox window is open", WindowNames.AccountWindows().Take(MostWindows)
                .Select(Open => (Open.Name, (Action)(() => WindowNames.BringToFront(Open.Window)))));
            Add(Root, "Close all Roblox", AccountsPage.CloseAllRoblox);

            AppendMenu(Root, MF_SEPARATOR, 0, null);

            if (Updater.ReadyDescription != null) Add(Root, "Restart to install the update", Updater.RestartToInstall);

            Add(Root, "Exit", () => MainWindow.Instance?.ExitApp());
        }

        /// <summary>
        /// Has Windows draw this app's menus dark or light like the theme. Not a documented API (used by many apps since
        /// Windows 10 1903): on a Windows without it the menu just stays light.
        /// </summary>
        private static void UseDarkMenus(bool Dark)
        {
            try
            {
                SetPreferredAppMode(Dark ? 2 : 3); // ForceDark / ForceLight
                FlushMenuThemes();
            }
            catch (Exception x) when (x is EntryPointNotFoundException || x is DllNotFoundException) { }
        }

        #endregion

        #region Win32

        private const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
        private const uint NIF_MESSAGE = 0x01, NIF_ICON = 0x02, NIF_TIP = 0x04, NIF_INFO = 0x10, NIF_SHOWTIP = 0x80;
        private const uint NOTIFYICON_VERSION_4 = 4, MSGFLT_ALLOW = 1;
        private const int NIN_SELECT = 0x400, NIN_KEYSELECT = 0x401, NIN_BALLOONUSERCLICK = 0x405, WM_CONTEXTMENU = 0x7B;
        private const uint MF_STRING = 0x0, MF_GRAYED = 0x1, MF_POPUP = 0x10, MF_SEPARATOR = 0x800;
        private const uint TPM_RIGHTBUTTON = 0x2, TPM_RIGHTALIGN = 0x8, TPM_NONOTIFY = 0x80, TPM_RETURNCMD = 0x100;
        private const int SM_MENUDROPALIGNMENT = 40, SM_CXSMICON = 49;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NOTIFYICONDATA
        {
            public uint cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
            public uint dwState;
            public uint dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
            public uint uVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "Shell_NotifyIconW")] private static extern bool Shell_NotifyIcon(uint Message, ref NOTIFYICONDATA Data);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHDefExtractIconW")] private static extern int SHDefExtractIcon(string File, int Index, uint Flags, out IntPtr Large, IntPtr Small, uint Size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterWindowMessageW")] private static extern uint RegisterWindowMessage(string Name);
        [DllImport("user32.dll")] private static extern bool ChangeWindowMessageFilterEx(IntPtr Window, uint Message, uint Action, IntPtr ChangeInfo);
        [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
        [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr Menu);
        [DllImport("user32.dll")] private static extern int GetMenuItemCount(IntPtr Menu);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "AppendMenuW")] private static extern bool AppendMenu(IntPtr Menu, uint Flags, nint Id, string Text);
        [DllImport("user32.dll")] private static extern bool SetMenuDefaultItem(IntPtr Menu, uint Item, uint ByPosition);
        [DllImport("user32.dll")] private static extern int TrackPopupMenuEx(IntPtr Menu, uint Flags, int X, int Y, IntPtr Window, IntPtr Params);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT Point);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr Window, uint Message, IntPtr WParam, IntPtr LParam);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr Window);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr Icon);
        [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int Index);
        [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int Index, uint Dpi);
        [DllImport("uxtheme.dll", EntryPoint = "#135")] private static extern int SetPreferredAppMode(int Mode);
        [DllImport("uxtheme.dll", EntryPoint = "#136")] private static extern void FlushMenuThemes();

        #endregion
    }
}
