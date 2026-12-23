using RBX_Alt_Manager.UI;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Input;

namespace RBX_Alt_Manager.Classes
{
    internal enum HotkeyAction { PanicStop = 1, LaunchSelected = 2, ShowWindow = 3 }

    /// <summary>
    /// Keys that work whatever program is in front. None is set until the user picks one in Settings.
    ///
    /// They are registered with Windows (RegisterHotKey), so the app only hears about those exact keys and never sees
    /// anything else that is typed. They have a small thread of their own, which exists only while a hotkey is set: the
    /// panic stop has to work even while the window is busy.
    /// </summary>
    internal static class Hotkeys
    {
        public static readonly HotkeyAction[] Actions = { HotkeyAction.PanicStop, HotkeyAction.LaunchSelected, HotkeyAction.ShowWindow };

        public static string KeyOf(HotkeyAction Action) => "Hotkey" + Action;

        private sealed class Listener
        {
            public Thread Thread;
            public uint ThreadId;
            public readonly ManualResetEventSlim Ready = new ManualResetEventSlim();
        }

        private static readonly object Sync = new object();
        private static Listener Current;
        private static bool Started, Stopped;
        private static readonly HashSet<HotkeyAction> Refused = new HashSet<HotkeyAction>();

        /// <summary>True when Windows would not give the app this action's keys (another program, or another action here, has them).</summary>
        public static bool IsRefused(HotkeyAction Action) { lock (Refused) return Refused.Contains(Action); }

        public static void Start()
        {
            Started = true;
            Apply();
        }

        /// <summary>Registers the saved hotkeys, replacing the ones before. Waits for that, so <see cref="IsRefused"/> is right afterwards.</summary>
        public static void Apply()
        {
            lock (Sync)
            {
                End();

                if (!Started || Stopped) return;

                List<(HotkeyAction Action, uint Modifiers, uint Key)> Wanted = new List<(HotkeyAction, uint, uint)>();

                foreach (HotkeyAction Action in Actions)
                    if (TryParse(AccountManager.General?.Get(KeyOf(Action)), out ModifierKeys Modifiers, out Key Key))
                        Wanted.Add((Action, (uint)Modifiers, (uint)KeyInterop.VirtualKeyFromKey(Key))); // ModifierKeys has Windows' own values

                if (Wanted.Count == 0) return;

                Listener New = new Listener();

                New.Thread = new Thread(() => Listen(New, Wanted), 256 * 1024) { IsBackground = true, Name = "Hotkeys" };
                New.Thread.Start();
                New.Ready.Wait();

                Current = New;
            }
        }

        /// <summary>Lets go of every hotkey until <see cref="Apply"/>, so new keys can be pressed in Settings without setting off the old ones.</summary>
        public static void Pause() { lock (Sync) End(); }

        public static void Stop()
        {
            lock (Sync)
            {
                Stopped = true;
                End();
            }
        }

