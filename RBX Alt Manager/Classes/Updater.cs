using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.UI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>One published version of the app: an entry in the update log, and what the updater downloads.</summary>
    public sealed class ReleaseInfo
    {
        public Version Version;
        public string Title;
        public DateTime Published;
        public string Notes;

        // Only known for a release that was just read from GitHub (not for one read back from the saved update log).
        public string DownloadUrl;
        public long Size;
        public string Sha256;
        public string SignatureUrl; // "….exe.sig", see UpdateSignature

        /// <summary>An early version: it came from the early access server (see EarlyAccess), never from GitHub.</summary>
        public bool IsEarly;

        /// <summary>An early version's signature, as the server gave it. A release has a file for it instead (<see cref="SignatureUrl"/>).</summary>
        public string Signature;
    }

    /// <summary>The update log, and why it may be out of date.</summary>
    public sealed class UpdateLog
    {
        public IReadOnlyList<ReleaseInfo> Releases;

        /// <summary>Set when GitHub could not be reached and <see cref="Releases"/> is the copy saved earlier (or empty).</summary>
        public string Problem;
    }

    public enum UpdateState
    {
        Idle,
        Checking,
        UpToDate,

        /// <summary>A newer version exists but is not being installed: updates are set to manual, or this build does not replace itself.</summary>
        Available,
        Downloading,

        /// <summary>The new version is downloaded and checked. It is installed when the app closes.</summary>
        Ready,
        Failed
    }

    /// <summary>A problem worth showing to the user as it is.</summary>
    public sealed class UpdateException : Exception
    {
        public UpdateException(string Message, Exception Inner = null) : base(Message, Inner) { }

        /// <summary>The file itself is wrong (not what was signed), so fetching it again would end the same way.</summary>
        internal bool Final;

        /// <summary>Something on this PC stood in the way (the app's folder cannot be written to), so no other source would do better.</summary>
        internal bool Local;

        /// <summary>The early access server itself said that it does not hand this file out, so it was reached.</summary>
        internal bool Answered;
    }

    /// <summary>
    /// Keeps the app up to date with the releases published from the repository's master branch.
    ///
    /// Every push to master is built and published as a GitHub release by .github/workflows/release.yml, with a version
    /// number that counts up. The app asks GitHub for the newest release, downloads its exe next to its own
    /// ("Roblox Account Manager.update.exe") and checks it against the checksum GitHub reports.
    ///
    /// Installing takes two steps, because the app is a single-file exe that keeps reading from its own file while it
    /// runs, so that file must never be swapped under a running copy:
    ///   1. When the app closes (or the next time it starts), it starts the downloaded copy with -apply-update and exits.
    ///   2. The downloaded copy waits for the old one to exit, copies itself over it, and starts it again if asked to.
    /// The version it replaced is kept as "Roblox Account Manager.backup.exe" until the new one has started.
    /// If the downloaded copy is opened by hand, it starts the real exe instead, so it never runs as the app and
    /// never leaves copies of itself ("….update.update.exe", "….update.backup.exe") next to it.
    ///
    /// Only builds made by the release workflow replace themselves. A build made on a PC can check and show the
    /// update log, but is never overwritten.
    ///
    /// Early versions (see EarlyAccess) are the one other thing that is installed. They come from the author's own server,
    /// never from GitHub, and only to a copy whose user turned early access on and signed in. Their version is the public
    /// one they were made after plus a fourth number (4.3.18.2), so they sort above that release and below the next. An
    /// early version must be signed with the early key or a release key; a release from GitHub with a release key only.
    /// Which of the two sources' builds is taken is decided in one place, <see cref="Choose"/>.
    /// </summary>
    public static class Updater
    {
        /// <summary>The GitHub repository whose releases are installed. Its releases must be readable without signing in.</summary>
        public const string Repository = "CeoOfHomedepot/roblox-account-manager";

        private const string InstallFlag = "-apply-update";
        private const string RelaunchFlag = "-relaunch";
        private const string FailedFlag = "-updatefailed";

        private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(8); // start-up comes first
        private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(30); // cheap: an unchanged answer does not count towards GitHub's limit (see GetAsync)

        private static TimeSpan GoBackInterval = TimeSpan.FromMinutes(5); // while an early version is going back and its public version could not be had. The tests shorten it

        private const long MaxDownloadBytes = 300L * 1024 * 1024;

        #region What the interface shows

        /// <summary>Raised (on any thread) whenever something below changes.</summary>
        public static event Action Changed;

        public static UpdateState State { get; private set; }

        /// <summary>One sentence about where things stand, for the interface.</summary>
        public static string StatusText { get; private set; } = string.Empty;

        /// <summary>The build on offer: the release or early version that would be installed next, when there is one.</summary>
        public static ReleaseInfo Latest { get; private set; }

        /// <summary>True the first time the app runs after it was updated, until the update log has been opened.</summary>
        public static bool JustUpdated { get; private set; }

#if DEBUG
        // Tests only (they load the Debug build): the early version the app runs as.
        private static Version TestVersion = null;
#endif

        private static readonly Version OwnVersion = Normalize(typeof(Updater).Assembly.GetName().Version);

        public static Version CurrentVersion
        {
            get
            {
#if DEBUG
                if (TestVersion != null) return TestVersion;
#endif
                return OwnVersion;
            }
        }

        internal static string BuildMetadata(string Key) => typeof(Updater).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(Attribute => Attribute.Key == Key)?.Value ?? string.Empty;

        /// <summary>An early version: made for early access members and handed out by the early access server, not by GitHub.</summary>
        public static bool IsEarlyBuild
        {
            get
            {
#if DEBUG
                if (TestVersion != null) return true;
#endif
                return OwnEarly;
            }
        }

        private static readonly bool OwnEarly = string.Equals(BuildMetadata("UpdateChannel"), "early", StringComparison.OrdinalIgnoreCase);

        /// <summary>Builds made by the release workflow, and early versions, replace themselves; anything else built on a PC does not.</summary>
        public static bool IsReleaseBuild { get; } = OwnEarly || string.Equals(BuildMetadata("UpdateChannel"), "release", StringComparison.OrdinalIgnoreCase);

        /// <summary>The public version an early version was made after: its first three numbers. On any other build, the version itself.</summary>
        public static Version BaseVersion => new Version(CurrentVersion.Major, CurrentVersion.Minor, CurrentVersion.Build, 0);

        /// <summary>The commit this build was made from, when the workflow recorded it.</summary>
        public static string BuildCommit { get; } = BuildMetadata("Commit");

#pragma warning disable IL3000 // an empty Location is exactly how a single-file build is recognised
        private static bool IsSingleFile { get; } = string.IsNullOrEmpty(typeof(Updater).Assembly.Location);
#pragma warning restore IL3000

#if DEBUG
        // Tests only (they load the Debug build, which never replaces itself): a folder that takes the downloaded file and
        // its record, so that downloading and its checks can be tried without touching the app that is installed on the PC.
        private static string TestFolder = null;
#endif

        private static bool Testing
        {
            get
            {
#if DEBUG
                return TestFolder != null;
#else
                return false;
#endif
            }
        }

        /// <summary>Whether this build can replace itself with a newer one.</summary>
        public static bool CanInstall => Testing || (IsReleaseBuild && IsSingleFile && !string.IsNullOrEmpty(Environment.ProcessPath));

        /// <summary>Whether new versions are downloaded and installed without being asked (Settings).</summary>
        public static bool Automatic => AccountManager.General == null || !AccountManager.General.Has("AutoUpdate") || AccountManager.General.Get<bool>("AutoUpdate");

        /// <summary>"4.0.12" for a version (the fourth number only when it is used).</summary>
        public static string Display(Version Version) => Version == null ? string.Empty : Version.Revision > 0 ? Version.ToString(4) : Version.ToString(3);

        /// <summary>"version 4.1.12" for a release, "early version 4.1.12.3" for an early version.</summary>
        private static string Describe(ReleaseInfo Release) => (Release.IsEarly ? "early version " : "version ") + Display(Release.Version);

        private static string Sentence(string Text) => Text.Length == 0 ? Text : char.ToUpperInvariant(Text[0]) + Text.Substring(1);

        private static void Set(UpdateState NewState, string Text)
        {
            State = NewState;
            StatusText = Text ?? string.Empty;

            try { Changed?.Invoke(); } catch (Exception x) { Program.Logger.Error($"Updater: a listener failed: {x.Message}"); }
        }

        /// <summary>"Version 4.1.12" or "Early version 4.1.12.3" when one is downloaded and waiting to be installed, otherwise null.</summary>
        public static string ReadyDescription => State == UpdateState.Ready && Staged != null ? Sentence(Describe(Staged)) : null;

        private static Version Notified; // every later check says it is ready again

        private static void SetReady()
        {
            ReleaseInfo Ready = Staged;
            bool ByItself = GoesBackWith(Ready) && !FailedAtStart;
            string Text = $"{Sentence(Describe(Ready))} is ready. " + (ByItself ? "The app restarts into it by itself." : "It installs when you exit the app.");

            Set(UpdateState.Ready, Text);

            if (ByItself || Ready.Version == Notified) return; // the window says that itself (MainWindow.GoBackByItself)

            Notified = Ready.Version;
            RBX_Alt_Manager.UI.Notifier.Show("Update ready", () => Text);
        }

        /// <summary>Whether a check or download is running, so the buttons that start one should be disabled.</summary>
        public static bool IsWorking => State == UpdateState.Checking || State == UpdateState.Downloading;

        /// <summary>
        /// The label of the button for the next step ("Restart now" for a downloaded update, "Install update" for one that was
        /// found and can be installed), or null when there is nothing to install. Every update button uses this and <see cref="RunNextStepAsync"/>.
        /// </summary>
        public static string NextStepLabel => State == UpdateState.Ready ? "Restart now" : State == UpdateState.Available && CanInstall ? "Install update" : null;

        /// <summary>Does what <see cref="NextStepLabel"/> says: restarts into the downloaded update, or downloads the one that was found.</summary>
        public static async Task RunNextStepAsync()
        {
            if (State == UpdateState.Ready) RestartToInstall();
            else if (State == UpdateState.Available && CanInstall) await CheckAsync(true);
        }

        #endregion

        #region Early versions

        private const int PublicWaitDays = 3;

        private static int EarlyAsked;  // early access was just turned on: its version is downloaded without waiting for "Install update"

        // Early versions whose file was refused for good, as "version hash". Memory only, and only touched by the check that is running.
        private static readonly HashSet<string> RefusedEarly = new HashSet<string>();

        private static string RefusalKey(ReleaseInfo Build) => $"{Build.Version} {Build.Sha256?.ToUpperInvariant()}";

        /// <summary>
        /// This is an early version and early access is over here: turned off, signed out or without a membership. The app
        /// then goes back to the public version by itself: the release this one was made after (<see cref="BaseVersion"/>),
        /// or a newer one when there is one. It is downloaded also with automatic updates off, tried again at every check
        /// until it is there, and then the app restarts into it (<see cref="MustRestart"/>).
        /// </summary>
        public static bool GoingBack => IsEarlyBuild && !EarlyAccess.Allowed;

        /// <summary>
        /// The public version to go back to is downloaded, so the app should now restart into it without being asked. Not in a
        /// copy that was started again because an install failed: it would close and open for ever. There it goes in like any update.
        /// </summary>
        public static bool MustRestart => State == UpdateState.Ready && Staged is ReleaseInfo Waiting && GoesBackWith(Waiting) && !FailedAtStart;

        /// <summary>The app goes back, but not by itself: see <see cref="MustRestart"/>.</summary>
        public static bool GoesBackAtExit => FailedAtStart && GoingBack;

        private static bool GoesBackWith(ReleaseInfo Waiting) => !Waiting.IsEarly && GoingBack;

        /// <summary>
        /// The wish, the sign-in or the membership changed (EarlyAccess). Nothing is decided here: a check looks
        /// again, behind one that is running, and that check keeps or throws away what is downloaded and waiting.
        /// It downloads only what the change asked for: with automatic updates off, never a public update that was waiting.
        /// </summary>
        /// <param name="TurnedOn">Early access was turned on, somebody signed in, or the membership arrived: an early version is fetched now.</param>
        internal static void EarlyChanged(bool TurnedOn)
        {
            if (TurnedOn) Volatile.Write(ref EarlyAsked, 1);

            _ = CheckAsync(false, false, true);
        }

        /// <summary>What GitHub said. Null where there is no such release or it could not be read.</summary>
        internal sealed class PublicAnswer
        {
            /// <summary>The latest release.</summary>
            public ReleaseInfo Latest;

            /// <summary>Only asked for while going back: the release the running early version was made after.</summary>
            public ReleaseInfo Base;
        }

        internal sealed class UpdateChoice
        {
            /// <summary>The build to install, or null for none.</summary>
            public ReleaseInfo Take;

            /// <summary><see cref="Take"/> is the step back to the public version: the one build that may be lower than the running one.</summary>
            public bool Switch;

            /// <summary>There is a newer public release, but it is held back for now so that it does not take a member off the next update.</summary>
            public bool Waits;

            /// <summary>The app is going back and the release to go back to could not be read. Nothing else happens.</summary>
            public bool CannotGoBack;
        }

        /// <summary>
        /// Which build to install, if any. Everything it goes by is handed in (no network, no clock, no settings), so it can
        /// be tried on its own.
        ///
        ///   1. Going back (on an early version only): a newer public release does it by itself. Otherwise exactly the release
        ///      this early version was made after, which is lower. If that one cannot be read, nothing happens.
        ///   2. An early version counts when the server offered one that is newer than the running build.
        ///   3. A public release counts when the latest one is newer than the running build.
        ///   4. On a public build, the higher of the two is taken.
        ///   5. On an early version, an early version wins. Without one, the public release is taken at once when early
        ///      versions are not followed or the server said there is none (or no access). While they are followed and the
        ///      server only has nothing newer, or could not be asked, the public release waits until it is three days old:
        ///      a small public fix then does not pull members off the next update, and it heals by itself if no early
        ///      version follows.
        ///   6. Nothing lower is ever taken, except by rule 1.
        /// </summary>
        private static UpdateChoice Choose(Version Running, bool RunningEarly, PublicAnswer Public, EarlyAnswer Early, bool Following, bool GoBack, DateTime Now)
        {
            UpdateChoice Choice = new UpdateChoice();

            ReleaseInfo NewPublic = Public?.Latest != null && !Public.Latest.IsEarly && Public.Latest.Version > Running ? Public.Latest : null;
            ReleaseInfo NewEarly = Early != null && Early.Outcome == EarlyOutcome.Build && Early.Build != null && Early.Build.IsEarly && Early.Build.Version > Running ? Early.Build : null;

            if (GoBack && RunningEarly)
            {
                Version Base = new Version(Running.Major, Running.Minor, Math.Max(Running.Build, 0), 0);

                if (NewPublic != null) Choice.Take = NewPublic;
                else if (Public?.Base != null && !Public.Base.IsEarly && Public.Base.Version == Base && Base < Running)
                {
                    Choice.Take = Public.Base;
                    Choice.Switch = true;
                }
                else Choice.CannotGoBack = true;

                return Choice;
            }

            if (!RunningEarly)
            {
                Choice.Take = NewEarly != null && (NewPublic == null || NewEarly.Version > NewPublic.Version) ? NewEarly : NewPublic;

                return Choice;
            }

            if (NewEarly != null) Choice.Take = NewEarly;
            else if (NewPublic != null)
            {
                bool NextMayFollow = Following && Early != null && (Early.Outcome == EarlyOutcome.Build || Early.Outcome == EarlyOutcome.Unknown);

                if (!NextMayFollow || Now - NewPublic.Published >= TimeSpan.FromDays(PublicWaitDays)) Choice.Take = NewPublic;
                else Choice.Waits = true;
            }

            return Choice;
        }

        /// <summary>
        /// The one rule for a build that is downloaded and waiting. An early version is not installed once early access is
        /// over here: turned off, signed out or without a membership (<see cref="EarlyAccess.Allowed"/>). A step back to the
        /// public version is not installed once early access is there again. Nothing else is thrown away.
        /// Asked at start-up, at the start of every check, and once more just before a finished download is kept.
        /// </summary>
        private static bool StillWanted(bool Early, bool StepBack) => Early ? EarlyAccess.Allowed : !StepBack || !EarlyAccess.Allowed;

        /// <summary>Whether what is downloaded and waiting may still go in. Going back may have fetched a newer release, so the version alone does not say it.</summary>
        private static bool StagedStillWanted(ReleaseInfo Waiting) => StillWanted(Waiting.IsEarly, StagedForGoBack || Waiting.Version < CurrentVersion);

        private static void DropUnwanted()
        {
            if (Staged == null || StagedStillWanted(Staged)) return;

            DiscardStaged();

            Set(UpdateState.Idle, string.Empty); // or "Restart now" would be left pointing at nothing
        }

        #endregion

        #region Checking and downloading

        private static ReleaseInfo Staged; // downloaded, checked and waiting next to the exe
        private static bool StagedForGoBack; // it was fetched to go back. Not saved: after a restart a waiting build is installed before settings are read
        private static Timer CheckTimer;
        private static int Busy;
        private static int InstallAgain;
        private static int CheckAgain;
        private static bool InstallFailed, FailedAtStart;
        private static string LatestETag;
        private static ReleaseInfo LatestSeen;

        /// <summary>Call once the main window is on screen: tidies up after an update and starts checking in the background.</summary>
        public static void Start()
        {
            InstallFailed = FailedAtStart = Array.IndexOf(Environment.GetCommandLineArgs(), FailedFlag) >= 0;

            NoteVersionSeen();

            _ = Task.Run(BeginInBackground);
        }

        private static void BeginInBackground()
        {
            CleanUp();

            DropUnwanted(); // e.g. an early version, and early access was turned off just before the app was closed

            if (InstallFailed)
            {
                Program.Logger.Error("Updater: the downloaded update could not be installed (the app's file could not be replaced).");

                Set(UpdateState.Failed, "The last update could not be installed. Check for updates to try again.");
            }
            else if (Staged != null)
                SetReady();
            else if (!CanInstall)
                Set(UpdateState.Idle, IsReleaseBuild ? string.Empty : "This is a local build, so it does not replace itself.");

            // The background checks run with "Update automatically" off as well: they then only report a new version
            // (the sidebar card offers it) and never download it. After a failed install the next try waits for the next
            // start or a manual check, so a PC where it cannot work is not asked every half hour.
            if (!InstallFailed) StartChecks();
        }

        /// <summary>"Update automatically" was turned on or off (Settings). The checks keep running either way; this starts the next one soon, so turning it on downloads what was found.</summary>
        public static void SetAutomatic(bool On) { if (!InstallFailed) StartChecks(); }

        private static void StartChecks()
        {
            Timer Old = Interlocked.Exchange(ref CheckTimer, new Timer(_ => { _ = CheckAsync(false, Background: true); }, null, FirstCheckDelay, CheckInterval));

            Old?.Dispose();
        }

        private static int GoBackTries; // in a row that did not bring the public version

        /// <summary>The public version to go back to could not be had: the next try comes sooner than usual, and then less and less often.</summary>
        /// <param name="Hopeless">GitHub does not have it, or its file is wrong: nothing changes that within minutes.</param>
        private static void SoonAgain(bool Hopeless)
        {
            TimeSpan Next = Hopeless ? CheckInterval : TimeSpan.FromTicks(Math.Min(CheckInterval.Ticks, GoBackInterval.Ticks << Math.Min(GoBackTries++, 8)));

            try { CheckTimer?.Change(Next, CheckInterval); } catch (ObjectDisposedException) { } // replaced just now: the new one has its own time
        }

        /// <summary>
        /// Asks GitHub for the newest release and, while early versions are followed, the early access server for the next
        /// early version. A newer build is downloaded straight away when updates are automatic or <paramref name="Install"/>
        /// is set; otherwise it is only reported. Never throws: the outcome is in <see cref="State"/>.
        /// </summary>
        /// <param name="Background">A timed check, not one the user asked for.</param>
        public static Task CheckAsync(bool Install, bool Background = false) => CheckAsync(Install, Background, false);

        /// <param name="Queued">Asked for by a change to early access: it waits for a check that is running and then runs, but is not a request to install.</param>
        private static async Task CheckAsync(bool Install, bool Background, bool Queued)
        {
            if (Interlocked.Exchange(ref Busy, 1) == 1)
            {
                if (!Install && !Queued) return;

                // E.g. early access was turned on during a background check: that check runs again once it is done. If it finished
                // in between, nobody would see the flag, so try once more to run now.
                Volatile.Write(ref (Install ? ref InstallAgain : ref CheckAgain), 1);

                if (Interlocked.Exchange(ref Busy, 1) == 1) return;

                Volatile.Write(ref (Install ? ref InstallAgain : ref CheckAgain), 0);
            }

            bool Quiet = false, Hopeless = false;

            try
            {
                // A change during this check is seen by the check that is queued behind it.
                bool GoBack = GoingBack;
                bool TakeEarly = Interlocked.Exchange(ref EarlyAsked, 0) == 1;

                DropUnwanted();

                // A background check while an update is already on offer leaves the offer (and the sidebar card) as it is, instead of hiding it for the check.
                Quiet = !Install && State == UpdateState.Available && Latest != null;

                if (Staged == null && !Quiet) Set(UpdateState.Checking, "Checking for updates...");

                // Each source is asked in its own try: one failing never stops the other's answer from being used.
                PublicAnswer Public = new PublicAnswer();
                System.Runtime.ExceptionServices.ExceptionDispatchInfo PublicProblem = null;

                try
                {
                    Public.Latest = await FetchLatestAsync().ConfigureAwait(false);

                    if (GoBack && (Public.Latest == null || Public.Latest.Version <= CurrentVersion))
                        Public.Base = Public.Latest?.Version == BaseVersion ? Public.Latest : await FetchReleaseAsync(BaseVersion).ConfigureAwait(false);
                }
                catch (Exception x) { PublicProblem = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(x); }

                EarlyAnswer Early = await EarlyAccess.AskAsync().ConfigureAwait(false); // never throws, and asks nobody unless early versions are followed

                GoBack &= GoingBack; // the membership may just have come back

                DropUnwanted(); // and then what waits to go back must not be announced as an update first

                // Early access was just turned on and the server could not be asked: the next check that can still fetches its version.
                if (TakeEarly && Early.Outcome == EarlyOutcome.Unknown) Volatile.Write(ref EarlyAsked, 1);

                // An early version whose file was refused for good is not fetched again until the server offers another. A check the user starts tries again.
                if (Early.Outcome == EarlyOutcome.Build && Background && RefusedEarly.Contains(RefusalKey(Early.Build))) Early = new EarlyAnswer { Outcome = EarlyOutcome.Unknown };

                while (true)
                {
                    // One "no" about the membership is not sure yet (EarlyAccess.Allowed), so it must not bring the public version
                    // either. The app asks again a little later: a second "no" makes it go back, with a warning first.
                    // Nor must a sign-in whose file another program holds right now, so that nobody could be asked.
                    bool Member = IsEarlyBuild && EarlyAccess.Allowed;

                    if (Member && (Early.Outcome == EarlyOutcome.Ended || Early.Outcome == EarlyOutcome.NotAsked)) Early = new EarlyAnswer { Outcome = EarlyOutcome.Unknown };

                    UpdateChoice Choice = Choose(CurrentVersion, IsEarlyBuild, Public, Early, EarlyAccess.Following || Member, GoBack, DateTime.Now);
                    ReleaseInfo Newest = Choice.Take;

                    if (Choice.CannotGoBack)
                    {
                        if (PublicProblem != null) Program.Logger.Error($"Updater: {PublicProblem.SourceException}");

                        Hopeless = PublicProblem == null; // GitHub answered, and has no such release

                        if (Staged != null) SetReady();
                        else Set(UpdateState.Failed, $"Can't go back to version {Display(BaseVersion)} right now. {(FailedAtStart && CheckTimer == null ? "Check for updates to try again." : "It is tried again by itself.")}");

                        return;
                    }

                    if (Newest == null)
                    {
                        // An early version that was on offer is not one any more once early access is off, signed out or without one,
                        // also while GitHub cannot be asked: "Install update" would have nothing to fetch.
                        if (Staged == null && Latest != null && Latest.IsEarly && Early.Outcome != EarlyOutcome.Unknown && Early.Outcome != EarlyOutcome.Build)
                        {
                            Latest = null;

                            Set(UpdateState.Idle, string.Empty);
                        }

                        // A source that could not be asked leaves its offer and a staged build as they were (see the catch below).
                        PublicProblem?.Throw();

                        if (Staged == null && Latest != null && Latest.IsEarly && Latest.Version > CurrentVersion && Early.Outcome == EarlyOutcome.Unknown)
                        {
                            Set(UpdateState.Available, $"{Sentence(Describe(Latest))} is available.");

                            return;
                        }

                        Latest = null;

                        if (Staged != null) SetReady(); // cannot be older than what is staged in practice, but never drop a checked download
                        else if (IsEarlyBuild) Set(UpdateState.UpToDate, EarlyAccess.Following ? "You have the latest early version." : $"Early version {Display(CurrentVersion)} stays until the next release.");
                        else Set(UpdateState.UpToDate, Public.Latest == null ? "No updates have been published yet." : "You have the latest version.");

                        return;
                    }

                    Latest = Newest;

                    if (Staged != null && Staged.Version >= Newest.Version)
                    {
                        if (GoBack && !Staged.IsEarly) // what is waiting already goes back, so it goes too once early access is there again
                        {
                            StagedForGoBack = true;

                            EarlyAccess.NoteGoingBack(true);
                        }

                        SetReady();

                        return;
                    }

                    if (!CanInstall)
                    {
                        Set(UpdateState.Available, $"{Sentence(Describe(Newest))} {(Newest.IsEarly ? "is available" : "has been released")}. This is a local build, so it does not replace itself.");

                        return;
                    }

                    // With automatic updates off a check only reports. A build is then downloaded by "Install update", to go back,
                    // or (an early version only) because early access was turned on or its membership arrived.
                    if (!Install && !Automatic && !GoBack && !(TakeEarly && Newest.IsEarly))
                    {
                        Set(UpdateState.Available, $"{Sentence(Describe(Newest))} is available.");

                        return;
                    }

                    try
                    {
                        if (!await DownloadAsync(Newest, KeysFor(Newest), Choice.Switch, GoBack).ConfigureAwait(false))
                        {
                            // Early access ended, or came back while the app was going back, while this came in. That change
                            // asked for a check of its own, which says where things stand.
                            Latest = null;

                            Set(UpdateState.Idle, string.Empty);

                            return;
                        }
                    }
                    catch (Exception x) when (Newest.IsEarly && !(x is UpdateException { Local: true })) // a folder that cannot be written to is said as it is, like for a release
                    {
                        // An early version that cannot be had never stands in the way of a public release: the same check goes on
                        // without it, by the same rules. What went wrong is shown on the Early access card, not as an update that failed.
                        Program.Logger.Warn($"Updater: {Describe(Newest)} was not installed: {(x is UpdateException ? x.Message : x.GetType().Name + ": " + x.Message)}");

                        if (x is UpdateException Refusal && Refusal.Final)
                        {
                            RefusedEarly.Add(RefusalKey(Newest));

                            Latest = null; // not an offer any more: "Install update" would only fetch the same file
                        }

                        // Unless the server just said why: no membership, the session is over, or it has no such version any more
                        // (the next check reads what it has now).
                        if (!(x is UpdateException { Answered: true })) EarlyAccess.NoteDownloadFailed();

                        Early = new EarlyAnswer { Outcome = EarlyAccess.HasAccess ? EarlyOutcome.Unknown : EarlyOutcome.Ended };

                        continue;
                    }

                    InstallFailed = false;

                    if (GoBack) EarlyAccess.NoteGoingBack(true);

                    SetReady();

                    return;
                }
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Updater: {x}");

                Hopeless = x is UpdateException { Final: true };

                if (Staged != null) SetReady();
                else if (!Quiet) Set(UpdateState.Failed, x is UpdateException ? x.Message : $"The update could not be downloaded: {x.Message}"); // a background check that failed keeps the offer it had
                else if (State == UpdateState.Downloading) Set(Latest != null ? UpdateState.Available : UpdateState.Idle, Latest != null ? $"{Sentence(Describe(Latest))} is available." : string.Empty); // and is not left on "Downloading..."
            }
            finally
            {
                Volatile.Write(ref Busy, 0);

                bool Again = Interlocked.Exchange(ref InstallAgain, 0) == 1, Look = Interlocked.Exchange(ref CheckAgain, 0) == 1;

                if (Again) _ = CheckAsync(true);
                else if (Look) _ = CheckAsync(false, false, true);
                else if (GoingBack && Staged == null) SoonAgain(Hopeless);
                else GoBackTries = 0;
            }
        }

        /// <summary>Throws away a checked download that is no longer wanted (see <see cref="StillWanted"/>).</summary>
        private static void DiscardStaged()
        {
            Program.Logger.Info($"Updater: {Describe(Staged)} was downloaded but is no longer wanted, so it is thrown away.");

            Staged = null;
            StagedForGoBack = false;

            TryDelete(StagedFile);
            ForgetDownload();

            EarlyAccess.NoteGoingBack(false);
        }

        private static async Task<ReleaseInfo> FetchLatestAsync()
        {
            (HttpStatusCode Status, string Body, string ETag) = await GetAsync("/releases/latest", LatestETag).ConfigureAwait(false);

            if (Status == HttpStatusCode.NotModified) return LatestSeen;

            LatestETag = ETag;

            return LatestSeen = Status == HttpStatusCode.NotFound ? null : Parse(JObject.Parse(Body)); // "not found" is how GitHub says there is no release yet
        }

        /// <summary>One public release by its version, to go back to. Null when GitHub has no release with exactly that version.</summary>
        private static async Task<ReleaseInfo> FetchReleaseAsync(Version Wanted)
        {
            (HttpStatusCode Status, string Body, string _) = await GetAsync("/releases/tags/v" + Display(Wanted), null).ConfigureAwait(false);

            ReleaseInfo Found = Status == HttpStatusCode.NotFound ? null : Parse(JObject.Parse(Body));

            return Found?.Version == Wanted ? Found : null;
        }

        /// <param name="Keys">The keys that count for this build next to the release keys (see <see cref="KeysFor"/>).</param>
        /// <param name="StepBack">Going back: the build is lower than this one, and the record says that it was asked for.</param>
        /// <param name="GoBack">Fetched to go back, lower or not: it is not kept once early access is there again.</param>
        /// <returns>False when the build came in whole but is no longer wanted (see <see cref="StillWanted"/>), so it was not kept.</returns>
        private static async Task<bool> DownloadAsync(ReleaseInfo Release, string[] Keys, bool StepBack, bool GoBack)
        {
            if (!Release.IsEarly && string.IsNullOrEmpty(Release.DownloadUrl)) throw new UpdateException($"{Sentence(Describe(Release))} has no download attached to it yet.");

            // An early version's size and checksum are known before the first byte: the server's answer was checked against the signature.
            if (Release.IsEarly && (Release.Size < 1 || Release.Size > EarlyAccess.MaxBytes || string.IsNullOrEmpty(Release.Sha256)))
                throw new UpdateException($"{Sentence(Describe(Release))} is not described the way an early version must be, so it was not downloaded.") { Final = true };

            string Target = StagedFile;
            string Part = Target + ".part";
            long Most = Release.IsEarly ? Release.Size : MaxDownloadBytes;

            Set(UpdateState.Downloading, $"Downloading {Describe(Release)}...");

            try
            {
                string Hash;
                long Received = 0;

                // An early version comes from the early access server (the address is made there, from the version alone); a release from GitHub.
                using (CancellationTokenSource Limit = new CancellationTokenSource(TimeSpan.FromMinutes(15)))
                using (HttpResponseMessage Response = Release.IsEarly
                    ? await EarlyAccess.OpenBuildAsync(Release.Version, Limit.Token).ConfigureAwait(false)
                    : await SendAsync(new HttpRequestMessage(HttpMethod.Get, Release.DownloadUrl), HttpCompletionOption.ResponseHeadersRead, Limit.Token).ConfigureAwait(false))
                {
                    if (!Response.IsSuccessStatusCode) throw new UpdateException(Release.IsEarly ? "The early access server did not send the file." : $"The download failed (GitHub answered {(int)Response.StatusCode}).");

                    FileStream Output;

                    try { Output = new FileStream(Part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true); }
                    catch (Exception x) when (x is UnauthorizedAccessException || x is IOException)
                    {
                        throw new UpdateException("The update could not be saved: the app's folder cannot be written to. Move the app to a folder of your own, such as one on the desktop.", x) { Local = true };
                    }

                    using (Output)
                    using (Stream Input = await Response.Content.ReadAsStreamAsync(Limit.Token).ConfigureAwait(false))
                    using (IncrementalHash Hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                    {
                        byte[] Buffer = new byte[81920];
                        int Read, LastPercent = -1;

                        // The bytes are counted here: what the answer's headers say about its length is not trusted.
                        while ((Read = await Input.ReadAsync(Buffer.AsMemory(), Limit.Token).ConfigureAwait(false)) > 0)
                        {
                            if ((Received += Read) > Most) throw new UpdateException(Release.IsEarly ? "The download is larger than the early version should be, so it was stopped." : "The download is far larger than the app should be, so it was stopped.");

                            Hasher.AppendData(Buffer, 0, Read);

                            await Output.WriteAsync(Buffer.AsMemory(0, Read), Limit.Token).ConfigureAwait(false);

                            int Percent = Release.Size > 0 ? (int)(Received * 100 / Release.Size) / 10 * 10 : -1;

                            if (Percent != LastPercent && Percent >= 0)
                                Set(UpdateState.Downloading, $"Downloading {Describe(Release)}... {LastPercent = Percent}%");
                        }

                        Hash = Convert.ToHexString(Hasher.GetHashAndReset());
                    }
                }

                // Three independent checks that what arrived is the build that was described, whole and unaltered.
                if (Release.Size > 0 && Received != Release.Size)
                    throw new UpdateException("The download was incomplete. It will be tried again.");

                if (!string.IsNullOrEmpty(Release.Sha256) && !string.Equals(Hash, Release.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new UpdateException(Release.IsEarly ? "The download did not match the checksum the early access server lists for it, so it was thrown away." : "The download did not match the checksum GitHub lists for it, so it was thrown away.") { Final = true };

                // The check that matters: signed with the right key, for this exact file and version. Without it, anyone who
                // could change the releases on GitHub, or the early access server, could send any program to every copy of the app.
                if (!await IsSignedAsync(Release, Hash, Keys).ConfigureAwait(false))
                    throw new UpdateException($"{Sentence(Describe(Release))} is not signed by the app's {(Release.IsEarly ? "early access" : "release")} key, so it was not installed.") { Final = true };

                if (VersionOf(Part) != Release.Version)
                    throw new UpdateException($"The download is not version {Display(Release.Version)} of this app, so it was thrown away.") { Final = true };

                // Early access may have ended, or come back while the app was going back, while this came in.
                if (!StillWanted(Release.IsEarly, StepBack || GoBack))
                {
                    Program.Logger.Info($"Updater: {Describe(Release)} was downloaded but is no longer wanted, so it is not kept.");

                    return false;
                }

                File.Move(Part, Target, true);

                // Going back is to a lower version number; the record says that this is meant.
                RememberDownload(Target, Hash, Release.IsEarly, StepBack);

                Staged = Release;
                StagedForGoBack = GoBack;

                Program.Logger.Info($"Updater: {Describe(Release)} is downloaded and will be installed when the app closes.");

                return true;
            }
            catch (OperationCanceledException x) { throw new UpdateException("The download took too long and was stopped. It will be tried again.", x); }
            finally { TryDelete(Part); }
        }

        #endregion

        #region The update log

#if DEBUG
        private static string TestNotes = null; // tests only, with TestVersion
#endif

        private static readonly Lazy<string> OwnNotes = new Lazy<string>(() =>
        {
            using Stream Notes = typeof(Updater).Assembly.GetManifestResourceStream("EarlyNotes.md");

            if (Notes == null) return null;

            using StreamReader Reader = new StreamReader(Notes);

            return Reader.ReadToEnd();
        });

        /// <summary>
        /// This early version's entry in the update log: everything it adds to the public version it was made after. Null on a
        /// public version, and as soon as early access is over. The notes are inside the early version itself and are never
        /// saved with the others (<see cref="LogCachePath"/>), so nothing of them stays behind in the public version.
        /// </summary>
        public static ReleaseInfo EarlyLogEntry
        {
            get
            {
                if (!IsEarlyBuild || GoingBack || !EarlyAccess.HasAccess) return null; // the last one is also known after a restart

                string Notes = OwnNotes.Value;
#if DEBUG
                Notes = TestNotes ?? Notes;
#endif
                return string.IsNullOrWhiteSpace(Notes) ? null : new ReleaseInfo { Version = CurrentVersion, IsEarly = true, Notes = Notes };
            }
        }

        private static string LogCachePath => Path.Combine(Program.DataFolder, "UpdateLog.json");
        private static readonly SemaphoreSlim LogLock = new SemaphoreSlim(1, 1);

        private static List<ReleaseInfo> LogReleases;
        private static string LogETag;

        /// <summary>
        /// Every published version, newest first, with what changed in it. The list is saved next to the app, so it still
        /// opens without a connection and GitHub is only asked for it again when it has actually changed.
        /// </summary>
        public static async Task<UpdateLog> GetLogAsync()
        {
            await LogLock.WaitAsync().ConfigureAwait(false);

            try
            {
                if (LogReleases == null) LoadLogCache();

                try
                {
                    (HttpStatusCode Status, string Body, string ETag) = await GetAsync("/releases?per_page=100", LogETag).ConfigureAwait(false);

                    if (Status == HttpStatusCode.NotFound)
                        return new UpdateLog { Releases = LogReleases ?? new List<ReleaseInfo>(), Problem = LogReleases == null ? "No updates have been published yet." : null };

                    if (Status != HttpStatusCode.NotModified)
                    {
                        LogReleases = JArray.Parse(Body).OfType<JObject>().Select(Parse).Where(Release => Release != null).OrderByDescending(Release => Release.Version).ToList();
                        LogETag = ETag;

                        SaveLogCache();
                    }

                    return new UpdateLog { Releases = LogReleases ?? new List<ReleaseInfo>() };
                }
                catch (Exception x)
                {
                    Program.Logger.Error($"Updater: could not load the update log: {x.Message}");

                    return new UpdateLog { Releases = LogReleases ?? new List<ReleaseInfo>(), Problem = x is UpdateException ? x.Message : "The update log could not be loaded." };
                }
            }
            finally { LogLock.Release(); }
        }

        private static void LoadLogCache()
        {
            try
            {
                if (!File.Exists(LogCachePath)) return;

                JObject Saved = JObject.Parse(File.ReadAllText(LogCachePath));
                List<ReleaseInfo> Releases = new List<ReleaseInfo>();

                foreach (JObject Entry in ((JArray)Saved["Releases"]).OfType<JObject>())
                    if (TryParseVersion(Entry.Value<string>("Version"), out Version Parsed))
                        Releases.Add(new ReleaseInfo { Version = Parsed, Title = Entry.Value<string>("Title"), Published = Entry.Value<DateTime>("Published"), Notes = Entry.Value<string>("Notes") });

                LogReleases = Releases;
                LogETag = Saved.Value<string>("ETag");
            }
            catch (Exception x) { Program.Logger.Error($"Updater: the saved update log could not be read: {x.Message}"); }
        }

        private static void SaveLogCache()
        {
            try
            {
                JObject Saved = new JObject
                {
                    ["ETag"] = LogETag,
                    ["Releases"] = new JArray(LogReleases.Select(Release => new JObject
                    {
                        ["Version"] = Release.Version.ToString(),
                        ["Title"] = Release.Title,
                        ["Published"] = Release.Published,
                        ["Notes"] = Release.Notes
                    }))
                };

                File.WriteAllText(LogCachePath, Saved.ToString());
            }
            catch (Exception x) { Program.Logger.Error($"Updater: the update log could not be saved: {x.Message}"); }
        }

        // The first run after an update is the one where the version on record is older than the one running.
        private static void NoteVersionSeen()
        {
            SettingsGroup General = AccountManager.General;

            if (General == null) return;

            if (General.Has("LastSeenVersion") && TryParseVersion(General.Get("LastSeenVersion"), out Version Seen))
            {
                JustUpdated = Seen < CurrentVersion;

                if (Seen <= CurrentVersion) return;
            }

            General.Set("LastSeenVersion", CurrentVersion.ToString(), "The version whose update log has been seen");
            AccountManager.SaveSettings();
        }

        /// <summary>The update log was opened, so the "updated to version X" notice has done its job.</summary>
        public static void MarkLogSeen()
        {
            if (!JustUpdated) return;

            JustUpdated = false;

            AccountManager.General.Set("LastSeenVersion", CurrentVersion.ToString(), "The version whose update log has been seen");
            AccountManager.SaveSettings();

            Set(State, StatusText);
        }

        #endregion

        #region Talking to GitHub

        // A build made with -p:UpdateTestFeed=true can be pointed at a stand-in for GitHub on this PC, to test updating end to end.
        private static string TestFeed
        {
            get
            {
#if UPDATE_TEST_FEED
                string Address = Environment.GetEnvironmentVariable("RAM_UPDATE_FEED");

                if (!string.IsNullOrEmpty(Address) && Uri.TryCreate(Address, UriKind.Absolute, out Uri Parsed) && Parsed.IsLoopback) return Address.TrimEnd('/');
#endif
                return null;
            }
        }

        private static string ApiBase => TestFeed ?? "https://api.github.com/repos/" + Repository;

        /// <summary>Downloads are only ever taken from this repository's own release files.</summary>
        private static string DownloadPrefix => TestFeed != null ? TestFeed + "/" : "https://github.com/" + Repository + "/releases/download/";

        /// <summary>
        /// Downloads the release's .sig file and checks it against the downloaded exe's hash. No signature, no update.
        /// An early version's signature came with what the server said about it. <paramref name="Keys"/> count next to the release keys.
        /// </summary>
        private static async Task<bool> IsSignedAsync(ReleaseInfo Release, string Sha256Hex, string[] Keys)
        {
            if (Release.IsEarly)
            {
                bool Signed = UpdateSignature.Verify(Release.Signature, Release.Version, Sha256Hex, Keys);

                if (!Signed) Program.Logger.Warn($"Updater: the signature of {Describe(Release)} does not match");

                return Signed;
            }

            if (string.IsNullOrEmpty(Release.SignatureUrl))
            {
                Program.Logger.Warn($"Updater: version {Display(Release.Version)} has no signature file");
                return false;
            }

            try
            {
                using CancellationTokenSource Limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
                using HttpResponseMessage Response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, Release.SignatureUrl), HttpCompletionOption.ResponseContentRead, Limit.Token).ConfigureAwait(false);

                if (!Response.IsSuccessStatusCode || (Response.Content.Headers.ContentLength ?? 0) > 1024) return false;

                string Signature = await Response.Content.ReadAsStringAsync(Limit.Token).ConfigureAwait(false);

                bool Valid = UpdateSignature.Verify(Signature, Release.Version, Sha256Hex, Keys);

                if (!Valid) Program.Logger.Warn($"Updater: the signature of version {Display(Release.Version)} does not match");

                return Valid;
            }
            catch (Exception x) when (!(x is UpdateException))
            {
                Program.Logger.Warn($"Updater: could not check the signature of version {Display(Release.Version)}: {x.Message}");
                return false;
            }
        }

        /// <summary>
        /// The keys that count for a build next to the release keys. The early key counts only for an early version, which
        /// only ever comes from the early access server: a release from GitHub signed with it is refused.
        /// </summary>
        private static string[] KeysFor(ReleaseInfo Release) => Release.IsEarly ? EarlyAccess.Keys : TestFeedKeys;

        /// <summary>A test build pointed at a stand-in feed on this PC may also trust a test key, so updating can be tested end to end.</summary>
        private static string[] TestFeedKeys
        {
            get
            {
#if UPDATE_TEST_FEED
                if (TestFeed != null && Environment.GetEnvironmentVariable("RAM_UPDATE_TEST_KEY") is string Key && Key.Length > 0) return new[] { Key };
#endif
                return Array.Empty<string>();
            }
        }

        internal static Func<HttpRequestMessage, HttpCompletionOption, CancellationToken, Task<HttpResponseMessage>> Send = // the tests answer in GitHub's place
            (Request, Completion, Token) => Http.Client.SendAsync(Request, Completion, Token);

        private static async Task<HttpResponseMessage> SendAsync(HttpRequestMessage Request, HttpCompletionOption Completion, CancellationToken Token)
        {
            using (Request)
                try { return await Send(Request, Completion, Token).ConfigureAwait(false); }
                catch (Exception x) when (x is HttpRequestException || (x is OperationCanceledException && !Token.IsCancellationRequested))
                {
                    throw new UpdateException("GitHub could not be reached. Check your internet connection.", x);
                }
        }

        private static async Task<(HttpStatusCode Status, string Body, string ETag)> GetAsync(string Path, string KnownETag)
        {
            HttpRequestMessage Request = new HttpRequestMessage(HttpMethod.Get, ApiBase + Path);

            Request.Headers.Accept.ParseAdd("application/vnd.github+json");
            Request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

            // Asking "has it changed since this copy?" is answered with "no" most of the time, and those answers do not count towards GitHub's hourly limit.
            if (!string.IsNullOrEmpty(KnownETag)) Request.Headers.TryAddWithoutValidation("If-None-Match", KnownETag);

            using (CancellationTokenSource Limit = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                try
                {
                    using (HttpResponseMessage Response = await SendAsync(Request, HttpCompletionOption.ResponseContentRead, Limit.Token).ConfigureAwait(false))
                    {
                        if (Response.StatusCode == HttpStatusCode.NotModified || Response.StatusCode == HttpStatusCode.NotFound)
                            return (Response.StatusCode, null, KnownETag);

                        if (Response.StatusCode == HttpStatusCode.Forbidden || Response.StatusCode == HttpStatusCode.TooManyRequests)
                            throw new UpdateException("GitHub is limiting requests from this network right now. Try again in a little while.");

                        if (!Response.IsSuccessStatusCode)
                            throw new UpdateException($"GitHub answered with an error ({(int)Response.StatusCode}).");

                        return (Response.StatusCode, await Response.Content.ReadAsStringAsync(Limit.Token).ConfigureAwait(false), Response.Headers.ETag?.ToString());
                    }
                }
                catch (OperationCanceledException x) { throw new UpdateException("GitHub took too long to answer. Check your internet connection.", x); }
        }

        /// <summary>Reads one release from GitHub's answer. Drafts, pre-releases and anything without a version number as its tag are skipped.</summary>
        private static ReleaseInfo Parse(JObject Release)
        {
            if (Release.Value<bool?>("draft") == true || Release.Value<bool?>("prerelease") == true) return null;
            if (!TryParseVersion(Release.Value<string>("tag_name"), out Version Parsed)) return null;

            ReleaseInfo Info = new ReleaseInfo
            {
                Version = Parsed,
                Title = Release.Value<string>("name"),
                Notes = Release.Value<string>("body") ?? string.Empty,
                Published = Release.Value<DateTime?>("published_at")?.ToLocalTime() ?? DateTime.MinValue
            };

            ReadAssets(Release, Info, DownloadPrefix);

            return Info;
        }

        /// <summary>The exe, its checksum and its signature file, taken only from links that start with <paramref name="Prefix"/>.</summary>
        private static void ReadAssets(JObject Release, ReleaseInfo Info, string Prefix)
        {
            if (Release["assets"] is JArray Assets)
            {
                JObject[] Files = Assets.OfType<JObject>().Where(Asset => (Asset.Value<string>("browser_download_url") ?? string.Empty).StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)).ToArray();

                JObject Exe = Files.FirstOrDefault(Asset => (Asset.Value<string>("name") ?? string.Empty).EndsWith(".exe", StringComparison.OrdinalIgnoreCase));

                if (Exe != null)
                {
                    string Digest = Exe.Value<string>("digest") ?? string.Empty; // "sha256:<hex>"
                    string SignatureName = Exe.Value<string>("name") + UpdateSignature.AssetSuffix;

                    Info.DownloadUrl = Exe.Value<string>("browser_download_url");
                    Info.Size = Exe.Value<long?>("size") ?? 0;
                    Info.Sha256 = Digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? Digest.Substring(7) : null;
                    Info.SignatureUrl = Files.FirstOrDefault(Asset => string.Equals(Asset.Value<string>("name"), SignatureName, StringComparison.OrdinalIgnoreCase))?.Value<string>("browser_download_url");
                }
            }
        }

        private static bool TryParseVersion(string Text, out Version Parsed)
        {
            Parsed = null;

            if (string.IsNullOrWhiteSpace(Text) || !Version.TryParse(Text.Trim().TrimStart('v', 'V'), out Version Raw)) return false;

            Parsed = Normalize(Raw);

            return true;
        }

        // "4.0.12" and "4.0.12.0" must compare as equal, which they only do once every part is filled in.
        private static Version Normalize(Version Raw) => new Version(Raw.Major, Raw.Minor, Math.Max(Raw.Build, 0), Math.Max(Raw.Revision, 0));

        #endregion

        #region Installing

        private static bool RestartRequested;
        private static string[] RestartFlags = Array.Empty<string>();

        private static Func<ProcessStartInfo, bool> Launch = Info => // the tests start nothing
        {
            using (Process Started = Process.Start(Info))
                return Started != null;
        };

        private static string Sibling(string Exe, string Ending) => Path.Combine(Path.GetDirectoryName(Exe), Path.GetFileNameWithoutExtension(Exe) + Ending);

        private static string StagedPath(string Exe) => Sibling(Exe, ".update.exe");

        /// <summary>Where this copy's downloaded update waits.</summary>
        private static string StagedFile
        {
            get
            {
#if DEBUG
                if (TestFolder != null) return Path.Combine(TestFolder, "Test.update.exe");
#endif
                return StagedPath(Environment.ProcessPath);
            }
        }

        private static string BackupPath(string Exe) => Sibling(Exe, ".backup.exe");

        internal static Version VersionOf(string Exe)
        {
            try
            {
                FileVersionInfo Info = FileVersionInfo.GetVersionInfo(Exe);

                return new Version(Info.FileMajorPart, Info.FileMinorPart, Info.FileBuildPart, Info.FilePrivatePart);
            }
            catch { return new Version(0, 0, 0, 0); }
        }

        private static void TryDelete(string File)
        {
            try { System.IO.File.Delete(File); } catch { }
        }

        /// <summary>Closes the app; the downloaded version is installed and started in its place.</summary>
        public static void RestartToInstall() => RestartToInstall(false);

        /// <param name="ByItself">Nobody asked for it, so an app that is only an icon next to the clock should not open its window afterwards.</param>
        public static void RestartToInstall(bool ByItself)
        {
            // The one rule, before the app is closed: InstallOnExit would throw an unwanted build away and start nothing.
            DropUnwanted();

            if (Staged == null) return;

            // Nothing would start in the app's place, so it stays open
            if (!IsOwnDownload(StagedFile))
            {
                Program.Logger.Error($"Updater: {Describe(Staged)} was downloaded, but its file is gone or was changed by another program.");

                DiscardStaged();
                Set(UpdateState.Failed, "The downloaded update was removed or changed by another program, such as an antivirus. It is downloaded again by itself.");

                if (ByItself) SoonAgain(false);
                else _ = CheckAsync(true);

                return;
            }

            if (MainWindow.Instance == null) return;

            bool Control = ByItself && Hive.HiveServer.Running && !AccountManager.AccountControl.Get<bool>("StartOnLaunch");

            RestartRequested = true;
            RestartFlags = ByItself && !MainWindow.Instance.IsVisible ? HiddenFlags() : Array.Empty<string>();

            if (Control) AccountManager.AccountControl.Set(AccountManager.ControlOnceKey, "true", "Account Control was running when the app restarted by itself; it starts once more"); // saved on the way out

            MainWindow.Instance.ExitApp();

            if (Program.Closed) return;

            RestartRequested = false; // closing was refused, so a later, ordinary close must not restart

            if (Control) AccountManager.AccountControl.Remove(AccountManager.ControlOnceKey);
        }

        // For versions that do not know HiddenFlag, the start-up entry's own does the same, where it changes nothing else: it
        // counts only with its setting on, and it makes the exe's folder the one with the accounts and settings.
        private static string[] HiddenFlags() =>
            TrayIcon.StartsHidden && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Program.DataFolder)), Path.GetDirectoryName(Environment.ProcessPath), StringComparison.OrdinalIgnoreCase)
                ? new[] { Program.HiddenFlag, Program.StartupFlag } : new[] { Program.HiddenFlag };

        /// <summary>
        /// Step 1, on the way out: hands over to the downloaded copy, which installs itself once this process is gone.
        /// Call as the very last thing in Main.
        /// </summary>
        public static void InstallOnExit()
        {
            if (HandOver()) Environment.Exit(0); // nothing may keep this process alive now: the other one is waiting for it to end
        }

        /// <summary>
        /// Starts the installer. When that is not possible and the app was closed only to restart, this version is started again:
        /// the app must never just be gone. It is then told that the install failed, so that it does not close by itself again.
        /// </summary>
        /// <returns>False when no other process was started.</returns>
        private static bool HandOver()
        {
            bool Broken = false;

            try
            {
                if (CanInstall && Staged != null)
                {
                    // The one rule, once more: a change to early access may still be waiting behind a check that was running.
                    // The file and its record go too, or the next start would install it.
                    if (!StagedStillWanted(Staged)) DiscardStaged();
                    else if (StartInstaller(RestartRequested, Forwarded(Environment.GetCommandLineArgs().Skip(1)))) return true;
                    else
                    {
                        Broken = true;
                        Program.Logger.Error("Updater: the installer was not started: its file is gone or was changed by another program.");
                    }
                }
            }
            catch (Exception x)
            {
                Broken = true;
                Program.Logger.Error($"Updater: could not start the installer: {x.Message}");
            }

            if (!RestartRequested) return false;

            try
            {
                ProcessStartInfo Info = new ProcessStartInfo(Environment.ProcessPath) { UseShellExecute = false, WorkingDirectory = Program.DataFolder };

                if (Broken) Info.ArgumentList.Add(FailedFlag);

                foreach (string Argument in Forwarded(Environment.GetCommandLineArgs().Skip(1))) Info.ArgumentList.Add(Argument);

                return Launch(Info);
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Updater: the app could not be started again: {x.Message}");

                return false;
            }
        }

        /// <summary>
        /// Step 1, at start-up: if a downloaded update is still waiting (the app was not closed normally last time), it is
        /// installed first and the app starts again as the new version. Returns true when this process should exit at once.
        /// Runs before anything else in Main, so it must not touch settings, logging or the interface.
        /// </summary>
        public static bool InstallDownloadedUpdate(string[] Arguments) => LocalFiles.Succeeds(() =>
        {
            if (!CanInstall || Array.IndexOf(Arguments, FailedFlag) >= 0) return false;

            string Download = StagedPath(Environment.ProcessPath);

            if (!File.Exists(Download) || !MayInstall(Download)) return false; // a stale download is deleted by Start()

            // Another copy of the app is open and still reading from this exe, so it must not be replaced now.
            using (Mutex Instance = new Mutex(false, Program.InstanceMutexName))
            {
                try { if (!Instance.WaitOne(TimeSpan.Zero)) return false; }
                catch (AbandonedMutexException) { }

                Instance.ReleaseMutex();
            }

            return StartInstaller(true, Arguments);
        });

        /// <summary>
        /// When the downloaded copy ("X.update.exe") is opened by hand instead of being started as the installer, it opens
        /// "X.exe" and exits; "X.exe" then installs it if it is newer, or deletes it if not.
        /// Returns true when this process should exit at once. Runs before anything else in Main, like InstallDownloadedUpdate.
        /// </summary>
        public static bool StartMainExeInstead(string[] Arguments) => LocalFiles.Succeeds(() =>
        {
            string Exe = Environment.ProcessPath;

            if (!CanInstall || string.IsNullOrEmpty(Exe)) return false;

            const string Ending = ".update";
            string Name = Path.GetFileNameWithoutExtension(Exe);

            if (!Name.EndsWith(Ending, StringComparison.OrdinalIgnoreCase)) return false;

            string MainExe = Path.Combine(Path.GetDirectoryName(Exe), Name.Substring(0, Name.Length - Ending.Length) + ".exe");

            if (!File.Exists(MainExe)) return false;

            ProcessStartInfo Info = new ProcessStartInfo(MainExe) { UseShellExecute = false, WorkingDirectory = Program.DataFolder };

            foreach (string Argument in Arguments) Info.ArgumentList.Add(Argument);

            using (Process Started = Process.Start(Info))
                return Started != null;
        });

        // Without -startup and -hidden: after "Restart now" the new version opens its window, however this one was started
        private static string[] Forwarded(IEnumerable<string> Own) =>
            Own.Where(Argument => Argument != FailedFlag && Argument != Program.StartupFlag && Argument != Program.HiddenFlag).Concat(RestartFlags).ToArray();

