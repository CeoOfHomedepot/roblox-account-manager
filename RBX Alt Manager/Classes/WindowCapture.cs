using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Takes a picture of one Roblox window (Nexus:Screenshot). Windows draws the window itself into the picture, so it does
    /// not have to be in front, other windows over it do not show, and nothing else on the screen is ever in it. Only a
    /// minimized window has to be opened, as it draws nothing: it is opened behind the others without taking focus, and
    /// minimized again afterwards.
    /// </summary>
    internal static class WindowCapture
    {
        public const int DefaultMaxSize = 1280, MinSize = 64, LargestSize = 3840, DefaultQuality = 80;

        /// <summary>How long a window that had to be opened gets to draw its first picture (a Roblox slowed down by Performance Mode takes longer).</summary>
        private const int DrawWithinMs = 3000;

        /// <summary>How long to wait for the window to be free: anti-AFK may be pressing keys in it, or another account's picture is being taken.</summary>
        private const int WaitForTurnMs = 25000;

        /// <summary>
        /// Held while a Roblox window is opened, hidden or put back, so this and anti-AFK never do that to one at the same time
        /// (one would "put back" the state the other one made).
        /// </summary>
        public static readonly object WindowGate = new object();

        public sealed class Picture
        {
            public byte[] Data;
            public int Width, Height;
        }

        private static volatile bool Stopping;

        /// <summary>The manager is closing. Waits briefly, so a window that was opened for a picture is minimized again first.</summary>
        public static void Stop()
        {
            Stopping = true;

            if (Monitor.TryEnter(WindowGate, 3000)) Monitor.Exit(WindowGate);
        }

        /// <summary>
        /// Takes the picture. Blocks for a moment (seconds, if the window was minimized): never call it on the UI thread.
        /// </summary>
        /// <param name="MaxSize">The longest side of the picture in pixels; a larger window is scaled down to it.</param>
        /// <param name="StillWanted">Asked once it is this picture's turn: false when whoever wanted it has gone.</param>
        /// <returns>The picture, or null with the reason in <paramref name="Error"/>.</returns>
        public static Picture Take(IntPtr Window, int MaxSize, bool Png, int Quality, Func<bool> StillWanted, out string Error)
        {
            if (!Monitor.TryEnter(WindowGate, WaitForTurnMs)) { Error = "The window is busy. Try again in a moment."; return null; }

            // Real pixels, also on a screen with another scale than the main one (the app as a whole only knows the main one's)
            IntPtr OldDpi = SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);

            try
            {
                if (Stopping) { Error = Closing; return null; }
                if (!StillWanted()) { Error = "The script that asked has disconnected."; return null; }

                using Bitmap Taken = Grab(Window, out Error);

                if (Taken == null) return null;

                using Bitmap Sized = Shrink(Taken, MaxSize);

                return new Picture { Data = Encode(Sized ?? Taken, Png, Quality), Width = (Sized ?? Taken).Width, Height = (Sized ?? Taken).Height };
            }
            finally
            {
                if (OldDpi != IntPtr.Zero) SetThreadDpiAwarenessContext(OldDpi);

                Monitor.Exit(WindowGate);
            }
        }

        private static Bitmap Grab(IntPtr Window, out string Error)
        {
            Error = null;

            if (!IsWindow(Window) || !IsWindowVisible(Window)) { Error = "The Roblox window is not open."; return null; }
            FrameThrottle.LetRun(Window, IsIconic(Window) ? 8 : 2); // one held to a few FPS would answer and draw too late

            if (!Responds(Window)) { Error = NotResponding; return null; }

            if (!IsIconic(Window))
            {
                Bitmap Open = Draw(Window);

                if (Open == null) Error = CouldNot;

                return Open;
            }

            WINDOWPLACEMENT Before = PlacementOf(Window);

            if (Before.Length == 0) { Error = CouldNot; return null; }

            WINDOWPLACEMENT Opened = default;
            bool WasInFront = GetForegroundWindow() == Window; // Windows can leave the focus with a window that was just minimized

            try
            {
                // Asked for, not waited on: a Roblox that freezes right now must not keep this thread (and everyone's turn) with it
                // At its normal size even if it opens maximized: Windows gives a window that opens maximized the focus.
                WINDOWPLACEMENT Open = Before;

                Open.ShowCommand = SW_SHOWNOACTIVATE;
                Open.Flags = (Open.Flags & ~WPF_RESTORETOMAXIMIZED) | WPF_ASYNCWINDOWPLACEMENT;
                SetWindowPlacement(Window, ref Open);
                SetWindowPos(Window, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_ASYNCWINDOWPOS);

                if (!Within(1500, () => !IsIconic(Window))) { Error = Responds(Window) ? CouldNot : NotResponding; return null; } // Windows refuses this for a Roblox that runs as administrator

                Opened = PlacementOf(Window);

                for (long End = Environment.TickCount64 + DrawWithinMs; ;)
                {
                    Thread.Sleep(150);

                    if (Stopping) { Error = Closing; return null; }
                    if (!IsWindow(Window)) { Error = "The Roblox window closed."; return null; }
                    if (IsIconic(Window)) { Error = "The Roblox window was minimized while its picture was being taken. Try again."; return null; }
                    if (!Responds(Window)) { Error = NotResponding; return null; }

                    Bitmap Now = Draw(Window);
                    bool Last = Environment.TickCount64 >= End;

                    // One plain colour: the game has not drawn since it was opened. After the wait it is taken as it is, as the screen may really be blank.
                    if (Now != null && (Last || !IsBlank(Now))) return Now;

                    Now?.Dispose();

                    if (Last) { Error = CouldNot; return null; }
                }
            }
            finally { PutBack(Window, Before, Opened, WasInFront); }
        }

        /// <summary>Minimizes the window again, unless you clicked into it meanwhile: then it is yours.</summary>
        private static void PutBack(IntPtr Window, WINDOWPLACEMENT Before, WINDOWPLACEMENT Opened, bool WasInFront)
        {
            if (!IsWindow(Window)) return;

            bool Moved = Opened.Length != 0 && !PlacementOf(Window).Normal.Equals(Opened.Normal);

            if (!WasInFront && GetForegroundWindow() == Window)
            {
                // Opened by you it would have been maximized
                if (!Moved && !IsIconic(Window) && (Before.Flags & WPF_RESTORETOMAXIMIZED) != 0) ShowWindowAsync(Window, SW_MAXIMIZE);

                return;
            }

            // Its old placement also remembers that it opens maximized. But when something moved or sized it while it was open
            // (a window layout, Performance Mode), that is where it belongs now, so it is only minimized.
            if (Moved) ShowWindowAsync(Window, SW_SHOWMINNOACTIVE);
            else
            {
                Before.ShowCommand = SW_SHOWMINNOACTIVE;
                Before.Flags |= WPF_ASYNCWINDOWPLACEMENT;
                SetWindowPlacement(Window, ref Before);
            }

            Within(1000, () => IsIconic(Window)); // so whoever has the next turn finds it as it was
        }

        private static WINDOWPLACEMENT PlacementOf(IntPtr Window)
        {
            WINDOWPLACEMENT Now = new WINDOWPLACEMENT { Length = Marshal.SizeOf<WINDOWPLACEMENT>() };

            return GetWindowPlacement(Window, ref Now) ? Now : default;
        }

        private static bool Within(int Milliseconds, Func<bool> Done)
        {
            for (long End = Environment.TickCount64 + Milliseconds; ; Thread.Sleep(15))
            {
                if (Done()) return true;
                if (Environment.TickCount64 >= End) return false;
            }
        }

        /// <summary>Whether the window answers at all. Drawing it waits for it without a limit, so this is asked right before.</summary>
        private static bool Responds(IntPtr Window) =>
            !IsHungAppWindow(Window) && SendMessageTimeout(Window, WM_NULL, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 1500, out _) != IntPtr.Zero;

        private const string NotResponding = "The Roblox window is not responding.", Closing = "The account manager is closing.";
        private const string CouldNot = "Windows could not take a picture of the Roblox window (is Roblox running as administrator?).";

        private static Bitmap Draw(IntPtr Window)
        {
            if (!GetClientRect(Window, out RECT Inside) || Inside.Right <= 0 || Inside.Bottom <= 0) return null;

            Bitmap Picture = new Bitmap(Inside.Right, Inside.Bottom, PixelFormat.Format32bppRgb);
            bool Drawn = false;

            try
            {
                using Graphics Canvas = Graphics.FromImage(Picture);

                IntPtr Context = Canvas.GetHdc();

                // Without PW_RENDERFULLCONTENT everything the graphics card draws (the whole game) stays empty
                try { Drawn = PrintWindow(Window, Context, PW_CLIENTONLY | PW_RENDERFULLCONTENT); }
                finally { Canvas.ReleaseHdc(Context); }
            }
            finally { if (!Drawn) Picture.Dispose(); }

            return Drawn ? Picture : null;
        }

        /// <summary>Whether the whole picture is one colour, going by a grid of points.</summary>
        private static bool IsBlank(Bitmap Picture)
        {
            int First = Picture.GetPixel(0, 0).ToArgb();

            for (int Row = 0; Row < 40; Row++)
                for (int Column = 0; Column < 40; Column++)
                    if (Picture.GetPixel(Column * Picture.Width / 40, Row * Picture.Height / 40).ToArgb() != First) return false;

            return true;
        }

        /// <summary>A copy no larger than MaxSize on its longest side, or null when it already fits.</summary>
        private static Bitmap Shrink(Bitmap Picture, int MaxSize)
        {
            int Longest = Math.Max(Picture.Width, Picture.Height);

            if (Longest <= MaxSize) return null;

            Bitmap Smaller = new Bitmap(Math.Max(1, (int)((long)Picture.Width * MaxSize / Longest)), Math.Max(1, (int)((long)Picture.Height * MaxSize / Longest)), PixelFormat.Format24bppRgb);

            using Graphics Canvas = Graphics.FromImage(Smaller);
            using ImageAttributes Edges = new ImageAttributes();

            Edges.SetWrapMode(WrapMode.TileFlipXY); // otherwise the outermost pixels are mixed with black
            Canvas.InterpolationMode = InterpolationMode.HighQualityBicubic; // keeps small text readable
            Canvas.PixelOffsetMode = PixelOffsetMode.HighQuality;
            Canvas.DrawImage(Picture, new Rectangle(0, 0, Smaller.Width, Smaller.Height), 0, 0, Picture.Width, Picture.Height, GraphicsUnit.Pixel, Edges);

            return Smaller;
        }

        private static byte[] Encode(Bitmap Picture, bool Png, int Quality)
        {
            using MemoryStream Output = new MemoryStream();

            if (Png) Picture.Save(Output, ImageFormat.Png);
            else
            {
                using EncoderParameters Settings = new EncoderParameters(1);

                Settings.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)Quality);
                Picture.Save(Output, ImageCodecInfo.GetImageEncoders().First(Each => Each.FormatID == ImageFormat.Jpeg.Guid), Settings);
            }

            return Output.ToArray();
        }

        private const uint PW_CLIENTONLY = 1, PW_RENDERFULLCONTENT = 2;
        private const int SW_MAXIMIZE = 3, SW_SHOWNOACTIVATE = 4, SW_SHOWMINNOACTIVE = 7;
        private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200, SWP_ASYNCWINDOWPOS = 0x4000, WM_NULL = 0, SMTO_ABORTIFHUNG = 0x2;
        private const int WPF_RESTORETOMAXIMIZED = 0x2, WPF_ASYNCWINDOWPLACEMENT = 0x4;
        private static readonly IntPtr HWND_BOTTOM = new IntPtr(1), DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new IntPtr(-4);

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINDOWPLACEMENT
        {
            public int Length, Flags, ShowCommand;
            public int MinX, MinY, MaxX, MaxY;
            public RECT Normal;
        }

        [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr Window, IntPtr Context, uint Flags);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr Window, out RECT Rect);
        [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr Window, ref WINDOWPLACEMENT Placement);
        [DllImport("user32.dll")] private static extern bool SetWindowPlacement(IntPtr Window, ref WINDOWPLACEMENT Placement);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr Window, IntPtr After, int X, int Y, int Width, int Height, uint Flags);
        [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr Window, int Command);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeout(IntPtr Window, uint Message, IntPtr WParam, IntPtr LParam, uint Flags, uint TimeoutMs, out IntPtr Result);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr Window);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr Window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr Window);
        [DllImport("user32.dll")] private static extern bool IsHungAppWindow(IntPtr Window);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr Context);
    }
}
