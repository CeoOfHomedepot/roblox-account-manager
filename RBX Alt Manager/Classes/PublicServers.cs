using Newtonsoft.Json;
using RestSharp;
using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// What to ask games.roblox.com for when listing a place's servers. Each caller keeps its own sort, page size and limits.
    /// </summary>
    public sealed class ServerQuery
    {
        public long PlaceId;

        /// <summary>Lists servers/VIP (private servers this account can see) instead of servers/public.</summary>
        public bool Private;

        /// <summary>"Asc", "Desc", or null to leave sortOrder out and take Roblox's default.</summary>
        public string SortOrder = "Asc";

        public bool ExcludeFullGames;

        /// <summary>Servers per page: Roblox takes 10, 25, 50 or 100 (25 for private servers).</summary>
        public int Limit = 100;

        /// <summary>The most pages <see cref="PublicServers.ForEachPage(ServerQuery, Func{ServersInfo, Task{bool}}, CancellationToken)"/> asks for.</summary>
        public int MaxPages = int.MaxValue;

        /// <summary>Sends the requests signed in as this account (allowed far more often, and needed for private servers). Null asks anonymously.</summary>
        public Account Viewer;

        /// <summary>Adds Accept: application/json to each request.</summary>
        public bool AcceptJson;

        /// <summary>The client to send with; null uses <see cref="ServerList.GamesClient"/>.</summary>
        public RestClient Client;

        /// <summary>How many requests a page may take when Roblox answers 429. 1 gives up on the first 429.</summary>
        public int RateLimitAttempts = 1;

        /// <summary>Told the seconds left, once a second, while a 429 is waited out.</summary>
        public Action<int> RateLimitWait;

        /// <summary>A pause before each page after the first, to stay under Roblox's request limit.</summary>
        public TimeSpan PageDelay = TimeSpan.Zero;
    }

    /// <summary>
    /// Lists a place's servers from games.roblox.com/v1/games/{PlaceId}/servers/public (or /VIP), page by page.
    /// Used by the Servers page, the shared-server launch, shuffle and the web API.
    /// </summary>
    public static class PublicServers
    {
        /// <summary>True when there is no page after this cursor. "_" is what <see cref="ServersInfo"/> holds when Roblox sent no cursor at all.</summary>
        public static bool IsLastPage(string Cursor) => string.IsNullOrEmpty(Cursor) || Cursor == "_";

        public static string PathFor(ServerQuery Query, string Cursor = null)
        {
            string Path = $"v1/games/{Query.PlaceId}/servers/{(Query.Private ? "VIP" : "public")}?";

            if (!string.IsNullOrEmpty(Query.SortOrder)) Path += $"sortOrder={Query.SortOrder}&";
            if (Query.ExcludeFullGames) Path += "excludeFullGames=true&";

            Path += $"limit={Query.Limit}";

            return IsLastPage(Cursor) ? Path : Path + "&cursor=" + Cursor;
        }

        private static RestRequest Build(ServerQuery Query, string Cursor)
        {
            string Path = PathFor(Query, Cursor);
            RestRequest Request = Query.Viewer != null ? Query.Viewer.MakeRequest(Path) : new RestRequest(Path, Method.Get);

            return Query.AcceptJson ? Request.AddHeader("Accept", "application/json") : Request;
        }

        private static string Describe(RestResponse Response) => Response.StatusCode == 0 ? Response.ErrorMessage ?? "no connection" : $"{(int)Response.StatusCode} {Response.StatusDescription}";

        private static (ServersInfo Page, string Error) Parsed(ServersInfo Page) => Page?.data == null ? (null, "Roblox sent no server list") : (Page, null);

        /// <summary>
        /// One page of servers, waiting out Roblox's request limit as often as <see cref="ServerQuery.RateLimitAttempts"/> allows.
        /// Page is null when Roblox refused or sent nothing, and Error then says why. Cancelling throws <see cref="OperationCanceledException"/>.
        /// </summary>
        public static async Task<(ServersInfo Page, string Error)> FetchPageAsync(ServerQuery Query, string Cursor, CancellationToken Token = default)
        {
            RestClient Client = Query.Client ?? ServerList.GamesClient;

            if (Client == null) return (null, "not connected to Roblox yet");

            for (int Attempt = 1; ; Attempt++)
            {
                RestResponse Response = await Client.ExecuteAsync(Build(Query, Cursor), Token);

                Token.ThrowIfCancellationRequested();

                if (Response.StatusCode == HttpStatusCode.OK)
                {
                    string Json = Response.Content;

                    if (string.IsNullOrEmpty(Json)) return (null, "Roblox sent no server list");

                    return Parsed(await Task.Run(() => JsonConvert.DeserializeObject<ServersInfo>(Json), Token));
                }

                if ((int)Response.StatusCode != 429) return (null, Describe(Response));

                if (Attempt >= Query.RateLimitAttempts) return (null, Query.RateLimitAttempts > 1 ? "Roblox kept limiting requests" : Describe(Response));

                string RetryAfter = Response.Headers?.FirstOrDefault(Header => string.Equals(Header.Name, "Retry-After", StringComparison.OrdinalIgnoreCase))?.Value?.ToString();
                int Wait = int.TryParse(RetryAfter, out int Seconds) ? Math.Max(1, Math.Min(Seconds, 60)) : 5;

                for (int Left = Wait; Left > 0; Left--)
                {
                    Query.RateLimitWait?.Invoke(Left);

                    await Task.Delay(1000, Token);
                }
            }
        }

        /// <summary>The first page, for callers that cannot wait asynchronously. Gives up on a 429.</summary>
        public static (ServersInfo Page, string Error) FetchPage(ServerQuery Query, string Cursor = null)
        {
            RestClient Client = Query.Client ?? ServerList.GamesClient;

            if (Client == null) return (null, "not connected to Roblox yet");

            RestResponse Response = Client.Execute(Build(Query, Cursor));

            if (Response.StatusCode != HttpStatusCode.OK) return (null, Describe(Response));
            if (string.IsNullOrEmpty(Response.Content)) return (null, "Roblox sent no server list");

            return Parsed(JsonConvert.DeserializeObject<ServersInfo>(Response.Content));
        }

        /// <summary>
        /// Walks the pages, handing each to OnPage until it returns false, the last page is reached or <see cref="ServerQuery.MaxPages"/> were read.
        /// Returns null when it stopped normally, or why a page could not be read.
        /// </summary>
        public static async Task<string> ForEachPage(ServerQuery Query, Func<ServersInfo, Task<bool>> OnPage, CancellationToken Token = default)
        {
            string Cursor = null;

            for (int Read = 0; Read < Query.MaxPages; Read++)
            {
                if (Read > 0 && Query.PageDelay > TimeSpan.Zero) await Task.Delay(Query.PageDelay, Token);

                (ServersInfo Page, string Error) = await FetchPageAsync(Query, Cursor, Token);

                if (Page == null) return Error;

                if (!await OnPage(Page)) return null;

                Cursor = Page.nextPageCursor;

                if (IsLastPage(Cursor)) return null;
            }

            return null;
        }

        /// <inheritdoc cref="ForEachPage(ServerQuery, Func{ServersInfo, Task{bool}}, CancellationToken)"/>
        public static Task<string> ForEachPage(ServerQuery Query, Func<ServersInfo, bool> OnPage, CancellationToken Token = default) => ForEachPage(Query, Page => Task.FromResult(OnPage(Page)), Token);
    }
}
