using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace FakeRbx
{
    /// <summary>
    /// Stand-in for Roblox in the background-process tests.
    ///
    ///   FakeRbx launcher --exit-after 1000 --code 0 [--log path (--text-b64 base64 | --text-file path)]
    ///       ends after the given time with the given exit code; with --log it first writes that file.
    ///   FakeRbx [anything, e.g. --launch-to-tray or roblox-player:...] [--ready name] [--show name] [--hide name]
    ///       runs with no visible window. Each time the named event --show is set it shows a visible top-level window
    ///       (one Process.MainWindowHandle finds); each time --hide is set it hides it again. --ready is set once it is up.
    ///       It runs until it is killed.
    /// </summary>
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] Args)
        {
            string Get(string Name)
            {
                int At = Array.IndexOf(Args, Name);
                return At >= 0 && At + 1 < Args.Length ? Args[At + 1] : null;
            }

            if (Array.IndexOf(Args, "launcher") >= 0)
            {
                string Log = Get("--log");

                if (Log != null && Get("--text-file") is string From) File.Copy(From, Log, true); // text too long for a command line
                else if (Log != null) File.WriteAllText(Log, Encoding.UTF8.GetString(Convert.FromBase64String(Get("--text-b64") ?? "")));

                Thread.Sleep(int.Parse(Get("--exit-after") ?? "0"));

                return int.Parse(Get("--code") ?? "0");
            }

            using EventWaitHandle Show = Open(Get("--show"));
            using EventWaitHandle Hide = Open(Get("--hide"));

            Form Window = new Form { Text = "FakeRbx", Width = 320, Height = 200, ShowInTaskbar = true, StartPosition = FormStartPosition.Manual, Left = 40, Top = 40 };

            _ = Window.Handle; // created, not shown: no visible window yet

            // Closing the window (WM_CLOSE) only hides it and the process keeps running, as Roblox's background process
            // goes back to the tray when its game window is closed
            Window.FormClosing += (Sender, E) => { E.Cancel = true; ShowWindow(Window.Handle, 0); };

            Thread Watch = new Thread(() =>
            {
                WaitHandle[] Handles = Show != null && Hide != null ? new WaitHandle[] { Show, Hide } : Show != null ? new WaitHandle[] { Show } : null;

                if (Handles == null) return;

                while (true)
                {
                    int Which = WaitHandle.WaitAny(Handles);

                    // Shown minimized and without taking the focus, so it never gets in the way of whatever is on screen
                    Window.BeginInvoke(new Action(() => ShowWindow(Window.Handle, Which == 0 ? 7 : 0))); // SW_SHOWMINNOACTIVE, SW_HIDE
                }
            }) { IsBackground = true };

            Watch.Start();

            using (EventWaitHandle Ready = Open(Get("--ready"))) Ready?.Set();

            Application.Run();

            return 0;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr Window, int Command);

        private static EventWaitHandle Open(string Name) => Name == null ? null : new EventWaitHandle(false, EventResetMode.AutoReset, Name);
    }
}
