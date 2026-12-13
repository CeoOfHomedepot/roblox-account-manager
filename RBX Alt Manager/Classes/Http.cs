using System;
using System.Net;
using System.Net.Http;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// The one HttpClient the app uses for plain web requests.
    ///
    /// Creating a client per request leaks sockets and repeats the TLS handshake every time; a single
    /// pooled client reuses connections. Cookies are switched off on purpose: this client is shared by
    /// every account, so it must never remember one account's session and replay it for another.
    /// </summary>
    internal static class Http
    {
        public const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

        public static readonly HttpClient Client = Create();

        private static HttpClient Create()
        {
            var Handler = new SocketsHttpHandler
            {
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10), // pick up DNS changes without churning connections
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
                ConnectTimeout = TimeSpan.FromSeconds(15)
            };

            var Shared = new HttpClient(Handler) { Timeout = TimeSpan.FromSeconds(100) };

            Shared.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);

            return Shared;
        }
    }
}
