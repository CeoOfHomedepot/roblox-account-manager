using RBX_Alt_Manager;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;

/// <summary>The Watcher's rules for one client, asked directly about a stand-in: that touches no Roblox, so it also runs while one is open.</summary>
internal static partial class Runner
{
    private static void WatcherRules()
    {
        Type Look = T("ClientWatcher"), Background = T("RobloxBackground"), Adopted = Background.GetNestedType("Adoption", Any);
        IDictionary Adoptions = (IDictionary)Background.GetField("Adoptions", Any).GetValue(null);
        IDictionary Watched = (IDictionary)Look.GetField("Watched", Any).GetValue(null);
        const string Game = "-t x -j x -b 990000000002";
        IntPtr NoWindow = new IntPtr(-1); // in front is something else; the stand-in's own window is none, 0

        // What becomes of a stand-in that had its game for this many seconds. It has no window.
        bool Closes(string Arguments, int? Seconds, IntPtr Front, IntPtr Own = default)
        {
            using Process Stand = Process.Start(new ProcessStartInfo("cmd.exe", "/c pause & rem " + Arguments) { CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false });

            try
            {
                Watched[Stand.Id] = null; // as if it was watched already, or that would start

                if (Seconds is int Playing)
                {
                    object Handed = Activator.CreateInstance(Adopted, true);
                    void Put(string Name, object Value) => Adopted.GetField(Name).SetValue(Handed, Value);
                    Put("Process", Process.GetProcessById(Stand.Id)); Put("Tracker", "990000000002"); Put("AccountId", 1L); Put("At", DateTime.Now.AddSeconds(-Playing)); Put("NextWindowCheck", DateTime.MaxValue);
                    Adoptions[Stand.Id] = Handed;
                }

                using Process Its = Process.GetProcessById(Stand.Id);

                if (Own != IntPtr.Zero) // give it a window, as .NET remembers it once found
                {
                    typeof(Process).GetField("_mainWindowHandle", Any).SetValue(Its, Own);
                    typeof(Process).GetField("_haveMainWindow", Any).SetValue(Its, true);
                }
                bool Kept = (bool)Call(Look, "Look", Its, Front);

                return !Kept && Stand.WaitForExit(400);
            }
            finally
            {
                Adoptions.Clear();
                Watched.Remove(Stand.Id);
                if (!Stand.HasExited) Stand.Kill(true);
                Stand.WaitForExit();
            }
        }

        try
        {
            Set(Look, "CloseIfMemoryLow", true); Set(Look, "LeastMemoryMB", 100000);
            Check("not the one in front", !Closes(Game, 60, new IntPtr(12345678), new IntPtr(12345678)));
            Check("one without a window, with the PC locked and nothing in front: closed", Closes(Game, 60, IntPtr.Zero));
            Check("not in its first 30 seconds", !Closes(Game, null, NoWindow) && !Closes(Game, 20, NoWindow));
            using (Process Helper = Process.Start(new ProcessStartInfo("cmd.exe", "/c pause & rem --crash-handler") { CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false }))
                try { Check("Roblox's helper process is neither closed nor watched", !(bool)Call(Look, "Look", Helper, NoWindow) && !Helper.HasExited); }
                finally { Helper.Kill(true); Helper.WaitForExit(); }
            Set(Look, "LeastMemoryMB", 1);
            Check("enough memory: stays", !Closes(Game, 60, NoWindow));
            Set(Look, "LeastMemoryMB", 100000);
            Check("too little: closed", Closes(Game, 60, NoWindow));
            Set(Look, "CloseIfMemoryLow", false);
            Check("rules off: stays", !Closes(Game, 60, NoWindow));
            Taken();
        }
        finally { Set(Look, "CloseIfMemoryLow", false); Set(Look, "LeastMemoryMB", 200); }
    }
}
