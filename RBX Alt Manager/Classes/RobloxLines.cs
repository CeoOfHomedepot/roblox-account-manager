using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// The lines of a Roblox log that tell the Watcher what a client is doing. A line of Roblox's own starts with the time,
    /// the seconds since the start, a thread and a number, then its tag: "2026-01-01T00:00:00.000Z,1.000000,9e08,6 [FLog::Network] ...".
    ///
    /// Joining and disconnecting only count right behind that start. The others are found anywhere in a line, so a game can
    /// imitate them by printing the text: that is what "Verify the closing signal" is for.
    /// </summary>
    internal static partial class RobloxLines
    {
        private const string LineStart = @"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]+Z,[0-9]+(?:\.[0-9]+)?,[0-9A-Fa-f]+,[0-9]+ ?";
        private const string Id = @"\(([0-9A-Fa-f]{1,16})\)";
        private const string Surface = @"\[FLog::SurfaceController\] SurfaceController\[_:1\]::";
        private const string Controller = @"\[FLog::UGCGameController\] UGCGameController";

        [GeneratedRegex(LineStart + @"\[FLog::Output\] ! Joining game '[0-9A-Za-z_+-]{36}' place [0-9]+ at [0-9.+]+", RegexOptions.CultureInvariant)]
        private static partial Regex Join();

        [GeneratedRegex(LineStart + @"\[FLog::Network\] Sending disconnect with reason: [0-9]+", RegexOptions.CultureInvariant)]
        private static partial Regex Disconnect();

        [GeneratedRegex("(?:" + Controller + ", initialized DataModel|" + Surface + "start dataModel)" + Id, RegexOptions.CultureInvariant)]
        private static partial Regex Start();

        [GeneratedRegex(Surface + "pause dataModel" + Id + @", view\([^)]*\), destroyView:[0-9]+\.", RegexOptions.CultureInvariant)]
        private static partial Regex Pause();

        [GeneratedRegex(Controller + @"::leave \(blocking:[0-9]+\) dataModel" + Id, RegexOptions.CultureInvariant)]
        private static partial Regex Leave();

        private const string StopText = "[FLog::SurfaceController] SurfaceController[_:1]::stop";
        private const string HomeText = "[FLog::SingleSurfaceApp] returnToLuaApp: ... App ";

        public static bool IsJoin(string Line) => HasTag(Line) && Join().IsMatch(Line);
        public static bool IsDisconnect(string Line) => HasTag(Line) && Disconnect().IsMatch(Line);
        public static bool IsSurfaceStop(string Line) => Line.Contains(StopText, StringComparison.Ordinal);

        public static bool IsHome(string Line) =>
            Line.Contains(HomeText + "not yet initialized, returning from game.", StringComparison.Ordinal) || Line.Contains(HomeText + "has been initialized, returning from game.", StringComparison.Ordinal);

        /// <summary>The id of the game (data model) that was opened, or null when the line does not say so. The same for the two below.</summary>
        public static ulong? StartedModel(string Line) => IdIn(Start(), Line);
        public static ulong? PausedModel(string Line) => IdIn(Pause(), Line);
        public static ulong? LeftModel(string Line) => IdIn(Leave(), Line);

        private static bool HasTag(string Line) => Line.Contains("[FLog::", StringComparison.Ordinal); // most lines have another one, and are done with here

        private static ulong? IdIn(Regex Pattern, string Line)
        {
            if (!HasTag(Line)) return null;

            Match Found = Pattern.Match(Line);

            return Found.Success ? ulong.Parse(Found.Groups[1].ValueSpan, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture) : null;
        }
    }
}
