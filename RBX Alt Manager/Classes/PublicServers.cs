using Newtonsoft.Json;
using RestSharp;
using System;
using System.Collections.Generic;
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
        public required long PlaceId { get; init; }

        /// <summary>Lists servers/VIP (private servers this account can see) instead of servers/public.</summary>
        public bool Private;

        /// <summary>"Asc", "Desc", or null to leave sortOrder out and take Roblox's default.</summary>
        public string SortOrder = "Asc";

        public bool ExcludeFullGames;

        /// <summary>Servers per page: Roblox takes 10, 25, 50 or 100 (25 for private servers).</summary>
        public int Limit = 100;

        /// <summary>The most pages <see cref="PublicServers.ForEachPage(ServerQuery, Func{ServerPage, Task{bool}}, CancellationToken)"/> asks for.</summary>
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
        /// <summary>True when no page comes after the one that gave this cursor.</summary>
        public static bool IsLastPage(string Cursor) => string.IsNullOrEmpty(Cursor);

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

        /// <summary>The page in an answer, or why there is none.</summary>
        private static (ServerPage Page, string Error) ReadPage(RestResponse Response)
        {
            if (Response.StatusCode is not HttpStatusCode.OK) return (null, Describe(Response));

            ServerPage Page = JsonConvert.DeserializeObject<ServerPage>(Response.Content ?? string.Empty);

            return Page?.Servers == null ? (null, "Roblox sent no server list") : (Page, null);
        }

        /// <summary>
        /// One page of servers, waiting out Roblox's request limit as often as <see cref="ServerQuery.RateLimitAttempts"/> allows.
        /// Page is null when Roblox refused or sent nothing, and Error then says why. Cancelling throws <see cref="OperationCanceledException"/>.
        /// </summary>
        public static async Task<(ServerPage Page, string Error)> FetchPageAsync(ServerQuery Query, string Cursor, CancellationToken Token = default)
        {
            RestClient Client = Query.Client ?? ServerList.GamesClient;

            if (Client == null) return (null, "not connected to Roblox yet");

            for (int Attempt = 1; ; Attempt++)
            {
                RestResponse Response = await Client.ExecuteAsync(Build(Query, Cursor), Token);

                Token.ThrowIfCancellationRequested();

                if (Response.StatusCode != HttpStatusCode.TooManyRequests) return await Task.Run(() => ReadPage(Response), Token); // away from the interface thread: a page can be large

                if (Attempt >= Query.RateLimitAttempts) return (null, Query.RateLimitAttempts > 1 ? "Roblox kept limiting requests" : Describe(Response));

                string RetryAfter = Response.Headers?.FirstOrDefault(Header => string.Equals(Header.Name, "Retry-After", StringComparison.OrdinalIgnoreCase))?.Value?.ToString();
                int Wait = int.TryParse(RetryAfter, out int Seconds) ? Math.Max(1, Math.Min(Seconds, 60)) : 5;

                using PeriodicTimer Second = new PeriodicTimer(TimeSpan.FromSeconds(1));

                for (int Left = Wait; Left > 0; Left--)
                {
                    Query.RateLimitWait?.Invoke(Left);

                    await Second.WaitForNextTickAsync(Token);
                }
            }
        }

        /// <summary>The first page, for callers that cannot wait asynchronously. Gives up on a 429.</summary>
        public static (ServerPage Page, string Error) FetchPage(ServerQuery Query, string Cursor = null)
        {
            RestClient Client = Query.Client ?? ServerList.GamesClient;

            if (Client == null) return (null, "not connected to Roblox yet");

            return ReadPage(Client.Execute(Build(Query, Cursor)));
        }

        /// <summary>
        /// Walks the pages, handing each to OnPage until it returns false, the last page is reached or <see cref="ServerQuery.MaxPages"/> were read.
        /// Also stops when Roblox points back to a page it gave before, which would go round forever.
        /// Returns null when it stopped normally, or why a page could not be read.
        /// </summary>
        public static async Task<string> ForEachPage(ServerQuery Query, Func<ServerPage, Task<bool>> OnPage, CancellationToken Token = default)
        {
            string Cursor = null;
            HashSet<string> Seen = new HashSet<string>();

            for (int Read = 0; Read < Query.MaxPages; Read++)
            {
                if (Read > 0 && Query.PageDelay > TimeSpan.Zero) await Task.Delay(Query.PageDelay, Token);

                (ServerPage Page, string Error) = await FetchPageAsync(Query, Cursor, Token);

                if (Page == null) return Error;

                if (!await OnPage(Page)) return null;

                Cursor = Page.Next;

                if (IsLastPage(Cursor)) return null;

                if (!Seen.Add(Cursor))
                {
                    Program.Logger.Warn($"Stopped listing the servers of {Query.PlaceId} after {Read + 1} pages: Roblox pointed back to an earlier one");
                    return null;
                }
            }

            return null;
        }

        /// <inheritdoc cref="ForEachPage(ServerQuery, Func{ServerPage, Task{bool}}, CancellationToken)"/>
        public static Task<string> ForEachPage(ServerQuery Query, Func<ServerPage, bool> OnPage, CancellationToken Token = default) => ForEachPage(Query, Page => Task.FromResult(OnPage(Page)), Token);
    }
}
