using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace RBX_Alt_Manager.Hive
{
    // Hive.lua is a file people save once. Its first part (HiveLoader.lua) asks this app for the newest script each time it
    // runs, over the connection and with the key it has anyway; the copy in the file is for when the app is not there.
    // Files from before that do not update. "Get Hive.lua" writes a fingerprint of the script into the file, and the client
    // sends it when it connects, so one without it, or with another one, runs an older copy. That keeps working; the user is
    // only told, because a function that is missing there looks like a broken app.
    public static partial class HiveServer
    {
        private static readonly Lazy<string> CurrentScript = new Lazy<string>(() => Fingerprint(Properties.Resources.Hive));
        private static int ToldOldScript;

        /// <summary>The fingerprint of the Hive.lua that this version of the app saves.</summary>
        public static string ScriptFingerprint => CurrentScript.Value;

        /// <summary>The newest script as the start of a saved Hive.lua takes it: which one it is, then the code, which is given the values of the file.</summary>
        internal static string ScriptToHandOver => $"hive:script {ScriptFingerprint}\nlocal RAM_HiveHost, RAM_HiveKey, RAM_HiveBuild, RAM_HiveUpdates = ... ;{Properties.Resources.Hive}";

        /// <summary>The whole file for the autoexec folder: this PC's port and key, the part that gets the newest script, and today's script.</summary>
        internal static string ScriptFile =>
            "--!nocheck\n--!nolint\n" + // the script editors of executors list warnings that look like errors; these only count above all code
            "-- Hive.lua for Roblox Account Manager. Saved by \"Get Hive.lua\"; keep it private, the key below lets a script control your accounts.\n" +
            "-- It updates itself: each time it runs it gets the newest script from the account manager on your PC, never from the internet.\n" +
            "-- So don't change or add anything below: it would stop running at the next update. Put your own scripts in a file of their own.\n" +
            "-- The key is made from your web server password. If you change that password, click \"Get Hive.lua\" again.\n" +
            "-- To use it on another PC, change localhost to this PC's address (and turn on external connections in Account Control).\n" +
            $"local RAM_HiveHost = 'localhost:{Port}'\n" +
            $"local RAM_HiveKey = '{ConnectionKey}'\n" +
            $"local RAM_HiveBuild = '{ScriptFingerprint}'\n" +
            Properties.Resources.HiveLoader +
            Properties.Resources.Hive;

        /// <summary>A client with an older (or again a current) Hive.lua came or went.</summary>
        public static event Action OldScriptsChanged;

        /// <summary>The same for the same code: line endings, empty lines and lines that are only a comment do not count.</summary>
        internal static string Fingerprint(string Code)
        {
            IEnumerable<string> Lines = Code.Split('\n').Select(Line => Line.Trim()).Where(Line => Line.Length > 0 && !Line.StartsWith("--", StringComparison.Ordinal));

            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", Lines))), 0, 8).ToLowerInvariant();
        }

        /// <summary>The connected accounts of this PC that run an older Hive.lua than this app has: those whose file updates itself, or those that need a new file.</summary>
        public static List<string> AccountsWithOldScript(bool UpdatesItself)
        {
            lock (Accounts) return Accounts.Where(Each => Each.Elsewhere == null && Each.IsOnline && Each.Context is HiveConnection Now && Now.HasOldScript && Now.UpdatesItself == UpdatesItself).Select(Each => Each.Username).ToList();
        }

        internal static void ScriptCame(ControlledAccount Account, HiveConnection Connection)
        {
            // Once each time the app runs: the page lists the others, and thirty accounts would be thirty lines
            if (Connection.HasOldScript && !Connection.UpdatesItself && System.Threading.Interlocked.Exchange(ref ToldOldScript, 1) == 0)
                AddOutput(OutputKind.Warning, $"{UI.Notifier.NameOf(Account.Listing) ?? Account.Username} runs an older Hive.lua than this app has. It keeps working, but newer functions are missing in it. Click \"Get Hive.lua\" and put the new file in your executor's autoexec folder; from then on it updates itself.");

            OldScriptsChanged?.Invoke();
        }

        internal static void ScriptWent() => OldScriptsChanged?.Invoke();
    }
}
