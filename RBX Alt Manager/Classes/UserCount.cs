using System;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Counts this running copy in the anonymous total of people using the app.
    ///
    /// Every 10 to 14 minutes it tells our server two things and nothing else: a random id made on this PC for this
    /// purpose only, and the app's version. Nothing about the PC, Windows, Roblox or any account is sent, the request
    /// carries no cookies, and the answer is never read. The server keeps only a keyed hash of the id.
    /// Turning the setting off stops it at once and forgets the id, so turning it on again counts as someone new.
    /// </summary>
    internal static class UserCount
    {
        public const string SettingKey = "CountMeAsUser";
        public const string IdKey = "UserCountId";

        /// <summary>Our server. Empty means the feature is absent.</summary>
        internal const string Server = "https://flams-cloud.flams-cloud.workers.dev";

        private const int IdBytes = 16;
        internal static TimeSpan Patience = TimeSpan.FromSeconds(15); // the tests shorten it

        // Its own client, made at the first ping: the shared one follows a reply that points somewhere else, and would send
        // the id there too. This one goes to our server and nowhere else. No connection is kept open between pings: it is closed two seconds after one.
        private static readonly Lazy<HttpClient> Client = new Lazy<HttpClient>(() =>
        {
            var Own = new HttpClient(new SocketsHttpHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(15),
                PooledConnectionIdleTimeout = TimeSpan.FromSeconds(2) // the next ping is ten minutes away. Not zero: that leaves the socket open until the garbage collector finds it
            });

            Own.DefaultRequestHeaders.UserAgent.ParseAdd(Http.UserAgent);

            return Own;
        });

        /// <summary>The tests answer in the server's place.</summary>
        internal static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Send =
            (Request, Token) => Client.Value.SendAsync(Request, HttpCompletionOption.ResponseHeadersRead, Token);

        /// <summary>How long to wait before ping number N (0 is the first). The tests shorten it.</summary>
        internal static Func<int, TimeSpan> Wait = N =>
            N == 0 ? TimeSpan.FromSeconds(RandomNumberGenerator.GetInt32(45, 120))    // never on the start-up path
                   : TimeSpan.FromSeconds(RandomNumberGenerator.GetInt32(600, 840));  // the server counts a copy as online for 20 minutes

        private static readonly object Sync = new object();
        private static volatile string Id; // null while off
        private static CancellationTokenSource Running;

        /// <summary>Only builds that came from a release count: a build from source would be counted as a user of a version nobody has.</summary>
        internal static bool Available { get; set; } = Server.Length > 0 && Updater.IsReleaseBuild && !Updater.IsTestBuild;

        /// <summary>Reads the setting and starts or stops counting. Call it on the thread that owns the settings, before they are saved.</summary>
        public static void Start()
        {
            var General = AccountManager.General;
            bool Wanted = General != null && string.Equals(General.Get(SettingKey), "true", StringComparison.OrdinalIgnoreCase); // a hand-edited value that is not "true" means off
            bool On = Available && Wanted;

            lock (Sync)
            {
                Running?.Cancel();
                Running = null;
                Id = null;

                if (!On)
                {
                    // Forgotten only when the user said no. A build that does not count keeps it, so going back to a release is not someone new.
                    if (!Wanted) General?.RemoveProperty(IdKey);
                    return;
                }

                string Saved = General.Get(IdKey);

                if (!IsId(Saved))
                {
                    Saved = Convert.ToHexString(RandomNumberGenerator.GetBytes(IdBytes)).ToLowerInvariant();
                    General.Set(IdKey, Saved, "A random number that lets this copy be counted once in the anonymous user total. It says nothing about you");
                }

                Id = Saved;
                Running = new CancellationTokenSource();

                CancellationToken Token = Running.Token;

                _ = Task.Run(() => Loop(Token));
            }
        }

        /// <summary>The switch in Settings was changed (already stored). Saves again because the id was made or forgotten.</summary>
        public static void SettingChanged()
        {
            Start();
            AccountManager.SaveSettings();
        }

        internal static bool IsId(string Text)
        {
            if (Text == null || Text.Length != IdBytes * 2) return false;

            foreach (char C in Text)
                if (!((C >= '0' && C <= '9') || (C >= 'a' && C <= 'f'))) return false;

            return true;
        }

        /// <summary>The version as the server accepts it: up to 16 letters, digits, dots and dashes.</summary>
        internal static string VersionText => Updater.Display(Updater.CurrentVersion);

        private static async Task Loop(CancellationToken Token)
        {
            try
            {
                for (int N = 0; ; N = N == int.MaxValue ? 1 : N + 1)
                {
                    await Task.Delay(Wait(N), Token).ConfigureAwait(false);
                    await PingOnce(Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception x) { Program.Logger?.Debug($"User count stopped: {x.Message}"); }
        }

        /// <summary>One ping. A failure is dropped: the next one comes by itself, and nothing here is worth a retry or a message.</summary>
        internal static async Task PingOnce(CancellationToken Token)
        {
            string Mine = Id;

            if (Mine == null) return;

            try
            {
                using var Limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
                Limit.CancelAfter(Patience);

                // StringContent, so the length is sent: the server refuses a body without one.
                using var Request = new HttpRequestMessage(HttpMethod.Post, Server + "/v1/ping")
                {
                    Content = new StringContent("{\"id\":\"" + Mine + "\",\"v\":\"" + VersionText + "\"}", Encoding.UTF8, "application/json")
                };

                using HttpResponseMessage Response = await Send(Request, Limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (Token.IsCancellationRequested) { throw; }
            catch (Exception x) when (x is HttpRequestException || x is OperationCanceledException || x is System.IO.IOException) { }
        }
    }
}
