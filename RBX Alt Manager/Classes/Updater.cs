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

        /// <summary>For a branch test build: its release tag ("test-feature-x") and branch. Empty for a normal release.</summary>
        public string Tag = string.Empty;
        public string Branch = string.Empty;
        public string Commit = string.Empty;

        public bool IsTest => Tag.Length > 0;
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
    /// Branch test builds (.github/workflows/test-build.yml): every push to a branch other than master is built as a
    /// pre-release tagged "test-&lt;branch&gt;", signed with a separate test key. Ordinary copies never look at them
    /// (/releases/latest and the update log skip pre-releases). Only a copy whose RAMSettings.ini has
    /// [Developer] TestBranches=true shows the branch picker (Settings > Developer); the branch picked is
    /// [Developer] TestBranch. Picking one is a "switch": its build is installed even when its version number is lower,
    /// and picking master (or turning TestBranches off) switches back to the normal releases the same way.
    /// The test key is only trusted for a build fetched as a test build, which only happens on such a copy.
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

        private const long MaxDownloadBytes = 300L * 1024 * 1024;

        #region What the interface shows

        /// <summary>Raised (on any thread) whenever something below changes.</summary>
        public static event Action Changed;

        public static UpdateState State { get; private set; }

        /// <summary>One sentence about where things stand, for the interface.</summary>
        public static string StatusText { get; private set; } = string.Empty;

        /// <summary>The newest release GitHub reported, when it is newer than this build.</summary>
        public static ReleaseInfo Latest { get; private set; }

        /// <summary>True the first time the app runs after it was updated, until the update log has been opened.</summary>
        public static bool JustUpdated { get; private set; }

        public static Version CurrentVersion { get; } = Normalize(typeof(Updater).Assembly.GetName().Version);

        private static string BuildMetadata(string Key) => typeof(Updater).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(Attribute => Attribute.Key == Key)?.Value ?? string.Empty;

        /// <summary>A branch test build, made by the test-build workflow and installed through the branch picker.</summary>
        public static bool IsTestBuild { get; } = string.Equals(BuildMetadata("UpdateChannel"), "test", StringComparison.OrdinalIgnoreCase);

        /// <summary>Builds made by the release (or test-build) workflow replace themselves; anything built on a PC does not.</summary>
        public static bool IsReleaseBuild { get; } = IsTestBuild || string.Equals(BuildMetadata("UpdateChannel"), "release", StringComparison.OrdinalIgnoreCase);

        /// <summary>The test release this build came from ("test-feature-x"), empty for a normal release.</summary>
        public static string BuildTag { get; } = IsTestBuild && IsValidTestTag(BuildMetadata("TestTag")) ? BuildMetadata("TestTag") : string.Empty;

        /// <summary>The branch this test build was made from, empty for a normal release.</summary>
        public static string BuildBranch { get; } = BuildTag.Length == 0 ? string.Empty : BuildMetadata("TestBranch").Length > 0 ? BuildMetadata("TestBranch") : BuildTag.Substring(TestTagPrefix.Length);

        /// <summary>The commit this build was made from, when the workflow recorded it.</summary>
        public static string BuildCommit { get; } = BuildMetadata("Commit");

#pragma warning disable IL3000 // an empty Location is exactly how a single-file build is recognised
        private static bool IsSingleFile { get; } = string.IsNullOrEmpty(typeof(Updater).Assembly.Location);
