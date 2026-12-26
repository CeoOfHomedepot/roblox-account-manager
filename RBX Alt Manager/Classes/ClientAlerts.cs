using Newtonsoft.Json;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Discord alerts: tells the user's own Discord channel, through a webhook they made there, when an account crashes,
    /// loses its game, is closed by the manager or is signed out.
    ///
    /// Whoever has a webhook's address can post to that channel, so it is a secret: it is kept encrypted for this Windows
    /// user (DPAPI), is never logged or shown again, and only a real https Discord webhook address is ever accepted.
    ///
    /// Alerts that come together are sent as one message. The sender only exists while there is something to send, at most
    /// <see cref="MaxWaiting"/> alerts wait at a time, and Discord's rate limit is respected.
    /// </summary>
    internal static class ClientAlerts
    {
        public const string WebhookKey = "Webhook", CrashKey = "OnCrash", DisconnectKey = "OnDisconnect", ClosedKey = "OnClosed", SignedOutKey = "OnSignedOut";

        private const int MaxWaiting = 50, MaxMessage = 1900, MaxPictures = 5, MaxFromScripts = 20; // Discord takes 2000 characters

        private static TimeSpan Gather = TimeSpan.FromSeconds(2), Between = TimeSpan.FromSeconds(5);

        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Discord webhook"); // so another saved secret can't be put in its place

        private static readonly object Sync = new object();
        private static readonly Queue<(string Line, byte[] Picture, bool Script)> Waiting = new Queue<(string, byte[], bool)>(); // a JPEG with a line, or null; at most MaxPictures of them. Script: at most MaxFromScripts, so scripts leave room for the app's own alerts
        private static int Dropped;
        private static bool Sending;
        private static Uri Target;       // null while no webhook is set
        private static bool Gone;        // Discord said the webhook no longer exists: nothing is collected until it is set again
        private static string Problem;   // why alerts are not arriving, for Settings
        private static readonly CancellationTokenSource Stopping = new CancellationTokenSource(); // lives as long as the app

        private static volatile bool OnCrash, OnDisconnect, OnClosed, OnSignedOut; // false while no webhook is set

        /// <summary>Raised from any thread when <see cref="Status"/> may have changed.</summary>
        public static event Action StatusChanged;

        public static bool HasWebhook { get { lock (Sync) return Target != null; } }

        /// <summary>The webhook in use, for the PC watch (the server posts to it when this PC can not). Null while none is set or Discord said it is gone.</summary>
        internal static Uri Webhook { get { lock (Sync) return Gone ? null : Target; } }
        public static bool WantsCrashes => OnCrash;

        /// <summary>There is a webhook and, as far as is known, it works.</summary>
        public static bool Ready { get { lock (Sync) return Target != null && !Gone; } }

        public static string Status
        {
            get { lock (Sync) return Problem ?? (Target != null ? "Connected. Alerts go to the channel this webhook was made for." : "Not connected."); }
        }

        #region Settings

        /// <summary>Reads the settings again. Called at start-up and when one is changed.</summary>
        public static void LoadSetting()
        {
            SettingsGroup Saved = AccountManager.Alerts;

            if (Saved == null) return;

            string Stored = Saved.Get(WebhookKey);
            Uri Address = ReadStored(Stored);

#if DEBUG
            // Tests only: RAM_TEST_DISCORD names a file that gets what would have been sent, instead of Discord
            if (Environment.GetEnvironmentVariable("RAM_TEST_DISCORD") is string TestFile)
            {
                Address = new Uri("https://discord.com/api/webhooks/12345/" + new string('t', 30));
                Gather = Between = TimeSpan.FromMilliseconds(300);
                Send = async (Request, Token) =>
                {
                    string Body = Encoding.Latin1.GetString(await Request.Content.ReadAsByteArrayAsync(Token));

                    await System.IO.File.AppendAllTextAsync(TestFile, Body.Replace("\r", "").Replace("\n", " ") + "\n", Token);

                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                };
            }
#endif
            string Trouble = null;

            if (!string.IsNullOrEmpty(Stored) && Address == null) Trouble = "The saved webhook can't be read on this PC or Windows account. Set it again.";

            lock (Sync)
            {
                if (Address != Target || Address == null) Problem = Trouble;

                Target = Address;
                Gone = false;

                if (Address == null) { Waiting.Clear(); Dropped = 0; }

                bool On(string Key) => Address != null && string.Equals(Saved.Get(Key), "true", StringComparison.OrdinalIgnoreCase);

                OnCrash = On(CrashKey);
                OnDisconnect = On(DisconnectKey);
                OnClosed = On(ClosedKey);
                OnSignedOut = On(SignedOutKey);
            }

            ClientMonitor.LoadSetting(); // it looks for crashes
            PcWatch.Apply(); // it uses the same webhook

            RaiseStatus();
        }

        /// <summary>The webhook in a saved setting, or null when there is none or it can't be read on this PC or Windows account.</summary>
        internal static Uri ReadStored(string Stored)
        {
            if (string.IsNullOrEmpty(Stored)) return null;

            try
            {
                byte[] Plain = ProtectedData.Unprotect(Convert.FromHexString(Stored), Entropy, DataProtectionScope.CurrentUser);

                try { return ParseWebhook(Encoding.UTF8.GetString(Plain)); }
                finally { CryptographicOperations.ZeroMemory(Plain); }
            }
            catch (Exception x) when (x is CryptographicException || x is FormatException) { return null; }
        }

        /// <summary>How a webhook is saved. Hex: "=" and "#" mean something in an ini file.</summary>
        internal static string Protect(Uri Address) => Convert.ToHexString(ProtectedData.Protect(Encoding.UTF8.GetBytes(Address.AbsoluteUri), Entropy, DataProtectionScope.CurrentUser));

        /// <summary>Saves a webhook, or removes it when the text is empty. False (and nothing changed) when it is not a Discord webhook address.</summary>
        public static bool SetWebhook(string Text)
        {
            string Stored = null;

            if (!string.IsNullOrWhiteSpace(Text))
            {
                Uri Address = ParseWebhook(Text);

                if (Address == null) return false;

                Stored = Protect(Address);
            }

            lock (Sync) Problem = null;

            AccountManager.Alerts.Set(WebhookKey, Stored);
            AccountManager.SaveSettings();

            LoadSetting();

            return true;
        }

        private static readonly HashSet<string> Hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "discord.com", "discordapp.com", "ptb.discord.com", "canary.discord.com" };

        /// <summary>The webhook's address made anew from its id and token, or null when the text is not a Discord webhook address.</summary>
        internal static Uri ParseWebhook(string Text)
        {
            if (!Uri.TryCreate(Text?.Trim(), UriKind.Absolute, out Uri Given)) return null;
            if (Given.Scheme != Uri.UriSchemeHttps || !Given.IsDefaultPort || Given.UserInfo.Length > 0 || !Hosts.Contains(Given.Host)) return null;

            Match Parts = Regex.Match(Given.AbsolutePath, @"\A/api(?:/v[0-9]{1,2})?/webhooks/([0-9]{5,25})/([A-Za-z0-9_-]{20,200})/?\z");

            return Parts.Success ? new Uri($"https://discord.com/api/webhooks/{Parts.Groups[1].Value}/{Parts.Groups[2].Value}") : null;
        }

        #endregion

        #region What is told

        public static void Crashed(Account Owner, uint ExitCode)
        {
            if (OnCrash) Add($"💥 **{NameOf(Owner)}** crashed (0x{ExitCode:X8})");
        }

        /// <summary>The account's client is still open but is no longer in a game: kicked, connection lost, or the server closed.</summary>
        public static void LostGame(int Pid)
        {
            if (OnDisconnect) Add($"🔌 **{NameOf(OwnerOf(Pid))}** was disconnected from its game");
        }

        /// <summary>The manager closed (or restarted) a client by itself.</summary>
        public static void ClosedByManager(Account Owner, string What)
        {
            if (OnClosed) Add($"🛑 **{NameOf(Owner)}** {What}");
        }

        /// <summary>
        /// For the Watcher: call before the client is closed, while it can still be told whose it is. Null when nobody is to be told.
        /// What it returns takes whether to show a Windows notification as well as the alert.
        /// </summary>
        public static Action<bool> PrepareClosed(int Pid, string Reason)
        {
            if (!OnClosed && !UI.Notifier.On) return null;

            Account Owner = OwnerOf(Pid);

            return Notify =>
            {
                ClosedByManager(Owner, $"was closed by the Watcher ({Plain(Reason)})");

                if (Notify) UI.Notifier.Show("Closed by the Roblox Watcher", () => $"{(Owner == null ? "A Roblox client" : UI.Notifier.NameOf(Owner))}: {Reason}", "watcher");
            };
        }

        private static readonly ConcurrentDictionary<long, DateTime> SignedOutTold = new ConcurrentDictionary<long, DateTime>(); // one entry per account at most

        /// <summary>Roblox no longer accepts the account's cookie. Told at most once a day for each account.</summary>
        public static void SignedOut(Account Owner)
        {
            if (!OnSignedOut || Owner == null || Owner.NeedsLogin) return; // without a cookie: removed while the request ran

            DateTime Now = DateTime.UtcNow;

            if (SignedOutTold.TryGetValue(Owner.RobloxId, out DateTime Told) && Now - Told < TimeSpan.FromDays(1)) return;

            SignedOutTold[Owner.RobloxId] = Now;

            Add($"🔑 **{NameOf(Owner)}** was signed out by Roblox and needs to sign in again");
        }

        /// <summary>
        /// What an account's script wants to tell the user (Hive:Notify), with a JPEG or without (null). False when there is no
        /// webhook or too much is waiting. The picture becomes null when it is not sent along: too many are waiting already.
        /// </summary>
        public static bool FromScript(Account Owner, string Unlisted, string Text, ref byte[] Picture) =>
            Add($"💬 **{(Owner == null ? Plain(Unlisted) : NameOf(Owner))}**: {Plain(Text, 1100)}", ref Picture, true); // 500 characters, each escaped

        /// <summary>As many pictures as may wait are waiting: another one would not be sent, so it need not be taken.</summary>
        public static bool PicturesFull { get { lock (Sync) return Waiting.Count(Each => Each.Picture != null) >= MaxPictures; } }

        internal static Account OwnerOf(int Pid) => ClientMonitor.OwnerOf(RobloxBackground.TrackerOf(Pid, ProcessReader.ReadCommandLine(Pid)));

        // As names are shown in the app: masked while usernames are hidden
        private static string NameOf(Account Owner) => Owner == null ? "An account that was not launched from the manager" : Plain(AccountManager.DisplayName(Owner));

        /// <summary>Text as Discord should show it: none of its characters count as formatting, a mention or a link.</summary>
        internal static string Plain(string Text, int Longest = 60)
        {
            StringBuilder Safe = new StringBuilder();

            foreach (Rune Each in (Text ?? string.Empty).EnumerateRunes())
            {
                if (Safe.Length >= Longest) { Safe.Append('…'); break; }

                if (Rune.IsControl(Each)) { Safe.Append(' '); continue; }
                if (Each.IsAscii && !Rune.IsLetterOrDigit(Each) && Each.Value != ' ') Safe.Append('\\');

                Safe.Append(Each.ToString());
            }

            return Safe.Length == 0 ? "Unnamed account" : Safe.ToString();
        }

        #endregion

        #region Sending

        private static void Add(string Line)
        {
            byte[] None = null;

            Add(Line, ref None);
        }

        private static bool Add(string Line, ref byte[] Picture, bool Script = false)
        {
            Line = $"<t:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}:T> {Line}"; // Discord shows it in each reader's own time

            lock (Sync)
            {
                if (Target == null || Gone || Stopping.IsCancellationRequested) return false;
                if (Script && Waiting.Count(Each => Each.Script) >= MaxFromScripts) return false; // the script is told
                if (Waiting.Count >= MaxWaiting) { Dropped++; return false; }
                if (Picture != null && PicturesFull) Picture = null;

                Waiting.Enqueue((Line, Picture, Script));

                if (Sending) return true;

                Sending = true;
            }

            _ = Task.Run(SendWaiting);

            return true;
        }

        private static async Task SendWaiting()
        {
            try
            {
                await Task.Delay(Gather, Stopping.Token); // alerts that come together go in one message

                while (true)
                {
                    Uri To;
                    string Message;
                    byte[] Picture;

                    lock (Sync)
                    {
                        if (Waiting.Count == 0 || Target == null) { Waiting.Clear(); Dropped = 0; Sending = false; return; }

                        To = Target;
                        Message = TakeMessage(out Picture);
                    }

                    string Failed = await Post(To, Message, 4, Picture);

                    lock (Sync)
                        if (Target == To) Problem = Failed;

                    RaiseStatus();

                    await Task.Delay(Between, Stopping.Token);
                }
            }
            catch (OperationCanceledException) { } // the app is closing
            catch (Exception x)
            {
                Program.Logger.Error($"Sending Discord alerts failed: {x.GetType().Name}");

                lock (Sync) { Waiting.Clear(); Dropped = 0; Sending = false; }
            }
        }

        /// <summary>As many waiting alerts as fit in one message. Under Sync, with at least one waiting. One with a picture is the last in its message, so the picture is under its text.</summary>
        private static string TakeMessage(out byte[] Picture)
        {
            Picture = null;

            StringBuilder Message = new StringBuilder();

            while (Picture == null && Waiting.Count > 0 && (Message.Length == 0 || Message.Length + Waiting.Peek().Line.Length < MaxMessage))
            {
                (string Line, Picture, _) = Waiting.Dequeue();
                Message.Append(Line).Append('\n');
            }

            if (Waiting.Count == 0 && Dropped > 0) { Message.Append($"…and {Dropped} more"); Dropped = 0; }

            return Message.ToString();
        }

        /// <summary>Sends a test message now. Returns null when Discord took it, or what went wrong.</summary>
        public static async Task<string> Test()
        {
            Uri To;

            lock (Sync) To = Target;

            if (To == null) return "Set a webhook first.";

            string Failed;

            try { Failed = await Post(To, "✅ Flam's Account Manager is connected. Alerts will be sent here.", 1); }
            catch (OperationCanceledException) { return "The app is closing."; }

            lock (Sync)
                if (Target == To) Problem = Failed;

            RaiseStatus();

            return Failed;
        }

        internal static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Send = // the tests answer in Discord's place
            (Request, Token) => Http.Client.SendAsync(Request, HttpCompletionOption.ResponseHeadersRead, Token);

        private static HttpContent Contents(string Body, byte[] Picture)
        {
            StringContent Json = new StringContent(Body, Encoding.UTF8, "application/json");

            if (Picture == null) return Json;

            ByteArrayContent File = new ByteArrayContent(Picture);

            File.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");

            return new MultipartFormDataContent { { Json, "payload_json" }, { File, "files[0]", "screenshot.jpg" } };
        }

        /// <summary>Null when Discord took the message, otherwise why not. Never puts the webhook's address in what it returns or logs.</summary>
        private static async Task<string> Post(Uri To, string Message, int Tries, byte[] Picture = null)
        {
            string Body = JsonConvert.SerializeObject(new { content = Message, allowed_mentions = new { parse = Array.Empty<string>() }, flags = 4 }); // nobody is pinged; 4: no link previews
            string Failed = null;

            for (int Attempt = 1; Attempt <= Tries; Attempt++)
            {
                TimeSpan Wait = TimeSpan.FromSeconds(10 * Attempt);

                using (HttpRequestMessage Request = new HttpRequestMessage(HttpMethod.Post, To) { Content = Contents(Body, Picture) })
                using (CancellationTokenSource Limit = CancellationTokenSource.CreateLinkedTokenSource(Stopping.Token))
                {
                    Limit.CancelAfter(TimeSpan.FromSeconds(20));

                    try
                    {
                        using HttpResponseMessage Reply = await Send(Request, Limit.Token);

                        if (Reply.IsSuccessStatusCode) return null;

                        int Code = (int)Reply.StatusCode;

                        if (Reply.StatusCode == HttpStatusCode.NotFound || Reply.StatusCode == HttpStatusCode.Unauthorized)
                        {
                            Forget(To);

                            return "Discord says this webhook no longer exists. Make a new one and set it again.";
                        }

                        if (Reply.StatusCode == HttpStatusCode.TooManyRequests)
                        {
                            TimeSpan Asked = Reply.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5);

                            Wait = Asked < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : Asked > TimeSpan.FromMinutes(5) ? TimeSpan.FromMinutes(5) : Asked;
                        }
                        else if (Code < 500) Tries = 0; // it will not take this message however often it is sent

                        Failed = Code == 429 ? "Discord asked for fewer messages; some alerts were not sent." : $"Discord did not take the last alert (error {Code}).";
                    }
                    catch (OperationCanceledException) when (!Stopping.IsCancellationRequested) { Failed = "Discord did not answer in time."; }
                    catch (HttpRequestException) { Failed = "Discord could not be reached."; }
                }

                if (Attempt >= Tries) break;

                await Task.Delay(Wait, Stopping.Token);

                lock (Sync)
                    if (Target != To) return Failed; // removed or replaced meanwhile: a picture must not go there any more, nor be kept for it
            }

            Program.Logger.Warn($"Discord alert: {Failed}");

            return Failed;
        }

        // The address stays saved (Settings says what is wrong), but nothing more is collected for it until it is set again
        private static void Forget(Uri Old)
        {
            lock (Sync)
            {
                if (Target != Old) return;

                Gone = true;

                Waiting.Clear();
                Dropped = 0;
                OnCrash = OnDisconnect = OnClosed = OnSignedOut = false;
            }

            PcWatch.Apply(); // the server must not keep posting to a webhook that is gone
            ClientMonitor.LoadSetting();
        }

        /// <summary>The manager is closing: what has not been sent is dropped.</summary>
        public static void Stop() => Stopping.Cancel();

        private static void RaiseStatus()
        {
            try { StatusChanged?.Invoke(); } catch (Exception x) { Program.Logger.Error($"Alert status handler failed: {x.Message}"); }
        }

        #endregion
    }

    /// <summary>
    /// Tells from a client's log whether it lost its game: it was kicked, lost its connection, was idle too long or its
    /// server closed. Roblox no longer writes a reason, so this goes by order: a disconnect that is followed neither by a
    /// new join (a teleport: at most 2 seconds in 50 seen) nor by Roblox leaving or closing on purpose.
    /// Used for the Discord alert and the Watcher's "There is no connection to the server". Used by one reader at a time.
    /// </summary>
    internal sealed class LostGameDetector
    {
        /// <summary>Longer than any teleport takes.</summary>
        public static readonly TimeSpan RejoinWithin = TimeSpan.FromSeconds(30);

        private DateTime? LostAt; // UTC
        private bool InGame, Leaving, DataClosed, Told;

        /// <summary>Since when (UTC) the client has been without its game, or null while it has one, is not in one yet, or left on purpose. A teleport shows here for its first seconds.</summary>
        public DateTime? LostSince => LostAt;

        public void Read(string Line, DateTime Now)
        {
            // Only Roblox's own lines: what a game prints comes after another tag ([FLog::Output])
            int Tag = Line.IndexOf('[');

            if (Tag < 0) return;

            ReadOnlySpan<char> Text = Line.AsSpan(Tag);

            if (Text.StartsWith("[FLog::Output] ! Joining game")) { InGame = true; Leaving = DataClosed = Told = false; LostAt = null; }
            else if (Text.StartsWith("[FLog::SingleSurfaceApp] leaveUGCGame") || Text.StartsWith("[FLog::SingleSurfaceApp] shutDown") || Text.StartsWith("[FLog::SingleSurfaceApp] returnToLuaApp")) { Leaving = true; LostAt = null; }
            else if (!InGame || Leaving) return;
            else if (Text.StartsWith("[DFLog::NetworkClient] Client:Disconnect") || Text.StartsWith("[FLog::Network] Sending disconnect with reason")) LostAt ??= Now;
            else if (Text.StartsWith("[FLog::Network] Time to disconnect replication data")) { LostAt ??= Now; DataClosed = true; }
            else if (Text.StartsWith("[FLog::Network] NetworkClient:Remove") && !DataClosed && !Told) LostAt = null; // the end of a teleport: the old server's connection, closed after the new one was joined
        }

        /// <summary>Forgets the game it was in; the next join starts over.</summary>
        public void Reset() { InGame = Leaving = DataClosed = Told = false; LostAt = null; }

        /// <summary>True once, when the client has been without a game for longer than any teleport takes.</summary>
        public bool TakeLost(DateTime Now)
        {
            if (Told || !(LostAt is DateTime Since) || Now - Since < RejoinWithin) return false;

            return Told = true; // once; the next join starts over
        }
    }
}
