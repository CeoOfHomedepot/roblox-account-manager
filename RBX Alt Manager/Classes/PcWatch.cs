using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.UI;
using System;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Tells your Discord channel when this PC stops responding: turned off, frozen, crashed or without internet.
    ///
    /// A PC that is gone cannot say so itself, so our server does. While this is on, the app keeps one connection to the
    /// server open and says "ping" on it every half minute. When the pings stop without a goodbye, the server posts to the
    /// Discord webhook that is set for the other alerts. For that the server has to hold the webhook's address and this PC's
    /// name; nothing else is sent, and never anything about an account. Turning it off erases both from the server.
    ///
    /// The server knows this PC as a "device": an id and a secret made by the server the first time, saved here encrypted
    /// for this Windows account. The secret only ever goes to the server, in the Authorization header.
    /// </summary>
    internal static class PcWatch
    {
        public const string SettingKey = "OnPcOffline", MinutesKey = "PcOfflineMinutes", DeviceKey = "WatchDevice";
        public const int DefaultMinutes = 3, LeastMinutes = 2, MostMinutes = 60;

        /// <summary>Our server. The tests put their own in its place.</summary>
        internal static string Server = "https://flams-cloud.flams-cloud.workers.dev";

        // The tests shorten these.
        internal static TimeSpan Patience = TimeSpan.FromSeconds(15), PingEvery = TimeSpan.FromSeconds(30), FirstRetry = TimeSpan.FromSeconds(5), LongestRetry = TimeSpan.FromMinutes(5),
            WhenRefused = TimeSpan.FromHours(1), WhenTakenOver = TimeSpan.FromMinutes(5), NewDeviceEvery = TimeSpan.FromHours(1), Goodbye = TimeSpan.FromSeconds(2), Settle = TimeSpan.FromSeconds(1);

        private const int MaxReply = 16 * 1024, MaxName = 40;
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Watch device"); // so another saved secret can't be put in its place
        // \z and not $: $ also matches before a line break at the end, and a secret with one can not go in a header
        private static readonly Regex DeviceId = new Regex(@"^[0-9a-f]{48}\z", RegexOptions.CultureInvariant), DeviceSecret = new Regex(@"^d_[0-9a-f]{64}\z", RegexOptions.CultureInvariant);

        /// <summary>What the server should hold. Compared as a whole to see whether it has to be sent again.</summary>
        // Neither says what it holds when written out: a record would otherwise put the webhook or the secret in any text made from it
        private sealed record Wanted(string Webhook, int Seconds, string Name) { public override string ToString() => Name; }
        private sealed record Device(string Id, string Secret) { public override string ToString() => Id; }

        private sealed class Refused : Exception
        {
            public readonly int Code; // an HTTP status, or a WebSocket close code (4000 and up)
            public Refused(int Code) : base("refused " + Code) => this.Code = Code;
        }

        /// <summary>What the loop is acting on. A session that takes in a change itself keeps it up, so the loop never waits on a change that was already seen.</summary>
        private sealed class Turn { public Wanted Now; public Task Change; }

        private static readonly object Sync = new object();
        private static TaskCompletionSource Signal = NewSignal(); // finished when Want changes, then replaced; under Sync
        private static readonly CancellationTokenSource Closing = new CancellationTokenSource(); // lives as long as the app
        private static Wanted Want;      // null while off
        private static Device Known;     // null until read or made; under Sync
        private static bool KnownRead;
        private static Task Running;
        private static string State = Off;
        private static volatile bool UiAnswered; // the interface ran what was posted to it at the last ping
        private static volatile bool PcLeaving;  // Windows is shutting down, restarting or signing out
        private static DateTime MadeAt = DateTime.MinValue;

        private static TaskCompletionSource NewSignal() => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        private const string Off = "Off.", Connecting = "Connecting...", Watching = "On. Your channel is told when this PC stops responding.";

        /// <summary>Raised from any thread when <see cref="Status"/> may have changed.</summary>
        public static event Action StatusChanged;

        public static string Status { get { lock (Sync) return State; } }

        /// <summary>One way out of its own: no cookies, no redirects (an answer must never send the secret anywhere else).</summary>
        private static readonly Lazy<SocketsHttpHandler> Handler = new Lazy<SocketsHttpHandler>(() =>
            new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(15), PooledConnectionIdleTimeout = TimeSpan.FromSeconds(2) });

        /// <summary>For the requests: small answers only.</summary>
        private static readonly Lazy<HttpClient> Client = new Lazy<HttpClient>(() =>
        {
            var Shared = new HttpClient(Handler.Value, false) { MaxResponseContentBufferSize = MaxReply };

            Shared.DefaultRequestHeaders.UserAgent.ParseAdd(Http.UserAgent);

            return Shared;
        });

        #region Settings

        /// <summary>Reads the settings again and starts, changes or stops the watch. Called at start-up and whenever a setting or the webhook changes. Cheap when nothing changed.</summary>
        public static void Apply()
        {
            TaskCompletionSource Old;

            // Read under the lock: of two calls at the same moment (a switch in Settings, Discord saying the webhook is gone),
            // the one that read the older settings must not be the one whose answer stays
            lock (Sync)
            {
                SettingsGroup Saved = AccountManager.Alerts;
                Uri Webhook = ClientAlerts.Webhook;
                Wanted Now = null;

                if (Saved != null && Webhook != null && string.Equals(Saved.Get(SettingKey), "true", StringComparison.OrdinalIgnoreCase))
                    Now = new Wanted(Webhook.AbsoluteUri, Math.Clamp(Saved.Get(MinutesKey, DefaultMinutes), LeastMinutes, MostMinutes) * 60, PcName());

                // Off, but a device from an earlier run is still saved: the server could not be told then, so it still holds the webhook
                bool Leftover = Now == null && Running == null && Saved != null && Stored() != null;

                if (Equals(Now, Want) && !Leftover) return;

                Want = Now;
                Old = Signal;
                Signal = NewSignal();

                if ((Now != null || Leftover) && Running == null) Running = Task.Run(Loop);
            }

            Old.TrySetResult();
        }

        /// <summary>This PC's name as Discord should show it: letters, digits, spaces and a few signs, so it can't format, mention or link.</summary>
        internal static string PcName()
        {
            var Clean = new StringBuilder(MaxName);

            foreach (char C in Environment.MachineName)
                if (Clean.Length < MaxName && (char.IsAsciiLetterOrDigit(C) || C == '-' || C == '_' || C == ' ')) Clean.Append(C);

            return Clean.Length > 0 ? Clean.ToString() : "This PC";
        }

        private static Device ReadStored(string Stored)
        {
            if (string.IsNullOrEmpty(Stored)) return null;

            try
            {
                string[] Parts = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromHexString(Stored), Entropy, DataProtectionScope.CurrentUser)).Split(':');

                return Parts.Length == 2 && DeviceId.IsMatch(Parts[0]) && DeviceSecret.IsMatch(Parts[1]) ? new Device(Parts[0], Parts[1]) : null;
            }
            catch (Exception x) when (x is FormatException || x is CryptographicException) { return null; } // another PC or Windows account, or edited by hand
        }

        /// <summary>Saves the device (or forgets it, with null) on the thread that owns the settings.</summary>
        private static void Store(Device Mine)
        {
            string Text = Mine == null ? null : Convert.ToHexString(ProtectedData.Protect(Encoding.UTF8.GetBytes(Mine.Id + ":" + Mine.Secret), Entropy, DataProtectionScope.CurrentUser));

            lock (Sync) { Known = Mine; KnownRead = true; }

            void Save()
            {
                if (AccountManager.Alerts == null) return;

                AccountManager.Alerts.Set(DeviceKey, Text);
                AccountManager.SaveSettings();
            }

            if (Ui.Dispatcher == null) Save(); else Ui.Post(Save);
        }

        private static Device Stored()
        {
            lock (Sync)
            {
                if (!KnownRead) { Known = ReadStored(AccountManager.Alerts?.Get(DeviceKey)); KnownRead = true; }

                return Known;
            }
        }

        #endregion

        #region The loop

        private static void Say(string Text)
        {
            lock (Sync)
            {
                if (State == Text) return;

                State = Text;
            }

            try { StatusChanged?.Invoke(); }
            catch (Exception x) { Program.Logger?.Error($"A watch status listener failed: {x.GetType().Name}"); }
        }

        /// <summary>Lives from the first time the watch is wanted until the app closes. One at a time, so nothing here runs twice.</summary>
        private static async Task Loop()
        {
            CancellationToken Token = Closing.Token;
            TimeSpan Retry = FirstRetry;

            try
            {
                while (true)
                {
                    var Seen = new Turn();

                    lock (Sync) { Seen.Now = Want; Seen.Change = Signal.Task; } // taken together, so no change between the two can be missed

                    TimeSpan Wait;

                    if (Seen.Now == null)
                    {
                        bool Erased = await Leave(Token).ConfigureAwait(false);

                        Say(Off);

                        if (Erased)
                        {
                            await Seen.Change.WaitAsync(Token).ConfigureAwait(false);
                            Retry = FirstRetry;

                            continue;
                        }

                        Wait = Retry; // the server still holds the webhook: asked again until it is gone there
                    }
                    else try
                    {
                        Say(Connecting);
                        await Session(Seen, Token, () => Retry = FirstRetry).ConfigureAwait(false);

                        continue; // the settings changed
                    }
                    catch (Exception) when (Token.IsCancellationRequested) { throw new OperationCanceledException(Token); } // closing: whatever broke, it broke because of that
                    catch (Refused x) when (x.Code == 402 || x.Code == 4005)
                    {
                        Say("This needs a plan that is not active for this PC. Trying again in an hour.");
                        Wait = WhenRefused;
                    }
                    catch (Refused x) when (x.Code == 4001)
                    {
                        Say("Another copy of the app with these settings is doing the watching.");
                        Wait = WhenTakenOver;
                    }
                    catch (Refused x) when (x.Code == 401 || x.Code == 404 || x.Code == 4004 || x.Code == 4006)
                    {
                        // The server no longer knows this device or its secret. A new one is made, but not over and over.
                        Store(null);
                        Say("The server no longer knew this PC. Setting it up again...");
                        Wait = Retry;
                    }
                    catch (Refused x) when (x.Code == 400)
                    {
                        Say("The server did not accept the webhook. Set it again under Discord alerts.");
                        Wait = WhenRefused;
                    }
                    catch (Exception x) when (x is Refused || x is HttpRequestException || x is WebSocketException || x is OperationCanceledException || x is System.IO.IOException || x is JsonException || x is InvalidOperationException)
                    {
                        Say("Can't reach the server. Trying again by itself.");
                        Wait = Retry;
                    }
                    catch (Exception x)
                    {
                        // Nothing known. Whatever the server answered to cause it, it must not end the watch for good.
                        Program.Logger?.Error($"The PC watch failed: {x.GetType().Name}");
                        Say("Can't reach the server. Trying again by itself.");
                        Wait = Retry;
                    }

                    // Longer by chance, so many PCs that lost the server together do not come back together. A try again by up to as
                    // long again (a server that restarts drops thousands of PCs in the same second), but never by more than a quarter
                    // of the longest wait, so a PC is not away much longer for it; a set wait by up to a quarter.
                    double Spread = Wait == Retry ? Math.Min(Wait.TotalMilliseconds, LongestRetry.TotalMilliseconds / 4) : Wait.TotalMilliseconds / 4;

                    if (Wait == Retry) Retry = TimeSpan.FromTicks(Math.Min(LongestRetry.Ticks, Retry.Ticks * 2));

                    Wait += TimeSpan.FromMilliseconds(RandomNumberGenerator.GetInt32(0, (int)Math.Max(1, Spread)));

                    using var Waiting = CancellationTokenSource.CreateLinkedTokenSource(Token); // so the timer does not outlive a change that came sooner

                    await Task.WhenAny(Seen.Change, Task.Delay(Wait, Waiting.Token)).ConfigureAwait(false);
                    Waiting.Cancel();
                    Token.ThrowIfCancellationRequested();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception x) { Program.Logger?.Error($"The PC watch stopped: {x.GetType().Name}"); Say("Stopped by an error. Restart the app to turn it on again."); }
        }

        /// <summary>
        /// Connected and watched until the settings change (returns) or something goes wrong (throws).
        /// Held is called once the connection has lasted a whole ping: only then may the next try start at the shortest wait again.
        /// A server that takes the connection and drops it at once is asked more and more slowly that way, not every few seconds for good.
        /// </summary>
        private static async Task Session(Turn Seen, CancellationToken Token, Action Held)
        {
            Device Mine = Stored() ?? await Create(Seen.Change, Token).ConfigureAwait(false);

            if (Mine == null) return; // the settings changed while a new device had to wait: the caller looks at them first

            await Call(HttpMethod.Put, Mine, "/alerts", JsonConvert.SerializeObject(new { discord_webhook = Seen.Now.Webhook, offline_after_secs = Seen.Now.Seconds, name = Seen.Now.Name }), Token).ConfigureAwait(false);

            using var Socket = new ClientWebSocket();

            Socket.Options.SetRequestHeader("Authorization", "Bearer " + Mine.Secret);
            Socket.Options.SetRequestHeader("User-Agent", Http.UserAgent);
            Socket.Options.KeepAliveInterval = TimeSpan.Zero; // our own "ping" is the heartbeat the server measures
            Socket.Options.CollectHttpResponseDetails = true;

            var Address = new UriBuilder(Server + "/v1/devices/" + Mine.Id + "/ws");
            Address.Scheme = Address.Scheme == Uri.UriSchemeHttps ? "wss" : "ws";

            using (var Limit = CancellationTokenSource.CreateLinkedTokenSource(Token))
            {
                Limit.CancelAfter(Patience);

                // Through our own handler: left to itself the socket follows a redirect, to wherever the answer says
                using var Through = new HttpMessageInvoker(Handler.Value, false);

                try { await Socket.ConnectAsync(Address.Uri, Through, Limit.Token).ConfigureAwait(false); }
                catch (WebSocketException) when ((int)Socket.HttpStatusCode >= 400) { throw new Refused((int)Socket.HttpStatusCode); }
            }

            bool Frozen = false, Polite = false, UiAsked = false, Lasted = false;
            Task<WebSocketReceiveResult> Reading = null;

            try
            {
                await SendText(Socket, "ping", Token).ConfigureAwait(false);
                Say(Watching);

                long LastPong = Environment.TickCount64, LastTick = LastPong;
                var Buffer = new byte[1024];
                // Not with the token: a cancelled read tears the connection down, and then there is no saying goodbye on it.
                // It ends when the connection does, at the latest when the socket is disposed below.
                Reading = Socket.ReceiveAsync(new ArraySegment<byte>(Buffer), CancellationToken.None);
                Task Tick = Task.Delay(PingEvery, Token);
                bool Whole = true; // the message being read started in this buffer

                while (true)
                {
                    Task Done = await Task.WhenAny(Reading, Seen.Change, Tick).ConfigureAwait(false);

                    if (Done == Seen.Change)
                    {
                        Wanted Newer;

                        lock (Sync) { Newer = Want; Seen.Change = Signal.Task; }

                        if (Newer == null) return; // turned off: the caller erases the device, which also ends this connection without an alert

                        if (Equals(Newer, Seen.Now)) continue;

                        // A number held down or turned with the wheel changes many times a second: the server is told once, where it came to rest
                        await Task.Delay(Settle, Token).ConfigureAwait(false);

                        lock (Sync) { Newer = Want; Seen.Change = Signal.Task; }

                        if (Newer == null) return;

                        if (!Equals(Newer, Seen.Now))
                        {
                            await Call(HttpMethod.Put, Mine, "/alerts", JsonConvert.SerializeObject(new { discord_webhook = Newer.Webhook, offline_after_secs = Newer.Seconds, name = Newer.Name }), Token).ConfigureAwait(false);
                            Seen.Now = Newer;
                        }
                    }
                    else if (Done == Tick)
                    {
                        long At = Environment.TickCount64;

                        if (At - LastPong > PingEvery.TotalMilliseconds * 2.5) throw new WebSocketException("no answer"); // the line is dead: start over

                        if (!Lasted) { Lasted = true; Held(); }

                        // The interface did not run in a whole ping what was posted to it, although this loop ran on time (so the PC was not asleep)
                        bool Stuck = UiAsked && !UiAnswered && At - LastTick < PingEvery.TotalMilliseconds * 2;

                        if (Stuck != Frozen)
                        {
                            await SendText(Socket, Stuck ? "{\"t\":\"st\",\"s\":\"frozen\"}" : "{\"t\":\"st\",\"s\":\"ok\"}", Token).ConfigureAwait(false);
                            Frozen = Stuck;
                        }

                        LastTick = At;

                        System.Windows.Threading.Dispatcher Interface = Ui.Dispatcher;

                        UiAsked = Interface != null && !Interface.HasShutdownStarted;

                        if (UiAsked && !Stuck) { UiAnswered = false; Interface.BeginInvoke(() => UiAnswered = true); } // while stuck the earlier one is still waiting there

                        await SendText(Socket, "ping", Token).ConfigureAwait(false);
                        Tick = Task.Delay(PingEvery, Token);
                    }
                    else
                    {
                        WebSocketReceiveResult Got = await Reading.ConfigureAwait(false);

                        if (Got.MessageType == WebSocketMessageType.Close)
                        {
                            Polite = true;
                            throw new Refused((int)(Got.CloseStatus ?? WebSocketCloseStatus.Empty));
                        }

                        // Only "pong" matters here. Anything longer is another notice, read and dropped piece by piece.
                        if (Whole && Got.EndOfMessage && Got.Count == 4 && Buffer[0] == 'p' && Buffer[1] == 'o' && Buffer[2] == 'n' && Buffer[3] == 'g') LastPong = Environment.TickCount64;

                        Whole = Got.EndOfMessage;
                        Reading = Socket.ReceiveAsync(new ArraySegment<byte>(Buffer), CancellationToken.None);
                    }
                }
            }
            finally
            {
                // The app is closing, or the watch is moving on: say goodbye so the server does not take silence for trouble.
                // Not after the server closed the line itself, and never for longer than a moment.
                if (!Polite && Socket.State == WebSocketState.Open)
                {
                    using var Brief = new CancellationTokenSource(Goodbye);

                    try
                    {
                        // Closed by Windows on its way out, the PC really is going away: no goodbye then, so the server tells
                        if (Token.IsCancellationRequested && !PcLeaving) await SendText(Socket, "{\"t\":\"bye\"}", Brief.Token).ConfigureAwait(false);

                        await Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, Brief.Token).ConfigureAwait(false);
                    }
                    catch (Exception x) when (x is WebSocketException || x is OperationCanceledException || x is System.IO.IOException || x is ObjectDisposedException || x is InvalidOperationException) { }
                }

                _ = Reading?.ContinueWith(Left => Left.Exception, TaskContinuationOptions.OnlyOnFaulted); // the read that was still waiting ends with the socket; nobody else looks at it
            }
        }

        private static Task SendText(ClientWebSocket Socket, string Text, CancellationToken Token) =>
            Socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(Text)), WebSocketMessageType.Text, true, Token);

        /// <summary>
        /// Asks the server for a new device. At most one an hour: a server that keeps forgetting must not be flooded with new ones.
        /// Null when the settings changed during that wait (nothing was asked then).
        /// </summary>
        private static async Task<Device> Create(Task Change, CancellationToken Token)
        {
            TimeSpan Since = DateTime.UtcNow - MadeAt;

            if (Since < NewDeviceEvery && Since >= TimeSpan.Zero)
            {
                Say("Waiting a while before setting this PC up on the server again.");

                using var Waiting = CancellationTokenSource.CreateLinkedTokenSource(Token); // so the timer does not outlive a change that came sooner

                // Turned off meanwhile? Then no device may be made, and no webhook sent, an hour after that
                bool Changed = await Task.WhenAny(Change, Task.Delay(NewDeviceEvery - Since, Waiting.Token)).ConfigureAwait(false) == Change;

                Waiting.Cancel();
                Token.ThrowIfCancellationRequested();

                if (Changed) return null;

                Say(Connecting);
            }

            string Answer = await Call(HttpMethod.Post, null, null, null, Token).ConfigureAwait(false);

            // Only now: a try that never got an answer, or got a refusal, made nothing, and must not hold up the next one for an hour
            MadeAt = DateTime.UtcNow;

            JObject Reply = JObject.Parse(Answer);
            string Id = Reply["device_id"] is JValue { Type: JTokenType.String } A ? (string)A : null, Secret = Reply["device_secret"] is JValue { Type: JTokenType.String } B ? (string)B : null; // a list or an object there can not be read as text

            if (Id == null || Secret == null || !DeviceId.IsMatch(Id) || !DeviceSecret.IsMatch(Secret)) throw new JsonException("not a device");

            var Mine = new Device(Id, Secret);

            Store(Mine);

            return Mine;
        }

        /// <summary>The watch was turned off: the device, with the webhook the server holds for it, is erased there and forgotten here. False when the server could not be told.</summary>
        private static async Task<bool> Leave(CancellationToken Token)
        {
            Device Mine = Stored();

            if (Mine == null) return true;

            try { await Call(HttpMethod.Delete, Mine, string.Empty, null, Token).ConfigureAwait(false); }
            catch (Refused x) when (x.Code == 401 || x.Code == 404) { } // already gone
            catch (Exception x) when (x is Refused || x is HttpRequestException || x is System.IO.IOException || (x is OperationCanceledException && !Token.IsCancellationRequested))
            {
                // Not reachable now. It stays saved and the caller asks again, also after a restart (see Apply);
                // until then the server would report this PC as gone once, which is true enough for a PC it can't reach.
                return false;
            }

            Store(null);
            MadeAt = DateTime.MinValue; // erased because it was turned off, not forgotten by the server: turning it on again need not wait

            return true;
        }

        /// <summary>One request to the server. Returns the answer's text (at most a few KB); throws <see cref="Refused"/> for any answer that is not a success.</summary>
        private static async Task<string> Call(HttpMethod Method, Device Mine, string Path, string Body, CancellationToken Token)
        {
            using var Limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
            Limit.CancelAfter(Patience);

            using var Request = new HttpRequestMessage(Method, Server + "/v1/devices" + (Mine == null ? string.Empty : "/" + Mine.Id + Path));

            if (Mine != null) Request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Mine.Secret);
            if (Body != null) Request.Content = new StringContent(Body, Encoding.UTF8, "application/json"); // StringContent, so the length is sent: the server refuses a body without one

            using HttpResponseMessage Response = await Client.Value.SendAsync(Request, HttpCompletionOption.ResponseContentRead, Limit.Token).ConfigureAwait(false);

            if (!Response.IsSuccessStatusCode) throw new Refused((int)Response.StatusCode);

            return await Response.Content.ReadAsStringAsync(Limit.Token).ConfigureAwait(false);
        }

        /// <summary>Sends a test alert through the server. Null when Discord took it, otherwise what went wrong.</summary>
        public static async Task<string> Test()
        {
            Device Mine = Stored();

            if (Mine == null || Status != Watching) return "Not connected to the server yet. Try again in a moment.";

            try
            {
                await Call(HttpMethod.Post, Mine, "/alerts/test", null, Closing.Token).ConfigureAwait(false);

                return null;
            }
            catch (Refused x) when (x.Code == 429) { return "Too many tests. Wait a minute and try again."; }
            catch (Refused x) when (x.Code == 502) { return "The server could not post to your webhook. Set it again under Discord alerts."; }
            catch (Exception x) when (x is Refused || x is HttpRequestException || x is OperationCanceledException || x is System.IO.IOException) { return "The server could not be reached."; }
        }

        /// <summary>
        /// Windows is shutting down, restarting or signing out, and closes the app on the way. That is the PC going away,
        /// which is what this watch is for: the goodbye is left out, and the server reports it like any other silence.
        /// </summary>
        public static void WindowsEnding() => PcLeaving = true;

        /// <summary>The app is closing: says goodbye, so closing it is not reported as the PC going away. Waits a moment for that, never long.</summary>
        public static void Stop()
        {
            Task Was;

            lock (Sync) Was = Running;

            // Both inside: whatever goes wrong here, the rest of closing (saving the settings) must still happen
            try
            {
                Closing.Cancel();
                Was?.Wait(Goodbye + TimeSpan.FromSeconds(1));
            }
            catch (AggregateException) { }
        }

        #endregion
    }
}