#pragma warning restore IL3000

        /// <summary>Whether this build can replace itself with a newer one.</summary>
        public static bool CanInstall => IsReleaseBuild && IsSingleFile && !string.IsNullOrEmpty(Environment.ProcessPath);

        /// <summary>Whether new versions are downloaded and installed without being asked (Settings).</summary>
        public static bool Automatic => AccountManager.General == null || !AccountManager.General.Exists("AutoUpdate") || AccountManager.General.Get<bool>("AutoUpdate");

        /// <summary>"4.0.12" for a version (the fourth number only when it is used).</summary>
        public static string Display(Version Version) => Version == null ? string.Empty : Version.Revision > 0 ? Version.ToString(4) : Version.ToString(3);

        /// <summary>"version 4.1.12" for a release, "the feature/x test build (4.1.12.345)" for a test build.</summary>
        private static string Describe(ReleaseInfo Release) =>
            Release.IsTest ? $"the {(Release.Branch.Length > 0 ? Release.Branch : Release.Tag.Substring(TestTagPrefix.Length))} test build ({Display(Release.Version)})" : $"version {Display(Release.Version)}";

        private static string Sentence(string Text) => Text.Length == 0 ? Text : char.ToUpperInvariant(Text[0]) + Text.Substring(1);

        private static void Set(UpdateState NewState, string Text)
        {
            State = NewState;
            StatusText = Text ?? string.Empty;

            try { Changed?.Invoke(); } catch (Exception x) { Program.Logger.Error($"Updater: a listener failed: {x.Message}"); }
        }

        /// <summary>"Version 4.1.12" or "The feature/x test build (…)" when one is downloaded and waiting to be installed, otherwise null.</summary>
        public static string ReadyDescription => State == UpdateState.Ready && Staged != null ? Sentence(Describe(Staged)) : null;

        private static Version Notified; // every later check says it is ready again

        private static void SetReady()
        {
            ReleaseInfo Ready = Staged;
            string Text = $"{Sentence(Describe(Ready))} is ready. It installs when you exit the app.";

            Set(UpdateState.Ready, Text);

            if (Ready.Version == Notified) return;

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

        #region Branch test builds

        public const string TestTagPrefix = "test-";

        /// <summary>A test release tag as the workflow makes them: "test-" and then letters, digits, '.', '_' or '-'.</summary>
        public static bool IsValidTestTag(string Tag)
        {
            if (string.IsNullOrEmpty(Tag) || Tag.Length <= TestTagPrefix.Length || Tag.Length > 120 || !Tag.StartsWith(TestTagPrefix, StringComparison.Ordinal)) return false;

            foreach (char C in Tag)
                if (!(C is >= 'a' and <= 'z' || C is >= 'A' and <= 'Z' || C is >= '0' and <= '9' || C == '.' || C == '_' || C == '-')) return false;

            return true;
        }

        /// <summary>The hidden switch that shows the branch picker: [Developer] TestBranches=true in RAMSettings.ini.</summary>
        public static bool TestBranchesUnlocked
        {
            get
            {
                try { return AccountManager.Developer != null && AccountManager.Developer.Get<bool>("TestBranches"); }
                catch { return false; } // anything but true/false
            }
        }

        /// <summary>The test release that should be installed, or empty for the normal releases from master.</summary>
        public static string WantedTag
        {
            get
            {
                if (!TestBranchesUnlocked) return string.Empty;

                string Tag = AccountManager.Developer.Get("TestBranch") ?? string.Empty;

                return IsValidTestTag(Tag) ? Tag : string.Empty;
            }
        }

        /// <summary>
        /// A test build started on a copy that never had the picker (the first one is installed by hand) unlocks it and
        /// keeps its own branch, instead of switching itself straight back to master. Turning TestBranches off afterwards
        /// is respected.
        /// </summary>
        private static void AdoptTestBuild()
        {
            IniSection Developer = AccountManager.Developer;

            if (BuildTag.Length == 0 || Developer == null || Developer.Exists("TestBranches")) return;

            Developer.Set("TestBranches", "true", "Shows the branch picker in Settings > Developer (branch test builds)");
            Developer.Set("TestBranch", BuildTag, "The branch test build to run (Settings > Developer); empty for the normal releases");
            AccountManager.SaveSettings();
        }

        /// <summary>Picks the branch to run (empty for master) and starts installing its build straight away.</summary>
        public static async Task SwitchToAsync(string Tag)
        {
            if (!TestBranchesUnlocked) return;

            AccountManager.Developer.Set("TestBranch", IsValidTestTag(Tag) ? Tag : string.Empty, "The branch test build to run (Settings > Developer); empty for the normal releases");
            AccountManager.SaveSettings();

            await CheckAsync(true).ConfigureAwait(false);
        }

        /// <summary>Every branch that has a test build right now, newest first. Throws an <see cref="UpdateException"/> when GitHub cannot be asked.</summary>
        public static async Task<IReadOnlyList<ReleaseInfo>> GetTestBuildsAsync()
        {
            (HttpStatusCode Status, string Body, string _) = await GetAsync("/releases?per_page=100", null).ConfigureAwait(false);

            if (Status == HttpStatusCode.NotFound) return Array.Empty<ReleaseInfo>();

            return JArray.Parse(Body).OfType<JObject>().Select(Release => ParseTest(Release, null)).Where(Release => Release != null).OrderByDescending(Release => Release.Published).ToList();
        }

        private static string TestETag, TestETagFor;
        private static ReleaseInfo TestSeen;

        private static async Task<ReleaseInfo> FetchTestAsync(string Tag)
        {
            (HttpStatusCode Status, string Body, string ETag) = await GetAsync("/releases/tags/" + Uri.EscapeDataString(Tag), TestETagFor == Tag ? TestETag : null).ConfigureAwait(false);

            if (Status == HttpStatusCode.NotModified && TestETagFor == Tag) return TestSeen;

            TestETag = ETag;
            TestETagFor = Tag;

            return TestSeen = Status == HttpStatusCode.NotFound ? null : ParseTest(JObject.Parse(Body), Tag);
        }

        #endregion

        #region Checking and downloading

        private static ReleaseInfo Staged; // downloaded, checked and waiting next to the exe
        private static Timer CheckTimer;
        private static int Busy;
        private static int InstallAgain;
        private static bool InstallFailed;
        private static string LatestETag;
        private static ReleaseInfo LatestSeen;

        /// <summary>Call once the main window is on screen: tidies up after an update and starts checking in the background.</summary>
        public static void Start()
        {
            InstallFailed = Array.IndexOf(Environment.GetCommandLineArgs(), FailedFlag) >= 0;

            NoteVersionSeen();
            AdoptTestBuild();

            Task.Run(() =>
            {
                CleanUp();

                if (Staged != null && Staged.Tag != WantedTag) DiscardStaged(); // downloaded for a branch that is no longer picked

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
            });
        }

        /// <summary>"Update automatically" was turned on or off (Settings). The checks keep running either way; this starts the next one soon, so turning it on downloads what was found.</summary>
        public static void SetAutomatic(bool On) { if (!InstallFailed) StartChecks(); }

        private static void StartChecks()
        {
            Timer Old = Interlocked.Exchange(ref CheckTimer, new Timer(_ => { _ = CheckAsync(false, Background: true); }, null, FirstCheckDelay, CheckInterval));

            Old?.Dispose();
        }

        /// <summary>
        /// Asks GitHub for the newest release. A newer one is downloaded straight away when updates are automatic or
        /// <paramref name="Install"/> is set; otherwise it is only reported. Never throws: the outcome is in <see cref="State"/>.
        /// </summary>
        /// <param name="Background">A timed check, not one the user asked for: with "Update automatically" off it only reports, even a branch switch.</param>
        public static async Task CheckAsync(bool Install, bool Background = false)
        {
            if (Interlocked.Exchange(ref Busy, 1) == 1)
            {
                if (!Install) return;

                // E.g. a branch was picked during a background check: that check runs again once it is done. If it finished
                // in between, nobody would see the flag, so try once more to run now.
                Volatile.Write(ref InstallAgain, 1);

                if (Interlocked.Exchange(ref Busy, 1) == 1) return;

                Volatile.Write(ref InstallAgain, 0);
            }

            bool Quiet = false;

            try
            {
                string Wanted = WantedTag;
                bool Switching = Wanted != BuildTag;

                // A download for the branch (or master) that is no longer the one picked must not be installed.
                if (Staged != null && Staged.Tag != Wanted) DiscardStaged();

                // A background check while an update is already on offer leaves the offer (and the sidebar card) as it is, instead of hiding it for the check.
                Quiet = !Install && State == UpdateState.Available && Latest != null;

                if (Staged == null && !Quiet) Set(UpdateState.Checking, Wanted.Length > 0 ? "Checking for a new test build..." : "Checking for updates...");

                ReleaseInfo Newest = Wanted.Length > 0 ? await FetchTestAsync(Wanted).ConfigureAwait(false) : await FetchLatestAsync().ConfigureAwait(false);

                // Normally only a newer version is installed. Switching branch (or back to master) takes whatever that build is.
                bool Take = Newest != null && (Newest.Version > CurrentVersion || (Switching && Newest.Version != CurrentVersion));

                if (!Take)
                {
                    Latest = null;

                    if (Staged != null) SetReady(); // cannot be older than what is staged in practice, but never drop a checked download
                    else if (Wanted.Length > 0) Set(UpdateState.UpToDate, Newest == null ? $"{Wanted.Substring(TestTagPrefix.Length)} has no test build yet. One is made a few minutes after each push." : $"You have the newest test build of {(Newest.Branch.Length > 0 ? Newest.Branch : BuildBranch)}.");
                    else Set(UpdateState.UpToDate, Newest == null ? "No updates have been published yet." : "You have the latest version.");

                    return;
                }

                Latest = Newest;

                if (Staged != null && Staged.Version >= Newest.Version)
                {
                    SetReady();
                    return;
                }

                if (!CanInstall)
                {
                    Set(UpdateState.Available, $"{Sentence(Describe(Newest))} has been released. This is a local build, so it does not replace itself.");
                    return;
                }

                // Picking a branch is the user asking for its build, so a switch does not wait for "Install update"
                // (but a timed check with automatic updates off never downloads anything on its own).
                if (!Install && !Automatic && !(Switching && !Background))
                {
                    Set(UpdateState.Available, $"{Sentence(Describe(Newest))} is available.");
                    return;
                }

                await DownloadAsync(Newest).ConfigureAwait(false);

                InstallFailed = false;

                SetReady();
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Updater: {x}");

                if (Staged != null) SetReady();
                else if (!Quiet) Set(UpdateState.Failed, x is UpdateException ? x.Message : $"The update could not be downloaded: {x.Message}"); // a background check that failed keeps the offer it had
            }
            finally
            {
                Volatile.Write(ref Busy, 0);

                if (Interlocked.Exchange(ref InstallAgain, 0) == 1) _ = CheckAsync(true);
            }
        }

        /// <summary>Throws away a checked download that is no longer wanted (another branch was picked since).</summary>
        private static void DiscardStaged()
        {
            Program.Logger.Info($"Updater: {Describe(Staged)} was downloaded but is no longer the build picked, so it is thrown away.");

            Staged = null;

            TryDelete(StagedPath(Environment.ProcessPath));
            TryDelete(DownloadRecordPath);
        }

        private static async Task<ReleaseInfo> FetchLatestAsync()
        {
            (HttpStatusCode Status, string Body, string ETag) = await GetAsync("/releases/latest", LatestETag).ConfigureAwait(false);

            if (Status == HttpStatusCode.NotModified) return LatestSeen;

            LatestETag = ETag;

            return LatestSeen = Status == HttpStatusCode.NotFound ? null : Parse(JObject.Parse(Body)); // "not found" is how GitHub says there is no release yet
        }

        private static async Task DownloadAsync(ReleaseInfo Release)
        {
            if (string.IsNullOrEmpty(Release.DownloadUrl)) throw new UpdateException($"{Sentence(Describe(Release))} has no download attached to it yet.");

            string Target = StagedPath(Environment.ProcessPath);
            string Part = Target + ".part";

            Set(UpdateState.Downloading, $"Downloading {Describe(Release)}...");

            try
            {
                string Hash;
                long Received = 0;

                using (CancellationTokenSource Limit = new CancellationTokenSource(TimeSpan.FromMinutes(15)))
                using (HttpResponseMessage Response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, Release.DownloadUrl), HttpCompletionOption.ResponseHeadersRead, Limit.Token).ConfigureAwait(false))
                {
                    if (!Response.IsSuccessStatusCode) throw new UpdateException($"The download failed (GitHub answered {(int)Response.StatusCode}).");

                    FileStream Output;

                    try { Output = new FileStream(Part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true); }
                    catch (Exception x) when (x is UnauthorizedAccessException || x is IOException)
                    {
                        throw new UpdateException("The update could not be saved: the app's folder cannot be written to. Move the app to a folder of your own, such as one on the desktop.", x);
                    }

                    using (Output)
                    using (Stream Input = await Response.Content.ReadAsStreamAsync(Limit.Token).ConfigureAwait(false))
                    using (IncrementalHash Hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                    {
                        byte[] Buffer = new byte[81920];
                        int Read, LastPercent = -1;

                        while ((Read = await Input.ReadAsync(Buffer.AsMemory(), Limit.Token).ConfigureAwait(false)) > 0)
                        {
                            if ((Received += Read) > MaxDownloadBytes) throw new UpdateException("The download is far larger than the app should be, so it was stopped.");

                            Hasher.AppendData(Buffer, 0, Read);

                            await Output.WriteAsync(Buffer.AsMemory(0, Read), Limit.Token).ConfigureAwait(false);

                            int Percent = Release.Size > 0 ? (int)(Received * 100 / Release.Size) / 10 * 10 : -1;

                            if (Percent != LastPercent && Percent >= 0)
                                Set(UpdateState.Downloading, $"Downloading {Describe(Release)}... {LastPercent = Percent}%");
                        }

                        Hash = Convert.ToHexString(Hasher.GetHashAndReset());
                    }
                }

                // Three independent checks that what arrived is the release GitHub described, whole and unaltered.
                if (Release.Size > 0 && Received != Release.Size)
                    throw new UpdateException("The download was incomplete. It will be tried again.");

                if (!string.IsNullOrEmpty(Release.Sha256) && !string.Equals(Hash, Release.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new UpdateException("The download did not match the checksum GitHub lists for it, so it was thrown away.");

                // The check that matters: signed with the release key, for this exact file and version. Without it, anyone who
                // could change the releases on GitHub could send any program to every copy of the app.
                if (!await IsSignedAsync(Release, Hash).ConfigureAwait(false))
                    throw new UpdateException($"{Sentence(Describe(Release))} is not signed by the app's {(Release.IsTest ? "test" : "release")} key, so it was not installed.");

                if (VersionOf(Part) != Release.Version)
                    throw new UpdateException($"The download is not version {Display(Release.Version)} of this app, so it was thrown away.");

                File.Move(Part, Target, true);

                // A switch to another branch (or back to master) may go to a lower version number; the record says it was asked for.
                RememberDownload(Target, Hash, Release.Tag, Release.Version <= CurrentVersion);

                Staged = Release;

                Program.Logger.Info($"Updater: {Describe(Release)} is downloaded and will be installed when the app closes.");
            }
            catch (OperationCanceledException x) { throw new UpdateException("The download took too long and was stopped. It will be tried again.", x); }
            finally { TryDelete(Part); }
        }

        #endregion

        #region The update log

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
            IniSection General = AccountManager.General;

            if (General == null) return;

            if (General.Exists("LastSeenVersion") && TryParseVersion(General.Get("LastSeenVersion"), out Version Seen))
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

        /// <summary>Downloads the release's .sig file and checks it against the downloaded exe's hash. No signature, no update.</summary>
        private static async Task<bool> IsSignedAsync(ReleaseInfo Release, string Sha256Hex)
        {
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

                // The test key only counts for a build fetched as a branch test build, which only a copy with the branch picker unlocked asks for.
                bool Valid = UpdateSignature.Verify(Signature, Release.Version, Sha256Hex, Release.IsTest ? TestFeedKeys.Concat(UpdateSignature.TestKeys).ToArray() : TestFeedKeys);

                if (!Valid) Program.Logger.Warn($"Updater: the signature of version {Display(Release.Version)} does not match");

                return Valid;
            }
            catch (Exception x) when (!(x is UpdateException))
            {
                Program.Logger.Warn($"Updater: could not check the signature of version {Display(Release.Version)}: {x.Message}");
                return false;
            }
        }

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

        private static async Task<HttpResponseMessage> SendAsync(HttpRequestMessage Request, HttpCompletionOption Completion, CancellationToken Token)
        {
            using (Request)
                try { return await Http.Client.SendAsync(Request, Completion, Token).ConfigureAwait(false); }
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

        /// <summary>
        /// Reads a branch test build: a pre-release tagged "test-…" whose notes carry "Version: x.y.z.w" and "Branch: name".
        /// With <paramref name="Tag"/> set, only that one. Anything else is skipped.
        /// </summary>
        private static ReleaseInfo ParseTest(JObject Release, string Tag)
        {
            string Name = Release.Value<string>("tag_name") ?? string.Empty;

            if (Release.Value<bool?>("draft") == true || Release.Value<bool?>("prerelease") != true || !IsValidTestTag(Name)) return null;
            if (Tag != null && Name != Tag) return null;

            string Body = Release.Value<string>("body") ?? string.Empty;
            string Field(string Key) => Body.Split('\n').Select(Line => Line.Trim()).FirstOrDefault(Line => Line.StartsWith(Key + ":", StringComparison.OrdinalIgnoreCase))?.Substring(Key.Length + 1).Trim() ?? string.Empty;

            if (!TryParseVersion(Field("Version"), out Version Parsed)) return null;

            ReleaseInfo Info = new ReleaseInfo
            {
                Version = Parsed,
                Tag = Name,
                Branch = Field("Branch"),
                Commit = Field("Commit"),
                Title = Release.Value<string>("name"),
                Notes = Body,
                Published = Release.Value<DateTime?>("published_at")?.ToLocalTime() ?? DateTime.MinValue
            };

            ReadAssets(Release, Info, DownloadPrefix + Name + "/"); // only this release's own files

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

        private static string Sibling(string Exe, string Ending) => Path.Combine(Path.GetDirectoryName(Exe), Path.GetFileNameWithoutExtension(Exe) + Ending);

        private static string StagedPath(string Exe) => Sibling(Exe, ".update.exe");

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
        public static void RestartToInstall()
        {
            if (Staged == null || MainWindow.Instance == null) return;

            RestartRequested = true;

            MainWindow.Instance.ExitApp();

            if (!Program.Closed) RestartRequested = false; // closing was refused, so a later, ordinary close must not restart
        }

        /// <summary>
        /// Step 1, on the way out: hands over to the downloaded copy, which installs itself once this process is gone.
        /// Call as the very last thing in Main.
        /// </summary>
        public static void InstallOnExit()
        {
            try
            {
                if (!CanInstall || Staged == null || !File.Exists(StagedPath(Environment.ProcessPath))) return;

                if (StartInstaller(RestartRequested, ForwardedArguments()))
                    Environment.Exit(0); // nothing may keep this process alive now: the installer is waiting for it to end
            }
            catch (Exception x) { Program.Logger.Error($"Updater: could not start the installer: {x.Message}"); }
        }

        /// <summary>
        /// Step 1, at start-up: if a downloaded update is still waiting (the app was not closed normally last time), it is
        /// installed first and the app starts again as the new version. Returns true when this process should exit at once.
        /// Runs before anything else in Main, so it must not touch settings, logging or the interface.
        /// </summary>
        public static bool InstallDownloadedUpdate(string[] Arguments)
        {
            try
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
            }
            catch { return false; }
        }

        /// <summary>
        /// When the downloaded copy ("X.update.exe") is opened by hand instead of being started as the installer, it opens
        /// "X.exe" and exits; "X.exe" then installs it if it is newer, or deletes it if not.
        /// Returns true when this process should exit at once. Runs before anything else in Main, like InstallDownloadedUpdate.
        /// </summary>
        public static bool StartMainExeInstead(string[] Arguments)
        {
            try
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
            }
            catch { return false; }
        }

        // Without -startup: after "Restart now" the new version opens its window, however this one was started
        private static string[] ForwardedArguments() => Environment.GetCommandLineArgs().Skip(1).Where(Argument => Argument != FailedFlag && Argument != Program.StartupFlag).ToArray();

        /// <summary>
        /// Where the hash of the update this app downloaded is kept: outside the app's folder, which may be Downloads,
        /// where a website could drop a fake "….update.exe" of its own.
        /// </summary>
        private static string DownloadRecordPath => Path.Combine(LocalFiles.AppDataFolder, "update.sha256");

        /// <summary>Lines: the hash, the staged file's path, the test tag it came from (empty for a release), and "switch" when it may be an older version.</summary>
        private static void RememberDownload(string Staged, string Hash, string Tag, bool Switch) =>
            File.WriteAllLines(DownloadRecordPath, new[] { Hash, Path.GetFullPath(Staged), Tag ?? string.Empty, Switch ? "switch" : string.Empty });

        private static string[] ReadRecord()
        {
            try { return File.Exists(DownloadRecordPath) ? File.ReadAllLines(DownloadRecordPath) : Array.Empty<string>(); }
            catch { return Array.Empty<string>(); }
        }

        /// <summary>
        /// Whether a staged download should be installed over this version: it is newer, or it is the exact file this app
        /// downloaded for a switch of branch, which may be older. Runs before settings are read, so it uses only the record.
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
        private static bool IsOwnDownload(string Staged)
        {
            try
            {
                if (LocalFiles.CameFromInternet(Staged) || !File.Exists(DownloadRecordPath)) return false;

                string[] Record = File.ReadAllLines(DownloadRecordPath);

                return Record.Length >= 2
                    && string.Equals(Record[1], Path.GetFullPath(Staged), StringComparison.OrdinalIgnoreCase)
                    && string.Equals(Record[0], LocalFiles.Sha256Of(Staged), StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static bool StartInstaller(bool Relaunch, string[] Forward)
        {
            // Never run a "….update.exe" the app did not download itself; delete it instead, and a real update is downloaded again
            if (!IsOwnDownload(StagedPath(Environment.ProcessPath)))
            {
                TryDelete(StagedPath(Environment.ProcessPath));

                return false;
            }

            ProcessStartInfo Info = new ProcessStartInfo(StagedPath(Environment.ProcessPath))
            {
                UseShellExecute = false,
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

            using (Process Installer = Process.Start(Info))
                return Installer != null;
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

        private static bool WaitForExit(int ProcessId, TimeSpan Limit)
        {
            try
            {
                using (Process Old = Process.GetProcessById(ProcessId))
                    return Old.WaitForExit((int)Limit.TotalMilliseconds);
            }
            catch (ArgumentException) { return true; } // already gone
            catch { return false; }
        }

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

            if (string.IsNullOrEmpty(Exe) || !IsSingleFile) return;

            string Download = StagedPath(Exe);

            TryDelete(Download + ".part");

            // Left by older versions when the downloaded copy was run as the app: it updated and backed up itself.
            TryDelete(Sibling(Exe, ".update.update.exe"));
            TryDelete(Sibling(Exe, ".update.update.exe.part"));
            TryDelete(Sibling(Exe, ".update.backup.exe"));

            if (!File.Exists(Download) && !File.Exists(BackupPath(Exe))) return;

            Version Downloaded = File.Exists(Download) ? VersionOf(Download) : null;

            if (Downloaded != null && CanInstall && !InstallFailed && MayInstall(Download))
            {
                string[] Record = ReadRecord();
                string Tag = Record.Length >= 3 && IsValidTestTag(Record[2]) ? Record[2] : string.Empty;

                Staged = new ReleaseInfo { Version = Downloaded, Tag = Tag }; // still waiting; it goes in when the app closes
                Downloaded = null;
            }

            // Nothing is waiting, so the record of the last download (which may allow a switch to an older version) has done its job.
            if (Staged == null) TryDelete(DownloadRecordPath);

            // The copy that did the installing may still be on its way out, and its file cannot be deleted until it is.
            for (int Attempt = 0; Attempt < 20; Attempt++)
            {
                if (Downloaded != null) TryDelete(Download);

                TryDelete(BackupPath(Exe));

                if ((Downloaded == null || !File.Exists(Download)) && !File.Exists(BackupPath(Exe))) return;

                Thread.Sleep(500);
            }
        }

        #endregion
    }
}
