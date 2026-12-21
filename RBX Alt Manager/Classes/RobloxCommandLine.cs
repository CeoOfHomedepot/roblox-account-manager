using System.Text.RegularExpressions;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Reads what the manager needs out of a RobloxPlayerBeta command line.
    /// Roblox used to be started as "RobloxPlayerBeta.exe -t ticket -j joinScript -b trackerId"; the current client
    /// is started with the whole "roblox-player:1+launchmode:play+...+browsertrackerid:trackerId+..." link instead.
    /// Both forms are understood here so every feature that looks for an account's instance agrees.
    /// </summary>
    public static class RobloxCommandLine
    {
        private static readonly Regex TrackerPattern = new Regex(@"browsertrackerid[:= ](\d+)|(?:^|\s)-b (\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>The browser tracker id the instance was launched with, or null when there is none.</summary>
        public static string GetTrackerId(string CommandLine)
        {
            if (string.IsNullOrEmpty(CommandLine)) return null;

            Match Found = TrackerPattern.Match(CommandLine);

            if (!Found.Success) return null;

            return Found.Groups[1].Success ? Found.Groups[1].Value : Found.Groups[2].Value;
        }

        /// <summary>
        /// True for an instance that was launched to play (it carries a login ticket and a place to join),
        /// false for Roblox's helper process and for instances started some other way.
        /// </summary>
        public static bool IsGameClient(string CommandLine)
        {
            if (string.IsNullOrEmpty(CommandLine)) return false;
            if (IsHelperProcess(CommandLine)) return false; // Roblox's second process

            return CommandLine.Contains("-t ") || CommandLine.Contains("-j ") || CommandLine.IndexOf("roblox-player:", System.StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>True for the command line of Roblox's helper ("second") process, which starts with \??\. Closing it gets the game kicked (error 268).</summary>
        public static bool IsHelperProcess(string CommandLine) => CommandLine != null && CommandLine.StartsWith("\\??\\");
    }
}
