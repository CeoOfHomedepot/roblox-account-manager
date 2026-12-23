using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using RestSharp;
using RestSharp.Interceptors;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Keeps each account's .ROBLOSECURITY cookie current.
    ///
    /// Since 2026 Roblox renews sign-in cookies: now and then (hours to days apart) a reply to an ordinary request
    /// carries "Set-Cookie: .ROBLOSECURITY=..." with a new value, and Roblox asks tools to replace the saved cookie with
    /// it. Some requests never get the new value (a known Roblox problem), so Roblox also offers a refresh call
    /// (POST auth.roblox.com/v1/session/refresh) that hands one out on request. Roblox began rejecting cookies in the
    /// old formats (the warning text followed by only hex digits) in May 2026, the oldest first.
    ///
    /// Every RestClient the app talks to Roblox with is made with <see cref="Options"/>. Its interceptor notes the
    /// cookie each request is sent with and, once the reply is in, looks at the request's cookie jar: RestSharp puts
    /// every cookie Roblox sets there, also on a redirect it followed. A new value goes to the account that has the
    /// cookie the request was sent with, and the accounts are saved. Nothing is ever logged about a cookie's value.
    /// </summary>
    public static class CookieRotation
    {
        private const string CookieName = ".ROBLOSECURITY";

        // Roblox's description of the outdated formats: the warning text, optionally "GgIQAQ.", then only hex digits
        private static readonly Regex Outdated = new Regex(@"^_\|WARNING:-DO-NOT-SHARE-THIS\.--Sharing-this-will-allow-someone-to-log-in-as-you-and-to-steal-your-ROBUX-and-items\.\|_(GgIQAQ\.)?[0-9A-F]+\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>The accounts a new cookie may belong to, also those just removed that an undo may put back. Tests replace it.</summary>
        internal static Func<IEnumerable<Account>> Accounts = AccountManager.AccountsAndRemoved;

        /// <summary>Saves the accounts after a cookie changed. Tests replace it.</summary>
        internal static Action Save = () => AccountManager.SaveAccounts(true); // true: also in the app's first two seconds, when an ordinary save is skipped

        /// <summary>Whether a refresh pass may go on (Settings > "Refresh cookies automatically"). Tests replace it.</summary>
        internal static Func<bool> RefreshOn = () => AccountManager.General?.Get<bool>("AutoCookieRefresh") ?? true;

        /// <summary>Whether an account is still in the manager. Tests replace it.</summary>
        internal static Func<Account, bool> Listed = AccountManager.IsListed;

        private static readonly Interceptor Watcher = new RenewalInterceptor();

        // For each request with a sign-in cookie: the cookie it is sent with and every .ROBLOSECURITY already in its jar,
        // noted before it goes out. Only a value that is new afterwards is a renewal: a request sent again (retries) can
        // hold the cookie it was renewed from next to the new one.
        private sealed class Noted { public string Sent; public string[] Known; }

        private static readonly ConditionalWeakTable<RestRequest, Noted> SentWith = new ConditionalWeakTable<RestRequest, Noted>();

        private static long LastSettle;

        // Refreshes and browser checks still going; the app waits a few seconds for them when it closes (see Finish)
        private static int Working;

        /// <summary>
        /// Options for a RestClient that talks to Roblox: the same as a plain base URL, plus the cookie renewal watcher
        /// when the address is https on a Roblox site (RestSharp doesn't follow a redirect from https to http, so every
        /// cookie such a client's jar gets came over https).
        /// </summary>
        public static RestClientOptions Options(string BaseUrl)
        {
            RestClientOptions Made = new RestClientOptions(BaseUrl);

            if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out Uri Base) && Base.Scheme == Uri.UriSchemeHttps && IsRobloxHost(Base.Host)) Made.Interceptors.Add(Watcher);

            return Made;
        }

        /// <summary>A RestClient for Roblox that saves renewed cookies.</summary>
        public static RestClient Client(string BaseUrl) => new RestClient(Options(BaseUrl));

        /// <summary>True for a cookie in one of the formats Roblox no longer accepts (it has to be refreshed or signed in again).</summary>
        public static bool IsOutdated(string Cookie) => !string.IsNullOrEmpty(Cookie) && Outdated.IsMatch(Cookie);

        private sealed class RenewalInterceptor : Interceptor
        {
            public override ValueTask BeforeRequest(RestRequest Request, CancellationToken Token)
            {
                try
                {
                    string Sent = CookieIn(Request, (string)null);

                    if (Sent == null) SentWith.Remove(Request); // no sign-in cookie: nothing to watch
                    else SentWith.AddOrUpdate(Request, new Noted { Sent = Sent, Known = ValuesIn(Request) }); // a request sent again is noted again

                    // Now and then: replies whose request was cancelled as they came in (RestSharp skips AfterRequest then)
                    long Now = Environment.TickCount64;

                    if (Now - Interlocked.Read(ref LastSettle) > 60000) { Interlocked.Exchange(ref LastSettle, Now); Settle(); }
                }
                catch (Exception x) { Program.Logger.Error($"Could not note a request's sign-in cookie: {x.GetType().Name}"); } // never the value

                return default;
            }

            public override ValueTask AfterRequest(RestResponse Response, CancellationToken Token)
            {
                try { Seen(Response); }
                catch (Exception x) { Program.Logger.Error($"Could not check a reply for a renewed sign-in cookie: {x.GetType().Name}"); } // never the value

                return default;
            }
        }

        /// <summary>Looks at one finished request. Internal for the tests.</summary>
        internal static void Seen(RestResponse Response)
        {
            RestRequest Request = Response?.Request;

            if (Request == null || !SentWith.TryGetValue(Request, out Noted Before)) return;

            SentWith.Remove(Request);

            // Not the final address: RestSharp reports the last redirect even when it did not follow it (to http, or
            // off Roblox), and a renewal on an earlier Roblox hop would be lost. The jar only holds cookies a Roblox
            // site set for Roblox over https (see Options), and CookieIn takes only those.
            string Renewed = CookieOtherThan(Request, Before.Known);

            if (Renewed != null) Accept(Before.Sent, Renewed, Response.ResponseUri?.Host ?? "Roblox");
        }

        /// <summary>
        /// Looks at the requests still noted: one cancelled just as its reply came in never reaches <see cref="Seen"/>,
        /// though Roblox's new cookie is in its jar. Requests still going are left as they are.
        /// </summary>
        internal static void Settle()
        {
            foreach (KeyValuePair<RestRequest, Noted> Each in SentWith)
            {
                string Renewed = CookieOtherThan(Each.Key, Each.Value.Known);

                if (Renewed == null) continue;

                SentWith.Remove(Each.Key);
                Accept(Each.Value.Sent, Renewed, "Roblox");
            }
        }

        /// <summary>For the app's exit: takes in what <see cref="Settle"/> finds and waits (at most <paramref name="Longest"/>) for refreshes and browser checks still going.</summary>
        public static void Finish(TimeSpan Longest)
        {
            try { Settle(); } catch (Exception x) { Program.Logger.Error($"Could not check the last replies for renewed sign-in cookies: {x.GetType().Name}"); }

            DateTime Until = DateTime.Now + Longest;

            while (Volatile.Read(ref Working) > 0 && DateTime.Now < Until) Thread.Sleep(100);
        }

        /// <summary>Runs work that may renew a cookie off the interface thread, counted so the app's exit waits for it.</summary>
        public static Task Background(Action Work)
        {
            Interlocked.Increment(ref Working);

            return Task.Run(() =>
            {
                try { Work(); }
                finally { Interlocked.Decrement(ref Working); }
            });
        }

        private static string[] ValuesIn(RestRequest Request)
        {
            CookieContainer Jar = Request?.CookieContainer;

            if (Jar == null || Jar.Count == 0) return Array.Empty<string>();

            return Jar.GetAllCookies().Where(Each => Each.Name == CookieName).Select(Each => Each.Value).ToArray();
        }

        /// <summary>
        /// The .ROBLOSECURITY in a request's cookie jar. With <paramref name="Other"/> null: the one it is sent with.
        /// Otherwise the newest one set for a Roblox site that differs from <paramref name="Other"/>, or null. The jar
        /// drops expired cookies and ones a site may not set, such as another site's.
        /// </summary>
        internal static string CookieIn(RestRequest Request, string Other) => CookieOtherThan(Request, Other == null ? null : new[] { Other });

        /// <summary>The newest .ROBLOSECURITY for a Roblox site in a request's jar that isn't one of <paramref name="Others"/> (with null: any).</summary>
        private static string CookieOtherThan(RestRequest Request, string[] Others)
        {
            CookieContainer Jar = Request?.CookieContainer;

            if (Jar == null || Jar.Count == 0) return null;

            Cookie Newest = null;

            foreach (Cookie Each in Jar.GetAllCookies())
            {
                if (Each.Name != CookieName || Each.Expired || string.IsNullOrEmpty(Each.Value) || Each.Value.Length > 4096 || !IsRobloxHost(Each.Domain.TrimStart('.'))) continue;
                if (Others != null && Array.IndexOf(Others, Each.Value) >= 0) continue;

                if (Newest == null || Each.TimeStamp >= Newest.TimeStamp) Newest = Each;
            }

            return Newest?.Value;
        }

        private static bool IsRobloxHost(string Host) =>
            Host.Equals("roblox.com", StringComparison.OrdinalIgnoreCase) || Host.EndsWith(".roblox.com", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Gives the accounts that have the cookie <paramref name="Sent"/> the renewed one. Nothing happens when no account
        /// has it any more (another reply renewed it first, or the account was signed in again): the newer value stays.
        /// </summary>
        internal static bool Accept(string Sent, string Renewed, string From)
        {
            List<Account> Renewing = new List<Account>();

            // Usually one account; a copy of the same account (same cookie) is renewed with it
            foreach (Account Owner in Accounts().Where(Each => Each != null && Each.SecurityToken == Sent))
                lock (Owner)
                {
                    if (Owner.SecurityToken != Sent) continue; // changed in the meantime

                    Owner.SecurityToken = Renewed;
                    Owner.CSRFToken = null; // tied to the old session; asked for again when needed
                    Renewing.Add(Owner);
                }

            if (Renewing.Count == 0) return false;

            string Names = string.Join(", ", Renewing.Select(Each => Each.Username));

            Program.Logger.Info($"Roblox renewed {Names}'s sign-in cookie (in a reply from {From}); the new one is saved");

            try { Save(); } catch (Exception x) { Program.Logger.Error($"Could not save {Names}'s renewed sign-in cookie: {x.GetType().Name}"); }

            return true;
        }

        /// <summary>
        /// For a request sent with a cookie that no account has yet (adding or importing an account): the cookie
        /// Roblox renewed it to while the request ran, or the one it was sent with.
        /// </summary>
        public static string Newest(RestRequest Request, string Sent) => CookieIn(Request, Sent) ?? Sent;

        /// <summary>
        /// A browser window opened for the account (Open Browser) ended with a different cookie than it was opened with:
        /// Roblox's website renewed it there. The new one is kept only if it still signs in as this account (the user
        /// may have signed in to another account in that window), and only if the saved cookie is still the one the
        /// window was opened with. Blocking; call it off the interface thread.
        /// </summary>
        public static bool AcceptFromBrowser(Account Owner, string Original, string Renewed)
        {
            if (Owner == null || Owner.UserID <= 0 || string.IsNullOrEmpty(Original) || string.IsNullOrEmpty(Renewed) || Renewed == Original || Owner.SecurityToken != Original) return false;

            RestRequest Check = new RestRequest("v1/users/authenticated").AddCookie(CookieName, Renewed, "/", ".roblox.com");
            RestResponse Me = AccountManager.UsersClient.Execute(Check);

            if (Me.StatusCode != HttpStatusCode.OK || !Utilities.TryParseJson(Me.Content, out Newtonsoft.Json.Linq.JObject Data) || Data?["id"] == null) return false;
            if (Data["id"].ToObject<long>() != Owner.UserID) { Program.Logger.Info($"{Owner.Username}'s browser window ended signed in as another account; its cookie was not kept"); return false; }

            // The check's own reply may have renewed it once more: keep the newest
            return Accept(Original, Newest(Check, Renewed), "a browser window");
        }

        public enum RefreshResult { Renewed, Unchanged, SignedOut, NotOffered, Failed }

        /// <summary>
        /// Asks Roblox for a fresh cookie for the account (POST auth.roblox.com/v1/session/refresh). The reply's new
        /// cookie is saved by the interceptor. Does not sign the account out anywhere, and doesn't count as using it.
        /// Blocking; call it off the interface thread.
        /// </summary>
        public static RefreshResult Refresh(Account Target)
        {
            if (Target == null || Target.NeedsLogin) return RefreshResult.SignedOut;

            string Asked = Target.SecurityToken;

            Interlocked.Increment(ref Working);

            try
            {
                // One refresh of an account at a time (Check Health and the automatic pass may ask together); the second
                // finds it renewed already and leaves it, instead of renewing the cookie the first one just replaced
                lock (Gates.GetValue(Target, _ => new object()))
                    return Target.SecurityToken != Asked ? RefreshResult.Renewed : RefreshNow(Target);
            }
            finally { Interlocked.Decrement(ref Working); }
        }

        // Not the account itself: Accept locks that from RestSharp's threads while a refresh waits for its reply
        private static readonly ConditionalWeakTable<Account, object> Gates = new ConditionalWeakTable<Account, object>();

        private static RefreshResult RefreshNow(Account Target)
        {
            string Before = Target.SecurityToken;
            RestResponse Response = null;

            // Roblox answers the first try with 403 and a security token in "x-csrf-token"; the second try carries it
            for (int Attempt = 0, Tries = 2; Attempt < Tries; Attempt++)
            {
                RestRequest Request = Target.MakeRequest("v1/session/refresh", Method.Post)
                    .AddHeader("Referer", "https://www.roblox.com/")
                    .AddHeader("Origin", "https://www.roblox.com");

                if (!string.IsNullOrEmpty(Target.CSRFToken)) Request.AddHeader("X-CSRF-TOKEN", Target.CSRFToken);

                Response = AccountManager.AuthClient.Execute(Request);

                string Token = Response.Headers?.FirstOrDefault(Each => string.Equals(Each.Name, "x-csrf-token", StringComparison.OrdinalIgnoreCase))?.Value as string;

                if (Response.StatusCode != HttpStatusCode.Forbidden || string.IsNullOrEmpty(Token) || Token == Target.CSRFToken) break;

                Target.CSRFToken = Token;
                Target.TokenSet = DateTime.Now;
            }

            RefreshResult Result = Response.StatusCode switch
            {
                HttpStatusCode.OK or HttpStatusCode.NoContent => Target.SecurityToken != Before ? RefreshResult.Renewed : RefreshResult.Unchanged,
                HttpStatusCode.Unauthorized => RefreshResult.SignedOut,
                HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.Gone => RefreshResult.NotOffered,
                _ => RefreshResult.Failed
            };

            Program.Logger.Info($"Sign-in refresh for {Target.Username}: {Result} ({(int)Response.StatusCode})");

            if (Result == RefreshResult.SignedOut) ClientAlerts.SignedOut(Target);

            After(Target, Result);

            return Result;
        }

        private sealed class Backoff { public DateTime Until; public int Failures; }

        // Accounts whose last refresh failed (no answer, rate limit, server error): tried again after 1, 4, 12, then 24 hours
        private static readonly ConcurrentDictionary<Account, Backoff> FailedUntil = new ConcurrentDictionary<Account, Backoff>();

        private static readonly int[] BackoffHours = { 1, 4, 12, 24 };

        private static void After(Account Target, RefreshResult Result)
        {
            if (Result == RefreshResult.Failed || Result == RefreshResult.NotOffered)
            {
                Backoff Now = FailedUntil.GetOrAdd(Target, _ => new Backoff());

                lock (Now)
                {
                    if (Result == RefreshResult.NotOffered) { Now.Until = DateTime.Now.AddHours(1); return; } // asked again in an hour (whether the app falls back is decided in RefreshPass)

                    Now.Until = DateTime.Now.AddHours(BackoffHours[Math.Min(Now.Failures, BackoffHours.Length - 1)]);
                    Now.Failures++;
                }

                return;
            }

            FailedUntil.TryRemove(Target, out _);

            Target.LastAttemptedRefresh = DateTime.Now; // Roblox answered: the next regular refresh is in a few days

            Save();
        }

        /// <summary>How often each account's cookie is refreshed when "Refresh cookies automatically" is on (each account a little earlier or later, so they don't all come due together).</summary>
        internal static readonly TimeSpan RefreshEvery = TimeSpan.FromDays(3);

        /// <summary>At most this many refreshes in one pass (every 5 minutes): about 70 an hour, whatever the number of accounts.</summary>
        internal const int MaxPerPass = 6;

        /// <summary>Launches ask the same Roblox service for tickets: no refresh pass while one ran in the last two minutes.</summary>
        internal static DateTime LastLaunch = DateTime.MinValue;

        // Roblox answered "not here" (404/405/410) to the refresh: once may be a fluke, three accounts in a row is an answer.
        // Then the old way is used for a day, and the refresh is asked about again.
        private static int NotOfferedStreak;
        private static readonly HashSet<Account> NotOfferedBy = new HashSet<Account>(); // the accounts in the streak: each counts once
        private static DateTime NotOfferedUntil = DateTime.MinValue;

        /// <summary>A number from 0 to 1 that stays the same for an account, to spread accounts over time.</summary>
        private static double Spread(Account Each) => (uint)(Each.UserID * 2654435761L) / (double)uint.MaxValue;

        /// <summary>When the account is next due: three days after its last refresh, moved by up to half a day either way. An outdated cookie: six hours after the last try.</summary>
        internal static DateTime DueAt(Account Each) =>
            IsOutdated(Each.SecurityToken) ? Each.LastAttemptedRefresh.AddHours(6) : Each.LastAttemptedRefresh + RefreshEvery + TimeSpan.FromHours((Spread(Each) - 0.5) * 24);

        /// <summary>
        /// An account never refreshed (or not for a month, as every account just after this update) gets a first refresh
        /// time sometime in the next three days, the same for the account every time, instead of all coming due at once.
        /// It is saved with the account, so restarting the app doesn't put it off. Returns true when it set one.
        /// </summary>
        private static bool SpreadOut(Account Each, DateTime Now)
        {
            if (IsOutdated(Each.SecurityToken) || Now - Each.LastAttemptedRefresh <= TimeSpan.FromDays(30)) return false;

            Each.LastAttemptedRefresh = Now - RefreshEvery + TimeSpan.FromTicks((long)(RefreshEvery.Ticks * Spread(Each))) - TimeSpan.FromHours((Spread(Each) - 0.5) * 24);

            return true;
        }

        /// <summary>
        /// One pass of the automatic refresh (Settings > "Refresh cookies automatically"), every few minutes. A few due
        /// accounts at a time, 5 seconds apart; it stops at the first failure (Roblox may be limiting requests) and
        /// while accounts are being launched. Only if Roblox stops offering the refresh does it fall back to the old
        /// way for accounts unused for 20 days, which signs them out of their other sessions.
        /// </summary>
        public static async Task RefreshPass()
        {
            if (!RefreshOn()) return;

            int Done = 0;

            foreach (Account Gone in FailedUntil.Keys.Where(Each => !Listed(Each)).ToList()) FailedUntil.TryRemove(Gone, out _);

            bool Spread = false;

            foreach (Account Each in Accounts())
                if (!Each.NeedsLogin && Listed(Each)) Spread |= SpreadOut(Each, DateTime.Now);

            if (Spread) Save();

            foreach (Account Each in Accounts())
            {
                if (Program.Closed || !RefreshOn() || Done >= MaxPerPass) return;
                if ((DateTime.UtcNow - LastLaunch).TotalMinutes < 2) return;
                if (Each.NeedsLogin || Each.GetField("NoCookieRefresh") == "true" || !Listed(Each)) continue;

                DateTime Now = DateTime.Now;

                if (Now >= NotOfferedUntil)
                {
                    if (Now < DueAt(Each) || (FailedUntil.TryGetValue(Each, out Backoff Wait) && Now < Wait.Until)) continue;

                    RefreshResult Result = await Task.Run(() => Refresh(Each));

                    Done++;

                    if (Result == RefreshResult.NotOffered)
                    {
                        if (NotOfferedBy.Add(Each)) NotOfferedStreak++;

                        if (NotOfferedStreak < 3) { await Pause(); continue; }

                        NotOfferedStreak = 0;
                        NotOfferedBy.Clear();
                        NotOfferedUntil = Now.AddDays(1);
                        Program.Logger.Warn("Roblox doesn't offer the sign-in refresh now; for a day, accounts unused for 20 days are refreshed the old way");
                    }
                    else
                    {
                        NotOfferedStreak = 0;
                        NotOfferedBy.Clear();

                        if (Result == RefreshResult.Failed) return; // Roblox may be limiting requests: the next pass goes on

                        await Pause();
                        continue;
                    }
                }

                if ((Now - Each.LastUse).TotalDays > 20 && (Now - Each.LastAttemptedRefresh).TotalDays >= 7)
                {
                    Program.Logger.Info($"Attempting to refresh {Each.Username} by signing out its other sessions | Last Use: {Each.LastUse}");

                    Each.LastAttemptedRefresh = Now;
                    await Task.Run(() => Each.LogOutOfOtherSessions(true));
                    Done++;
                    await Pause();
                }
            }
        }

        /// <summary>The 5 seconds between two accounts, cut short when the app closes.</summary>
        private static async Task Pause()
        {
            for (int Waited = 0; Waited < 5000 && !Program.Closed; Waited += 250) await Task.Delay(250);
        }
    }
}