#if UPDATE_TEST_FEED
        private const string RecordName = "update-test.sha256"; // an updater test build runs next to the real app, and must not disturb its record
#else
        private const string RecordName = "update.sha256";
#endif

        /// <summary>
        /// Where the hash of the update this app downloaded is kept: outside the app's folder, which may be Downloads,
        /// where a website could drop a fake "….update.exe" of its own.
        /// </summary>
        private static string DownloadRecordPath
        {
            get
            {
#if DEBUG
                if (TestFolder != null) return Path.Combine(TestFolder, RecordName);
#endif
                return Path.Combine(LocalFiles.AppDataFolder, RecordName);
            }
        }

        /// <summary>Lines: the hash, the staged file's path, "early" for an early version (empty for a release), and "switch" when it may be an older version.</summary>
        private static void RememberDownload(string Staged, string Hash, bool Early, bool Switch) =>
            File.WriteAllLines(DownloadRecordPath, new[] { Hash, Path.GetFullPath(Staged), Early ? "early" : string.Empty, Switch ? "switch" : string.Empty });

        private static string[] ReadRecord()
        {
            try { return File.Exists(DownloadRecordPath) ? File.ReadAllLines(DownloadRecordPath) : Array.Empty<string>(); }
            catch { return Array.Empty<string>(); }
        }

        /// <summary>Whether the record is about this copy's staged file. Every copy of the app of one Windows user shares the record.</summary>
        private static bool IsOwnRecord(string[] Record) => Record.Length >= 2 && string.Equals(Record[1], Path.GetFullPath(StagedFile), StringComparison.OrdinalIgnoreCase);

        /// <summary>Whether the build this copy has waiting is an early version. Another copy's record says nothing about it.</summary>
        private static bool RecordSaysEarly(string[] Record) => Record.Length >= 3 && Record[2] == "early" && IsOwnRecord(Record);

        /// <summary>Deletes the record, unless it is another copy's: that copy's waiting update would be thrown away with it.</summary>
        private static void ForgetDownload()
        {
            string[] Record = ReadRecord();

            if (Record.Length < 2 || IsOwnRecord(Record)) TryDelete(DownloadRecordPath);
        }

        /// <summary>
        /// Whether a staged download should be installed over this version: it is newer, or it is the exact file this app
        /// downloaded to go back, which is older. Runs before settings are read, so it uses only the record.
        /// </summary>
        private static bool MayInstall(string Download)
        {
            Version Downloaded = VersionOf(Download);

            if (Downloaded > CurrentVersion) return true;

            string[] Record = ReadRecord();

            return Downloaded != CurrentVersion && Downloaded.Major > 0 && Record.Length >= 4 && Record[3] == "switch" && IsOwnDownload(Download);
        }

        /// <summary>
        /// Whether the staged "….update.exe" is the exact file this app downloaded: the hash recorded at download time
        /// matches and it has no "came from the internet" mark (the app's own downloads never get one, a browser's always do).
        /// </summary>
        private static bool IsOwnDownload(string Staged) => LocalFiles.Succeeds(() =>
        {
            if (LocalFiles.CameFromInternet(Staged) || !File.Exists(DownloadRecordPath)) return false;

            string[] Record = File.ReadAllLines(DownloadRecordPath);

            return Record.Length >= 2
                && string.Equals(Record[1], Path.GetFullPath(Staged), StringComparison.OrdinalIgnoreCase)
                && string.Equals(Record[0], LocalFiles.Sha256Of(Staged), StringComparison.OrdinalIgnoreCase);
        });

        private static bool StartInstaller(bool Relaunch, string[] Forward)
        {
            // Never run a "….update.exe" the app did not download itself; delete it instead, and a real update is downloaded again
            if (!IsOwnDownload(StagedFile))
            {
                TryDelete(StagedFile);

                return false;
            }

            ProcessStartInfo Info = new ProcessStartInfo(StagedFile)
            {
                WorkingDirectory = Program.DataFolder // the data files live in the working directory, and the new version must find them
            };

            Info.ArgumentList.Add(InstallFlag);
            Info.ArgumentList.Add(Environment.ProcessPath);
            Info.ArgumentList.Add(Environment.ProcessId.ToString());

            if (Relaunch)
            {
                Info.ArgumentList.Add(RelaunchFlag);

                foreach (string Argument in Forward) Info.ArgumentList.Add(Argument);
            }

            return Launch(Info);
        }

        /// <summary>
        /// Step 2, in the downloaded copy: "-apply-update &lt;exe to replace&gt; &lt;its process id&gt; [-relaunch [arguments...]]".
        /// Returns true when this process was started to install an update, and so should do nothing else.
        /// </summary>
        public static bool RunInstaller(string[] Arguments)
        {
            int Flag = Array.IndexOf(Arguments, InstallFlag);

            if (Flag < 0) return false;

            try
            {
                if (Arguments.Length < Flag + 3 || !int.TryParse(Arguments[Flag + 2], out int OldProcessId)) return true;

                string Target = Path.GetFullPath(Arguments[Flag + 1]);

                // Only ever replace the exe this copy was downloaded for: "X.exe" from "X.update.exe" in the same folder.
                if (!string.Equals(StagedPath(Target), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) return true;

                int Relaunch = Array.IndexOf(Arguments, RelaunchFlag, Flag + 3);
                bool Installed = false;

                try
                {
                    if (WaitForExit(OldProcessId, TimeSpan.FromSeconds(30)))
                        using (Mutex Instance = new Mutex(false, Program.InstanceMutexName)) // while this is held, a copy the user starts by hand says "already running" instead of getting in the way
                        {
                            bool Held;

                            try { Held = Instance.WaitOne(TimeSpan.FromSeconds(15)); }
                            catch (AbandonedMutexException) { Held = true; }

                            if (Held)
                                try { Installed = Replace(Environment.ProcessPath, Target); }
                                finally { Instance.ReleaseMutex(); }
                        }
                }
                catch { }

                if (Relaunch >= 0 && File.Exists(Target))
                {
                    ProcessStartInfo Info = new ProcessStartInfo(Target) { UseShellExecute = false, WorkingDirectory = Program.DataFolder };

                    if (!Installed) Info.ArgumentList.Add(FailedFlag); // tells the old version not to try the same download again straight away

                    foreach (string Argument in Arguments.Skip(Relaunch + 1)) Info.ArgumentList.Add(Argument);

                    Process.Start(Info)?.Dispose();
                }
            }
            catch { }

            return true;
        }

        private static bool WaitForExit(int ProcessId, TimeSpan Limit) => LocalFiles.Succeeds(() =>
        {
            try { using (Process Old = Process.GetProcessById(ProcessId)) return Old.WaitForExit(Limit); }
            catch (ArgumentException) { return true; } // already gone
        });

        /// <summary>Puts the new exe in the old one's place, keeping the old one as the backup. Puts the old one back if that fails.</summary>
        private static bool Replace(string NewExe, string Target)
        {
            string Backup = BackupPath(Target);
            bool Moved = false;

            for (int Attempt = 0; Attempt < 20; Attempt++) // antivirus scanners tend to hold a freshly written exe for a moment
                try
                {
                    if (!Moved)
                    {
                        File.Move(Target, Backup, true);

                        Moved = true;
                    }

                    File.Copy(NewExe, Target, true);

                    return true;
                }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { Thread.Sleep(250); }

            if (Moved)
                try { File.Move(Backup, Target, true); } catch { }

            return false;
        }

        // Leftovers next to the exe: copies made by a downloaded copy that was run as the app, the backup of the version before, a download that was cut short, and a download that is no longer newer.
        private static void CleanUp()
        {
            string Exe = Environment.ProcessPath;

            if (string.IsNullOrEmpty(Exe) || !(IsSingleFile || Testing)) return;

            string Download = StagedFile;

            TryDelete(Download + ".part");

            // Left by older versions when the downloaded copy was run as the app: it updated and backed up itself.
            TryDelete(Sibling(Exe, ".update.update.exe"));
            TryDelete(Sibling(Exe, ".update.update.exe.part"));
            TryDelete(Sibling(Exe, ".update.backup.exe"));

            if (!File.Exists(Download) && !File.Exists(BackupPath(Exe))) return;

            Version Downloaded = File.Exists(Download) ? VersionOf(Download) : null;

            if (Downloaded != null && CanInstall && !InstallFailed && MayInstall(Download))
            {
                Staged = new ReleaseInfo { Version = Downloaded, IsEarly = RecordSaysEarly(ReadRecord()) }; // still waiting; it goes in when the app closes
                Downloaded = null;
            }

            // Nothing is waiting, so the record of the last download (which may allow a step back to an older version) has done its job.
            if (Staged == null) ForgetDownload();

            // The copy that did the installing may still be on its way out, and its file cannot be deleted until it is.
            for (int Tries = 20; Tries > 0 && !AllGone(); Tries--) Thread.Sleep(TimeSpan.FromSeconds(0.5));

            bool AllGone()
            {
                if (Downloaded != null) TryDelete(Download);

                TryDelete(BackupPath(Exe));

                return !File.Exists(BackupPath(Exe)) && (Downloaded == null || !File.Exists(Download));
            }
        }

        #endregion
    }
}
