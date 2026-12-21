using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    public enum WindowLayoutMode
    {
        /// <summary>Windows open wherever Roblox puts them.</summary>
        Off,
        /// <summary>Windows keep the chosen size and fill the screen left to right, as many to a row as fit, then the next row.</summary>
        Grid,
        /// <summary>Every Roblox window is resized so that all of them fit on the screen together.</summary>
        Fit
    }

    /// <summary>
    /// Lays Roblox windows out in a grid as they open. Each window takes the first free spot, so a spot left by a
    /// closed window is filled by the next one launched. When the screen is full the grid starts again a little
    /// lower and to the right, so later windows are never hidden exactly behind earlier ones.
    /// </summary>
    public static class WindowArranger
    {
        private const string Mode_Key = "WindowLayout";
        private const string Width_Key = "WindowLayoutWidth";
        private const string Height_Key = "WindowLayoutHeight";
        private const string Screen_Key = "WindowLayoutScreen";
        private const string Gap_Key = "WindowLayoutGap";

        public const int DefaultWidth = 640, DefaultHeight = 480;

        private static readonly object Sync = new object();
        private static readonly List<IntPtr> Slots = new List<IntPtr>(); // index = spot in the grid, IntPtr.Zero = free
        private static readonly HashSet<IntPtr> Ignored = new HashSet<IntPtr>(); // windows that were open before the layout was turned on
        private static DateTime WatchUntil = DateTime.MinValue;
        private static int Watching;

        private static IniSection General => AccountManager.General;

        public static WindowLayoutMode Mode => Enum.TryParse(General?.Get(Mode_Key), true, out WindowLayoutMode Parsed) ? Parsed : WindowLayoutMode.Off;
        public static bool Enabled => Mode != WindowLayoutMode.Off;

        private static int Setting(string Key, int Fallback, int Minimum, int Maximum) =>
            int.TryParse(General?.Get(Key), out int Value) ? Math.Clamp(Value, Minimum, Maximum) : Fallback;

        public static int TileWidth => Setting(Width_Key, DefaultWidth, 100, 10000);
        public static int TileHeight => Setting(Height_Key, DefaultHeight, 100, 10000);
        public static int Gap => Setting(Gap_Key, 0, 0, 200);
        public static int ScreenNumber => Setting(Screen_Key, 1, 1, 16);

        /// <summary>The screens in the order they are numbered in settings: the main screen first, then left to right.</summary>
        public static List<RECT> Screens()
        {
            List<(RECT Work, bool Primary)> Found = new List<(RECT, bool)>();

            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr Monitor, IntPtr Dc, ref RECT Bounds, IntPtr Data) =>
            {
                MONITORINFO Info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };

                if (GetMonitorInfo(Monitor, ref Info)) Found.Add((Info.rcWork, (Info.dwFlags & MONITORINFOF_PRIMARY) != 0));

                return true;
            }, IntPtr.Zero);

            return Found.OrderByDescending(Screen => Screen.Primary).ThenBy(Screen => Screen.Work.Left).ThenBy(Screen => Screen.Work.Top).Select(Screen => Screen.Work).ToList();
        }

        private static RECT ChosenScreen()
        {
            List<RECT> All = Screens();

            if (All.Count == 0) return new RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };

            return All[Math.Min(ScreenNumber, All.Count) - 1];
        }

        /// <summary>
        /// Called when the layout is turned on: windows already open are left where they are until "Arrange now".
        /// </summary>
        public static void Reset()
        {
            lock (Sync)
            {
                Slots.Clear();
                Ignored.Clear();

                foreach (IntPtr Window in RobloxWindows()) Ignored.Add(Window);
            }
        }

        /// <summary>
        /// An account is being launched: watch for its Roblox window for the next 90 seconds and give it a spot.
        /// </summary>
        public static void ExpectWindow()
        {
            if (!Enabled) return;

            lock (Sync) WatchUntil = DateTime.Now.AddSeconds(90);

            if (Interlocked.Exchange(ref Watching, 1) == 1) return;

            _ = Task.Run(async () =>
            {
                try
                {
                    while (Enabled)
                    {
                        await Task.Delay(400);

                        PlaceNewWindows();

                        lock (Sync) if (DateTime.Now > WatchUntil) break;
                    }
                }
                catch (Exception x) { Program.Logger.Error($"Window layout stopped: {x.Message}"); }
                finally { Interlocked.Exchange(ref Watching, 0); }
            });
        }

        /// <summary>Puts every open Roblox window into the layout again, in the order they were opened.</summary>
        public static void ArrangeAll()
        {
            if (!Enabled) return;

            lock (Sync)
            {
                Slots.Clear();
                Ignored.Clear();

                foreach (IntPtr Window in RobloxWindows()) Slots.Add(Window);

                ApplyAll();
            }
        }

        private static void PlaceNewWindows()
        {
            lock (Sync)
            {
                ForgetClosed();

                List<IntPtr> New = RobloxWindows().Where(Window => !Slots.Contains(Window) && !Ignored.Contains(Window)).ToList();

                if (New.Count == 0) return;

                foreach (IntPtr Window in New)
                {
                    int Free = Slots.IndexOf(IntPtr.Zero);

                    if (Free >= 0) Slots[Free] = Window;
                    else Slots.Add(Window);
                }

                if (Mode == WindowLayoutMode.Fit)
                {
                    Compact(); // the sizes depend on how many windows there are, so everyone moves
                    ApplyAll();
                }
                else
                    foreach (IntPtr Window in New) Apply(Window, Slots.IndexOf(Window), Slots.Count);

                // Roblox can still change its own size while it starts up, so put the new windows back once more.
                IntPtr[] Placed = New.ToArray();

                _ = Task.Run(async () =>
                {
                    await Task.Delay(2500);

                    lock (Sync)
                        foreach (IntPtr Window in Placed)
                        {
                            int Index = Slots.IndexOf(Window);

                            if (Index >= 0 && IsWindow(Window)) Apply(Window, Index, Slots.Count);
                        }
                });
            }
        }

        private static void ForgetClosed()
        {
            for (int i = 0; i < Slots.Count; i++)
                if (Slots[i] != IntPtr.Zero && !IsWindow(Slots[i])) Slots[i] = IntPtr.Zero;

            while (Slots.Count > 0 && Slots[^1] == IntPtr.Zero) Slots.RemoveAt(Slots.Count - 1);

            Ignored.RemoveWhere(Window => !IsWindow(Window));
        }

        private static void Compact() => Slots.RemoveAll(Window => Window == IntPtr.Zero);

        private static void ApplyAll()
        {
            for (int i = 0; i < Slots.Count; i++)
                if (Slots[i] != IntPtr.Zero) Apply(Slots[i], i, Slots.Count);
        }

        /// <summary>Where spot <paramref name="Index"/> of <paramref name="Count"/> is, in screen coordinates.</summary>
        public static RECT SpotFor(int Index, int Count, RECT Screen)
        {
            int ScreenWidth = Screen.Right - Screen.Left, ScreenHeight = Screen.Bottom - Screen.Top;
            int Spacing = Gap;
            int Columns, Rows, Width, Height;

            if (Mode == WindowLayoutMode.Fit)
            {
                Count = Math.Max(Count, 1);

                // Pick the number of columns that gives each window the most room at a 16:9 shape.
                (Columns, Rows) = (1, Count);
                double Best = -1;

                for (int Try = 1; Try <= Count; Try++)
                {
                    int TryRows = (Count + Try - 1) / Try;
                    double CellWidth = (ScreenWidth - Spacing * (Try - 1)) / (double)Try;
                    double CellHeight = (ScreenHeight - Spacing * (TryRows - 1)) / (double)TryRows;
                    double Usable = Math.Min(CellWidth, CellHeight * 16 / 9);

                    if (Usable > Best) { Best = Usable; Columns = Try; Rows = TryRows; }
                }

                Width = Math.Max(1, (ScreenWidth - Spacing * (Columns - 1)) / Columns);
                Height = Math.Max(1, (ScreenHeight - Spacing * (Rows - 1)) / Rows);
            }
            else
            {
                Width = Math.Min(TileWidth, ScreenWidth);
                Height = Math.Min(TileHeight, ScreenHeight);
                Columns = Math.Max(1, (ScreenWidth + Spacing) / (Width + Spacing));
                Rows = Math.Max(1, (ScreenHeight + Spacing) / (Height + Spacing));
            }

            int PerScreen = Columns * Rows;
            int Layer = Index / PerScreen, Spot = Index % PerScreen;
            int Shift = (Layer * 32) % Math.Max(32, Math.Min(Width, Height) / 2); // later rounds sit a little lower and to the right

            int Left = Screen.Left + (Spot % Columns) * (Width + Spacing) + Shift;
            int Top = Screen.Top + (Spot / Columns) * (Height + Spacing) + Shift;

            return new RECT { Left = Left, Top = Top, Right = Left + Width, Bottom = Top + Height };
        }

        private static void Apply(IntPtr Window, int Index, int Count)
        {
            try
            {
                RECT Target = SpotFor(Index, Count, ChosenScreen());

                // A minimized window (Performance Mode) keeps being minimized and opens in its spot when restored.
                SetBounds(Window, Target.Left, Target.Top, Target.Right - Target.Left, Target.Bottom - Target.Top, MatchVisibleEdges: true);
            }
            catch (Exception x) { Program.Logger.Error($"Could not move a Roblox window: {x.Message}"); }
        }

        /// <summary>
        /// Sizes a window, and moves it when <paramref name="Left"/> and <paramref name="Top"/> are given (screen coordinates),
        /// without bringing it forward. The one place both the window layout and Performance Mode change a Roblox window:
        /// a minimized window stays minimized and gets the rectangle it opens at when restored; a maximized one is restored first.
        /// </summary>
        /// <param name="MatchVisibleEdges">Grow the window by the invisible resize border Windows 10 and 11 draw around it, so the
        /// visible edges of neighbouring windows meet instead of leaving a gap. Only used when the window is moved.</param>
        public static void SetBounds(IntPtr Window, int? Left, int? Top, int Width, int Height, bool MatchVisibleEdges = false)
        {
            if (Window == IntPtr.Zero) return;

            if (IsIconic(Window))
            {
                // The restored rectangle is in workspace coordinates, which start at the main screen's work area.
                WINDOWPLACEMENT Placement = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };

                if (!GetWindowPlacement(Window, ref Placement)) return;

                RECT Origin = Left != null || Top != null ? Screens().FirstOrDefault() : default;
                int X = Left != null ? Left.Value - Origin.Left : Placement.rcNormalPosition.Left;
                int Y = Top != null ? Top.Value - Origin.Top : Placement.rcNormalPosition.Top;

                Placement.rcNormalPosition = new RECT { Left = X, Top = Y, Right = X + Width, Bottom = Y + Height };
                Placement.flags &= ~WPF_RESTORETOMAXIMIZED; // restore to this size, not maximized
                Placement.showCmd = SW_SHOWMINNOACTIVE;

                SetWindowPlacement(Window, ref Placement);

                return;
            }

            // The layout measures the window's frame below, so it waits for the restore to finish (a maximized window's frame
            // sticks out about 8 px further, which would place it too high). Performance Mode doesn't measure, so it doesn't wait.
            if (IsZoomed(Window))
            {
                if (MatchVisibleEdges) ShowWindow(Window, SW_SHOWNOACTIVATE);
                else ShowWindowAsync(Window, SW_SHOWNOACTIVATE);
            }

            uint Flags = SWP_NOZORDER | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS;

            if (Left == null || Top == null)
            {
                SetWindowPos(Window, IntPtr.Zero, 0, 0, Width, Height, Flags | SWP_NOMOVE);

                return;
            }

            RECT Target = new RECT { Left = Left.Value, Top = Top.Value, Right = Left.Value + Width, Bottom = Top.Value + Height };

            if (MatchVisibleEdges && GetWindowRect(Window, out RECT Outer) && DwmGetWindowAttribute(Window, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT Visible, Marshal.SizeOf<RECT>()) == 0)
            {
                Target.Left -= Visible.Left - Outer.Left;
                Target.Top -= Visible.Top - Outer.Top;
                Target.Right += Outer.Right - Visible.Right;
                Target.Bottom += Outer.Bottom - Visible.Bottom;
            }

            SetWindowPos(Window, IntPtr.Zero, Target.Left, Target.Top, Target.Right - Target.Left, Target.Bottom - Target.Top, Flags);
        }

        /// <summary>Open Roblox windows, oldest process first.</summary>
        private static List<IntPtr> RobloxWindows()
        {
            List<(DateTime Started, IntPtr Window)> Found = new List<(DateTime, IntPtr)>();

            foreach (Process Roblox in Process.GetProcessesByName("RobloxPlayerBeta"))
                using (Roblox)
                {
                    try
                    {
                        IntPtr Window = Roblox.MainWindowHandle;

                        if (Window != IntPtr.Zero && IsWindowVisible(Window)) Found.Add((Roblox.StartTime, Window));
                    }
                    catch { } // the process closed while it was being looked at
                }

            return Found.OrderBy(Entry => Entry.Started).Select(Entry => Entry.Window).ToList();
        }

        #region Win32

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINDOWPLACEMENT { public int length, flags, showCmd; public POINT ptMinPosition, ptMaxPosition; public RECT rcNormalPosition; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

        private delegate bool MonitorEnumProc(IntPtr Monitor, IntPtr Dc, ref RECT Bounds, IntPtr Data);

        private const uint MONITORINFOF_PRIMARY = 1;
        private const int SW_SHOWNOACTIVATE = 4, SW_SHOWMINNOACTIVE = 7;
        private const int WPF_RESTORETOMAXIMIZED = 2;
        private const uint SWP_NOMOVE = 0x0002, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010, SWP_ASYNCWINDOWPOS = 0x4000;
        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

        [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr Dc, IntPtr Clip, MonitorEnumProc Callback, IntPtr Data);
        [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr Monitor, ref MONITORINFO Info);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr Window);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr Window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr Window);
        [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr Window);
        [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr Window, int Command);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr Window, int Command);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr Window, out RECT Rect);
        [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr Window, ref WINDOWPLACEMENT Placement);
        [DllImport("user32.dll")] private static extern bool SetWindowPlacement(IntPtr Window, ref WINDOWPLACEMENT Placement);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr Window, IntPtr After, int X, int Y, int Width, int Height, uint Flags);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr Window, int Attribute, out RECT Value, int Size);

        #endregion
    }
}
