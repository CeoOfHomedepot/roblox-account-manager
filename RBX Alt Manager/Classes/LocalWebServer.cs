using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>What the web server sends back: a status and a text.</summary>
    internal readonly struct WebReply
    {
        public readonly int Status;
        public readonly string Text;

        public WebReply(int Status, string Text) { this.Status = Status; this.Text = Text ?? string.Empty; }

        /// <summary>No answer: the connection is closed. For a sender that stopped halfway.</summary>
        public static WebReply HangUp => default;
    }

    /// <summary>
    /// The listener behind the local web server. It hands each request to a function and sends back what that gives; what the
    /// requests mean is in AccountManager.WebApi.cs.
    ///
    /// Windows (http.sys) reads the requests and only passes one on once all its headers are there, so connections that are
    /// open, slow or silent cost this app nothing. While none comes no thread waits: the wait is Windows' own.
    /// </summary>
    internal sealed class LocalWebServer
    {
        internal const int MostAtOnce = 500; // the rest wait in Windows' queue; far more than scripts need, and a bound on memory
        private const int LongestHeader = 1024;

        private readonly HttpListener Listener = new HttpListener { IgnoreWriteExceptions = true }; // a caller that hung up is not a problem
        private readonly Func<HttpListenerRequest, Task<WebReply>> Answer;
        private readonly TimeSpan SendTime = TimeSpan.FromSeconds(60);
        private readonly SemaphoreSlim Room = new SemaphoreSlim(MostAtOnce);
        private int Stopped;

        /// <summary>
        /// Starts listening on these addresses. Throws <see cref="HttpListenerException"/> when Windows refuses (5: no
        /// permission, 183: another program has the address), and holds none of them then, so another try can work.
        /// </summary>
        public LocalWebServer(Func<HttpListenerRequest, Task<WebReply>> Answer, params string[] Prefixes)
        {
            this.Answer = Answer;

            try
            {
                foreach (string Prefix in Prefixes) Listener.Prefixes.Add(Prefix);

                Listener.TimeoutManager.HeaderWait = TimeSpan.FromSeconds(15);
                Listener.TimeoutManager.EntityBody = TimeSpan.FromSeconds(30);
                Listener.TimeoutManager.DrainEntityBody = TimeSpan.FromSeconds(15);
                Listener.Start();
            }
            catch
            {
                Listener.Abort();
                throw;
            }

            _ = Task.Run(Accept);
        }

        /// <summary>Stops listening and lets the addresses go. Requests that are still being answered get no answer.</summary>
        public void ShutDown()
        {
            if (Interlocked.Exchange(ref Stopped, 1) == 1) return;

            try { Listener.Abort(); }
            catch (Exception x) when (x is HttpListenerException || x is ObjectDisposedException) { } // it had already gone
        }

        private bool Ending => Volatile.Read(ref Stopped) == 1;

        private async Task Accept()
        {
            bool Told = false;

            while (true)
            {
                await Room.WaitAsync().ConfigureAwait(false);

                try
                {
                    HttpListenerContext Context = await Listener.GetContextAsync().ConfigureAwait(false);

                    _ = Task.Run(() => Handle(Context));
                    Told = false;
                }
                catch (Exception x)
                {
                    Room.Release();

                    if (Ending) return;

                    if (!Told) Program.Logger.Error($"The web server could not take a request: {x.Message}");
                    if (!Listener.IsListening) return;

                    Told = true;

                    await Task.Delay(500).ConfigureAwait(false); // whatever it is, it must not become a busy loop
                }
            }
        }

        private async Task Handle(HttpListenerContext Context)
        {
            try
            {
                WebReply Reply;

                try { Reply = await Answer(Context.Request).ConfigureAwait(false); }
                catch (Exception x)
                {
                    if (!Ending) Program.Logger.Error($"The web server could not answer a request: {x.GetType().Name}");

                    Reply = new WebReply(500, "Internal error");
                }

                if (Reply.Status == 0) Context.Response.Abort();
                else await Send(Context, Reply).ConfigureAwait(false);
            }
            catch (Exception x)
            {
                // Mostly a caller that hung up, or the server that was stopped meanwhile
                if (!Ending && !(x is HttpListenerException || x is ObjectDisposedException || x is IOException)) Program.Logger.Error($"The web server could not send an answer: {x.Message}");

                Drop(Context.Response);
            }
            finally { Room.Release(); }
        }

        /// <summary>Closes the connection. Never throws: from a timer that would end the app, and the server may be stopped at this moment.</summary>
        private static void Drop(HttpListenerResponse Response) { try { Response.Abort(); } catch { } }

        // Not async itself: that would keep the text in memory, next to the bytes, until a slow caller has read them
        private Task Send(HttpListenerContext Context, WebReply Reply)
        {
            HttpListenerResponse Response = Context.Response;
            int Status = Reply.Status >= 200 && Reply.Status <= 599 ? Reply.Status : 500;

            Response.StatusCode = Status;
            Response.ContentType = "text/plain; charset=utf-8";
            Response.AddHeader("Cache-Control", "no-store"); // an answer can hold a cookie, and a browser would keep it on disk

            if (Status >= 300) Response.AddHeader("ws-error", HeaderText(Reply.Text));

            if (Status != 204 && Status != 304) // these have no body, and Windows refuses one
            {
                byte[] Body = Encoding.UTF8.GetBytes(Reply.Text);

                Response.ContentLength64 = Body.Length; // told to HEAD as well, which gets nothing else

                if (Body.Length > 0 && Context.Request.HttpMethod != "HEAD") return Write(Response, Body);
            }

            Response.Close();

            return Task.CompletedTask;
        }

        private async Task Write(HttpListenerResponse Response, byte[] Body)
        {
            // A caller that stops reading (a paused Roblox) would keep a long answer in memory, and its place here, for as long as it is open
            using (CancellationTokenSource TooLate = new CancellationTokenSource(SendTime))
            using (TooLate.Token.Register(() => Drop(Response)))
                await Response.OutputStream.WriteAsync(Body).ConfigureAwait(false);

            Response.Close();
        }

        /// <summary>
        /// The message as one line that a header can hold. Headers are sent as Latin-1, and a letter outside it would be cut
        /// down to one byte, which can come out as a line break: those become a question mark.
        /// </summary>
        internal static string HeaderText(string Text)
        {
            ReadOnlySpan<char> Rest = Text.AsSpan();

            while (Rest.Length > 0 && (char.IsControl(Rest[0]) || char.IsWhiteSpace(Rest[0]))) Rest = Rest.Slice(1);

            if (Rest.Length > LongestHeader) Rest = Rest.Slice(0, LongestHeader);

            Span<char> Line = stackalloc char[Rest.Length];

            for (int i = 0; i < Rest.Length; i++) Line[i] = char.IsControl(Rest[i]) ? ' ' : Rest[i] > 0xFF ? '?' : Rest[i];

            return Line.TrimEnd().ToString();
        }
    }
}
