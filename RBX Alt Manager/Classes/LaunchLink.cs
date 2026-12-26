using Newtonsoft.Json.Linq;
using RestSharp;
using System;
using System.Collections.Specialized;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace RBX_Alt_Manager.Classes
{
    public enum LaunchLinkKind
    {
        /// <summary>A game: join whichever server Roblox picks.</summary>
        Place,

        /// <summary>One public server of a game.</summary>
        Server,

        /// <summary>A private server, by its link code.</summary>
        PrivateServer,

        /// <summary>A roblox.com/share link. It only says what it is once Roblox has been asked (<see cref="LaunchLink.ResolveAsync"/>).</summary>
        Share,

        /// <summary>A profile: follow that user into their game.</summary>
        User
    }

    /// <summary>
    /// What a pasted Roblox link points at. <see cref="Parse"/> works it out from the text alone, without a web request;
    /// share links are the one kind that needs Roblox to say what is behind them.
    /// </summary>
    public sealed class LaunchLink
    {
        public LaunchLinkKind Kind { get; private set; }
        public long PlaceId { get; private set; }

        /// <summary>The server's job id (<see cref="LaunchLinkKind.Server"/>).</summary>
        public string JobId { get; private set; } = string.Empty;

        /// <summary>The private server's link code (<see cref="LaunchLinkKind.PrivateServer"/>).</summary>
        public string LinkCode { get; private set; } = string.Empty;

        public long UserId { get; private set; }

        public string ShareCode { get; private set; } = string.Empty;
        public string ShareType { get; private set; } = string.Empty;

        private static readonly Regex Token = new Regex(@"^[A-Za-z0-9_\-]{1,128}$", RegexOptions.Compiled);
        private static readonly Regex GamePath = new Regex(@"^/(?:[a-z]{2}(?:-[a-z0-9]{2,4})?/)?(?:games|experiences)/(\d{1,19})(?:/|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex UserPath = new Regex(@"^/(?:[a-z]{2}(?:-[a-z0-9]{2,4})?/)?users/(\d{1,19})(?:/|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private LaunchLink() { }

        /// <summary>What goes in the launch panel's Job ID box for this link: a job id, a private server link, or nothing.</summary>
        public string JobText => Kind == LaunchLinkKind.PrivateServer ? PrivateServerLink(PlaceId, LinkCode) : Kind == LaunchLinkKind.Server ? JobId : string.Empty;

        /// <summary>The form of a private server link that the launcher understands.</summary>
        public static string PrivateServerLink(long PlaceId, string LinkCode) => $"https://www.roblox.com/games/{PlaceId}/-?privateServerLinkCode={LinkCode}";

        /// <summary>
        /// True when what the launch panel's Job ID box holds leads to a private server rather than a public one:
        /// a private server link, or "VIP:" plus an access code (what the Servers page's "Use in Launch Panel" writes).
        /// </summary>
        public static bool IsPrivateServerText(string JobText) =>
            !string.IsNullOrEmpty(JobText) && (JobText.Contains("privateServerLinkCode") || IsVipText(JobText));

        /// <summary>True when the text is "VIP:" followed by an access code.</summary>
        public static bool IsVipText(string JobText) => JobText != null && JobText.Length > 4 && JobText.StartsWith("VIP:", StringComparison.Ordinal);

        private static readonly Regex GamesId = new Regex(@"\/games\/(\d+)", RegexOptions.Compiled);
        private static readonly Regex GamesIdSlash = new Regex(@"\/games\/(\d+)\/", RegexOptions.Compiled);
        private static readonly Regex LinkCodeParameter = new Regex(@"privateServerLinkCode=([^&\s]+)", RegexOptions.Compiled);

        /// <summary>
        /// The digits after the first "/games/" anywhere in the text, on any host, or null when there are none.
        /// With SlashAfter the digits must be followed by a "/" (as in /games/123/Name). Lenient on purpose:
        /// it is what the launch panel and Save to Account have always accepted; <see cref="Parse"/> is the strict reader.
        /// </summary>
        public static string FindGamesPlaceText(string Text, bool SlashAfter = false)
        {
            if (string.IsNullOrEmpty(Text)) return null;

            Match Found = (SlashAfter ? GamesIdSlash : GamesId).Match(Text);

            return Found.Success ? Found.Groups[1].Value : null;
        }

        /// <summary>The value of privateServerLinkCode= anywhere in the text (up to the next &amp; or space), or "" when there is none.</summary>
        public static string FindLinkCode(string Text) => string.IsNullOrEmpty(Text) ? string.Empty : LinkCodeParameter.Match(Text).Groups[1].Value;

        /// <summary>True when the text is an address rather than something typed: a link, with or without the https:// in front.</summary>
        public static bool LooksLikeLink(string Text) =>
            !string.IsNullOrWhiteSpace(Text) && (Text.IndexOf("://", StringComparison.Ordinal) >= 0 || Text.IndexOf("roblox.com/", StringComparison.OrdinalIgnoreCase) >= 0 || Text.IndexOf("ro.blox.com/", StringComparison.OrdinalIgnoreCase) >= 0);

        /// <summary>
        /// Reads a game link, a server link, a private server link, a share link, a profile link, one of Roblox's own
        /// roblox:// links, a bare place id or a bare job id. Returns null for anything else.
        /// </summary>
        public static LaunchLink Parse(string Text) => Parse(Text, 0);

        private static LaunchLink Parse(string Text, int Depth)
        {
            Text = (Text ?? string.Empty).Trim().Trim('<', '>', '"', '\'');

            if (Text.Length == 0 || Text.Length > 4096 || Text.IndexOfAny(new[] { '\r', '\n' }) >= 0) return null;

            if (Regex.IsMatch(Text, @"^\d{1,19}$")) return long.TryParse(Text, out long Bare) && Bare > 0 ? new LaunchLink { Kind = LaunchLinkKind.Place, PlaceId = Bare } : null;

            if (IsJobId(Text)) return new LaunchLink { Kind = LaunchLinkKind.Server, JobId = Text.ToLowerInvariant() };

            if (!Split(Text, out string Path, out NameValueCollection Query)) return null;

            // An app link (ro.blox.com) wraps the real link in a parameter.
            if (Path == null)
            {
                if (Depth >= 2) return null;

                return Parse(Query["af_dp"], Depth + 1) ?? Parse(Query["af_web_dp"], Depth + 1) ?? Parse(Query["deep_link_value"], Depth + 1);
            }

            string Code = Query["code"], Type = Query["type"];

            if (Path.IndexOf("share", StringComparison.OrdinalIgnoreCase) >= 0 && IsToken(Code) && IsToken(Type))
                return new LaunchLink { Kind = LaunchLinkKind.Share, ShareCode = Code, ShareType = Type };

            Match User = UserPath.Match(Path);

            if (User.Success && long.TryParse(User.Groups[1].Value, out long UserId) && UserId > 0)
                return new LaunchLink { Kind = LaunchLinkKind.User, UserId = UserId };

            Match Game = GamePath.Match(Path);

            if (!(Game.Success && long.TryParse(Game.Groups[1].Value, out long PlaceId)))
                long.TryParse(Query["placeId"] ?? Query["placeid"], out PlaceId);

            if (PlaceId <= 0) return null;

            string LinkCode = Query["privateServerLinkCode"] ?? Query["linkCode"];
            string JobId = Query["gameInstanceId"] ?? Query["gameId"] ?? Query["jobId"] ?? Query["serverJobId"];

            if (IsToken(LinkCode)) return new LaunchLink { Kind = LaunchLinkKind.PrivateServer, PlaceId = PlaceId, LinkCode = LinkCode };
            if (IsJobId(JobId)) return new LaunchLink { Kind = LaunchLinkKind.Server, PlaceId = PlaceId, JobId = JobId.ToLowerInvariant() };

            return new LaunchLink { Kind = LaunchLinkKind.Place, PlaceId = PlaceId };
        }

        private static bool IsToken(string Text) => !string.IsNullOrEmpty(Text) && Token.IsMatch(Text);

        private static bool IsJobId(string Text) => !string.IsNullOrEmpty(Text) && Text.Length == 36 && Guid.TryParseExact(Text, "D", out _);

        /// <summary>
        /// Takes a link apart. Only Roblox's own addresses are accepted. Path comes back null for a wrapper link,
        /// whose real target is in its parameters.
        /// </summary>
        private static bool Split(string Text, out string Path, out NameValueCollection Query)
        {
            Path = null;
            Query = null;

            // roblox://experiences/start?placeId=1 and the older roblox://placeId=1&gameInstanceId=...
            if (Text.StartsWith("roblox:", StringComparison.OrdinalIgnoreCase))
            {
                string Rest = Text.Substring(7).TrimStart('/');
                int Mark = Rest.IndexOf('?');

                Path = "/" + (Mark >= 0 ? Rest.Substring(0, Mark) : Rest.IndexOf('=') >= 0 ? string.Empty : Rest);
                Query = HttpUtility.ParseQueryString(Mark >= 0 ? Rest.Substring(Mark + 1) : Rest.IndexOf('=') >= 0 ? Rest : string.Empty);

                return true;
            }

            if (Text.IndexOf("://", StringComparison.Ordinal) < 0) Text = "https://" + Text;

            if (!Uri.TryCreate(Text, UriKind.Absolute, out Uri Link) || (Link.Scheme != Uri.UriSchemeHttps && Link.Scheme != Uri.UriSchemeHttp)) return false;

            string Host = Link.Host.ToLowerInvariant();

            Query = HttpUtility.ParseQueryString(Link.Query);

            if (Host == "ro.blox.com") return true;

            if (Host != "roblox.com" && !Host.EndsWith(".roblox.com", StringComparison.Ordinal)) return false;

            Path = Link.AbsolutePath;

            return true;
        }

        /// <summary>
        /// Asks Roblox what a share link points at, as the given account (Roblox only answers a signed-in one).
        /// Returns the link it stands for, or null with Problem saying why not.
        /// </summary>
        public async Task<(LaunchLink Link, string Problem)> ResolveAsync(Account Viewer, CancellationToken Cancel = default)
        {
            if (Kind != LaunchLinkKind.Share) return (this, null);

            if (Viewer == null || Viewer.NeedsLogin) return (null, "A share link can only be opened by a signed-in account. Add or select one first.");

            RestResponse Response = await RobloxWeb.PostJson(Viewer, AccountManager.ApisClient, "sharelinks/v1/resolve-link", new { linkId = ShareCode, linkType = ShareType }, Cancel);

            if (Response.StatusCode != HttpStatusCode.OK || !(Response.Content ?? string.Empty).TryParseJson(out JObject Answer) || Answer == null)
                return (null, Response.StatusCode == 0 ? $"Roblox could not be reached: {Response.ErrorMessage}" : $"Roblox would not open the share link ({(int)Response.StatusCode} {Response.StatusDescription}).");

            // The answer has one filled-in section for the kind of link it was; the others are null.
            foreach (JProperty Section in Answer.Properties())
            {
                if (!(Section.Value is JObject Data)) continue;

                string Status = Data["status"]?.Value<string>();

                if (!string.IsNullOrEmpty(Status) && !string.Equals(Status, "Valid", StringComparison.OrdinalIgnoreCase))
                    return (null, $"That share link no longer works (Roblox says: {Status}).");

                long PlaceId = Data["placeId"]?.Value<long?>() ?? 0, UniverseId = Data["universeId"]?.Value<long?>() ?? 0;
                string LinkCode = Data["linkCode"]?.Value<string>(), Instance = Data["instanceId"]?.Value<string>();

                if (PlaceId <= 0 && UniverseId > 0) PlaceId = await RootPlace(UniverseId, Cancel);

                if (PlaceId > 0)
                {
                    if (IsToken(LinkCode)) return (new LaunchLink { Kind = LaunchLinkKind.PrivateServer, PlaceId = PlaceId, LinkCode = LinkCode }, null);
                    if (IsJobId(Instance)) return (new LaunchLink { Kind = LaunchLinkKind.Server, PlaceId = PlaceId, JobId = Instance.ToLowerInvariant() }, null);

                    return (new LaunchLink { Kind = LaunchLinkKind.Place, PlaceId = PlaceId }, null);
                }

                long UserId = Data["profileUserId"]?.Value<long?>() ?? Data["inviterId"]?.Value<long?>() ?? Data["senderUserId"]?.Value<long?>() ?? 0;

                if (UserId > 0) return (new LaunchLink { Kind = LaunchLinkKind.User, UserId = UserId }, null);
            }

            return (null, "That share link does not lead to a game, a server or a profile.");
        }

        private static Task<long> RootPlace(long UniverseId, CancellationToken Cancel) => RobloxPlaces.GetRootPlace(UniverseId, Cancel);
    }

    /// <summary>Requests made to Roblox's website on behalf of one account.</summary>
    internal static class RobloxWeb
    {
        /// <summary>
        /// Posts JSON as an account. Roblox refuses a signed-in POST that lacks its anti-forgery token and hands the token
        /// back with the refusal, so the request is sent again with it.
        /// </summary>
        public static async Task<RestResponse> PostJson(Account Viewer, RestClient Client, string Path, object Body, CancellationToken Cancel = default)
        {
            string Csrf = Viewer?.RequestToken;
            RestResponse Answer = await Ask();

            if (GotToken()) { Answer = await Ask(); GotToken(); }

            return Answer;

            async Task<RestResponse> Ask()
            {
                RestRequest Request = (Viewer?.MakeRequest(Path, Method.Post) ?? new RestRequest(Path, Method.Post)).AddJsonBody(Body);

                if (!string.IsNullOrEmpty(Csrf)) Request.AddHeader("X-CSRF-TOKEN", Csrf);

                RestResponse Got = await Client.ExecuteAsync(Request, Cancel);

                Cancel.ThrowIfCancellationRequested();

                return Got;
            }

            bool GotToken()
            {
                if (Answer.StatusCode != HttpStatusCode.Forbidden || !(TokenIn(Answer) is string Fresh) || Fresh == Csrf) return false;

                Csrf = Fresh;

                if (Viewer != null) (Viewer.RequestToken, Viewer.RequestTokenAt) = (Fresh, DateTime.Now);

                return true;
            }
        }

        /// <summary>The anti-forgery token Roblox hands out with a refusal, or null.</summary>
        internal static string TokenIn(RestResponse Answer) =>
            Answer.Headers?.LastOrDefault(Each => string.Equals(Each.Name, "x-csrf-token", StringComparison.OrdinalIgnoreCase))?.Value?.ToString() is { Length: > 0 } Token ? Token : null;
    }
}