        private static void End() // under Sync
        {
            lock (Refused) Refused.Clear();

            Listener Old = Current;

            Current = null;

            if (Old == null) return;

            PostThreadMessage(Old.ThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            Old.Thread.Join(2000); // its keys are free again once it has ended
        }

        private static void Listen(Listener Me, List<(HotkeyAction Action, uint Modifiers, uint Key)> Wanted)
        {
            List<int> Registered = new List<int>();

            try
            {
                Me.ThreadId = GetCurrentThreadId();
                PeekMessage(out _, IntPtr.Zero, 0, 0, 0); // makes the thread's message queue, so the quit message below always has somewhere to go

                foreach ((HotkeyAction Action, uint Modifiers, uint Key) in Wanted)
                    if (RegisterHotKey(IntPtr.Zero, (int)Action, Modifiers | MOD_NOREPEAT, Key)) Registered.Add((int)Action);
                    else
                    {
                        lock (Refused) Refused.Add(Action);

                        Program.Logger.Warn($"The hotkey for {Action} could not be set: another program or action is using those keys");
                    }
            }
            catch (Exception x) { Program.Logger.Error($"Hotkeys could not be set: {x}"); }
            finally { Me.Ready.Set(); }

            while (GetMessage(out MSG Message, IntPtr.Zero, 0, 0) > 0)
                if (Message.message == WM_HOTKEY)
                    try { Run((HotkeyAction)(int)Message.wParam); }
                    catch (Exception x) { Program.Logger.Error($"A hotkey failed: {x}"); }

            foreach (int Id in Registered) UnregisterHotKey(IntPtr.Zero, Id);
        }

        private static void Run(HotkeyAction Action)
        {
            Program.Logger.Info($"Hotkey pressed: {Action}");

            switch (Action)
            {
                case HotkeyAction.PanicStop: PanicStop(); break;
                case HotkeyAction.LaunchSelected: Ui.Post(LaunchSelected); break;
                case HotkeyAction.ShowWindow: Ui.Post(() => MainWindow.Instance?.ShowOrMinimize()); break;
            }
        }

        /// <summary>The panic stop, without asking.</summary>
        internal static void PanicStop()
        {
            // Not on the interface's thread, which may be busy, nor on a pool thread, which may have to be waited for
            if (AccountManager.Instance is AccountManager Manager)
                new Thread(() =>
                {
                    try { Manager.PanicStop(); }
                    catch (Exception x) { Program.Logger.Error($"The panic stop failed: {x}"); }
                }) { IsBackground = true, Name = "Panic stop" }.Start();
        }

        private static void LaunchSelected()
        {
            if (AccountManager.Progress.Active) return; // starting another launch would cut the running one short

            // Nothing to launch: the window is brought up, where the accounts and the game are chosen
            if (AccountManager.SelectedAccounts.Count == 0 || string.IsNullOrWhiteSpace(AccountManager.State.PlaceId)) MainWindow.Instance?.BringUp();
            else AccountManager.Instance.JoinServer();
        }

        #region Keys as text

        public static string Format(ModifierKeys Modifiers, Key Key)
        {
            string Text = string.Empty;

            if (Modifiers.HasFlag(ModifierKeys.Control)) Text += "Ctrl+";
            if (Modifiers.HasFlag(ModifierKeys.Alt)) Text += "Alt+";
            if (Modifiers.HasFlag(ModifierKeys.Shift)) Text += "Shift+";

            return Text + (Key >= Key.D0 && Key <= Key.D9 ? ((char)('0' + (Key - Key.D0))).ToString() : Key.ToString());
        }

        /// <summary>Reads what <see cref="Format"/> wrote. False for empty text and for keys that may not be a hotkey.</summary>
        public static bool TryParse(string Text, out ModifierKeys Modifiers, out Key Key)
        {
            Modifiers = ModifierKeys.None;
            Key = Key.None;

            if (string.IsNullOrWhiteSpace(Text)) return false;

            string[] Parts = Text.Split('+');

            for (int i = 0; i < Parts.Length - 1; i++)
                switch (Parts[i].Trim().ToLowerInvariant())
                {
                    case "ctrl": Modifiers |= ModifierKeys.Control; break;
                    case "alt": Modifiers |= ModifierKeys.Alt; break;
                    case "shift": Modifiers |= ModifierKeys.Shift; break;
                    default: return false;
                }

            string Name = Parts[Parts.Length - 1].Trim();

            if (Name.Length == 1 && Name[0] >= '0' && Name[0] <= '9') Key = Key.D0 + (Name[0] - '0');
            else if (!Enum.TryParse(Name, true, out Key) || !Enum.IsDefined(Key)) return false;

            return WhyNot(Modifiers, Key) == null;
        }

        /// <summary>
        /// Null when the keys can be a hotkey, otherwise why not. A hotkey is taken from every other program, so plain keys
        /// and the usual Ctrl+letter shortcuts are refused: a panic stop on "R" or Ctrl+C would close every game by accident.
        /// </summary>
        public static string WhyNot(ModifierKeys Modifiers, Key Key)
        {
            if (Key == Key.None || KeyInterop.VirtualKeyFromKey(Key) == 0 || Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return "Press a key";
            if (Modifiers.HasFlag(ModifierKeys.Windows)) return "Windows keeps the Win key for itself";
            if (Key is Key.Escape or Key.Tab or Key.Enter or Key.Space or Key.Back or Key.CapsLock) return "That key can't be used";
            if (Key == Key.F4 && Modifiers.HasFlag(ModifierKeys.Alt)) return "Alt+F4 closes windows";
            if (Key == Key.Delete && Modifiers.HasFlag(ModifierKeys.Control) && Modifiers.HasFlag(ModifierKeys.Alt)) return "Windows uses those keys";

            bool Rare = (Key >= Key.F1 && Key <= Key.F24) || Key is Key.Pause or Key.Scroll;
            int Held = (Modifiers.HasFlag(ModifierKeys.Control) ? 1 : 0) + (Modifiers.HasFlag(ModifierKeys.Alt) ? 1 : 0) + (Modifiers.HasFlag(ModifierKeys.Shift) ? 1 : 0);

            return Rare || Held >= 2 ? null : "Hold two of Ctrl, Alt and Shift";
        }

        /// <summary>
        /// True when the keys type a character on the user's keyboard: Ctrl+Alt is the same as AltGr, so on a German one
        /// Ctrl+Alt+Q is "@". Call on the interface thread.
        /// </summary>
        public static bool TypesText(ModifierKeys Modifiers, Key Key)
        {
            if (!Modifiers.HasFlag(ModifierKeys.Control) || !Modifiers.HasFlag(ModifierKeys.Alt)) return false;

            byte[] Held = new byte[256];
            char[] Typed = new char[8];
            uint Code = (uint)KeyInterop.VirtualKeyFromKey(Key);

            Held[0x11] = Held[0x12] = 0x80; // Ctrl and Alt
            if (Modifiers.HasFlag(ModifierKeys.Shift)) Held[0x10] = 0x80;

            int Count = ToUnicode(Code, MapVirtualKey(Code, 0), Held, Typed, Typed.Length, 4); // 4: leaves the keyboard's state alone

            return Count < 0 || (Count > 0 && !char.IsControl(Typed[0]));
        }

        #endregion

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int ToUnicode(uint Key, uint ScanCode, byte[] State, [Out] char[] Text, int Size, uint Flags);
        [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint Code, uint Type);

        private const uint MOD_NOREPEAT = 0x4000, WM_HOTKEY = 0x0312, WM_QUIT = 0x0012;

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

        [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr Window, int Id, uint Modifiers, uint Key);
        [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr Window, int Id);
        [DllImport("user32.dll")] private static extern int GetMessage(out MSG Message, IntPtr Window, uint First, uint Last);
        [DllImport("user32.dll")] private static extern bool PeekMessage(out MSG Message, IntPtr Window, uint First, uint Last, uint Remove);
        [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint ThreadId, uint Message, IntPtr WParam, IntPtr LParam);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    }
}
