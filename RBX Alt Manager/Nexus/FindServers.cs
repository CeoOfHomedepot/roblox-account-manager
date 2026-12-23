using Newtonsoft.Json;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Nexus
{
    // Nexus:GetServers(): a place's public servers, looked up by the app. Every account that asks about the same place within
    // half a minute gets the same list, so fifty accounts looking for a quiet server are one look at Roblox and not fifty.
    public partial class ControlledAccount
    {
        private const int MostServers = 100;

        private bool HandleServers(string Name, Func<string, string> Value, Action<bool, string, Dictionary<string, object>> Reply)
        {
            if (Name != "GetServers") return false;

            if (!long.TryParse(Value("PlaceId"), NumberStyles.None, CultureInfo.InvariantCulture, out long PlaceId) || PlaceId <= 0) { Reply(false, "PlaceId must be the number of a place.", null); return true; }

            int Number(string Key, int Usual) => double.TryParse(Value(Key), NumberStyles.Float, CultureInfo.InvariantCulture, out double Read) && !double.IsNaN(Read) ? (int)Math.Clamp(Read, 0, 1_000_000) : Usual;

            int Least = Number("MinPlayers", 0), Most = Number("MaxPlayers", int.MaxValue), Room = Math.Max(1, Number("FreeSlots", 1)), Ping = Number("MaxPing", int.MaxValue), Limit = Math.Clamp(Number("Limit", 25), 1, MostServers);
            string Not = Value("Not");
            bool Fullest = Value("Fullest") == "true";

            // Not waited for here: this account's other messages go on being handled meanwhile
            _ = Answer();

            return true;

            async Task Answer()
            {
                try
                {
                    (List<FoundServer> Found, string Error) = await ServerSearch.Get(PlaceId, Fullest);

                    if (Found == null) { Reply(false, Error, null); return; }

                    IEnumerable<FoundServer> Fitting = Found.Where(Each => Each.Players >= Least && Each.Players <= Most && Each.MaxPlayers - Each.Players >= Room && Each.Ping <= Ping && Each.JobId != Not);

                    Reply(true, null, new Dictionary<string, object> { ["Servers"] = Fitting.Take(Limit).ToList() });
                }
                catch (Exception x)
                {
                    Program.Logger.Error($"Account Control: {Username}'s GetServers failed: {x}");
                    Reply(false, "The servers could not be looked up.", null);
                }
            }
        }
    }

    /// <summary>A server as a script gets it.</summary>
    public sealed class FoundServer
    {
        public string JobId;
        public int Players, MaxPlayers, Ping;
    }

    internal static class ServerSearch
    {
        private const int MaxPages = 3, KeepSeconds = 30, KeepErrorSeconds = 5, MaxPlaces = 20, MaxLooksPerMinute = 12;

        private sealed class Look
        {
            public Task<(List<FoundServer> Found, string Error)> Task;
            public long Until = long.MaxValue; // Environment.TickCount64; still looking: no end yet
        }

        // Under Lock
        private static readonly object Lock = new object();
        private static readonly Dictionary<(long PlaceId, bool Fullest), Look> Looks = new Dictionary<(long, bool), Look>();
        private static readonly Queue<long> Started = new Queue<long>(); // when, within the last minute

        /// <summary>The servers with room, emptiest or fullest first. Null and why when Roblox did not say.</summary>
        internal static Task<(List<FoundServer> Found, string Error)> Get(long PlaceId, bool Fullest)
        {
            static Task<(List<FoundServer>, string)> No(string Why) => Task.FromResult<(List<FoundServer>, string)>((null, Why));

            lock (Lock)
            {
                long Now = Environment.TickCount64;

                foreach ((long, bool) Old in Looks.Where(Each => Each.Value.Until <= Now).Select(Each => Each.Key).ToList()) Looks.Remove(Old);

                if (Looks.TryGetValue((PlaceId, Fullest), out Look Known)) return Known.Task;

                while (Started.Count > 0 && Now - Started.Peek() > 60_000) Started.Dequeue();

                // Roblox counts what one PC asks for, and the Servers page and joining need their share of it
                if (Started.Count >= MaxLooksPerMinute || Looks.Count >= MaxPlaces) return No("Too many different places were looked up within a minute. Try again a little later.");

                Started.Enqueue(Now);

                Look New = new Look();

                Looks[(PlaceId, Fullest)] = New;
                New.Task = Task.Run(async () =>
                {
                    (List<FoundServer> Found, string Error) Result;

                    try { Result = await Fetch(PlaceId, Fullest); }
                    catch (Exception x)
                    {
                        Program.Logger.Error($"Account Control: looking up the servers of {PlaceId} failed: {x.Message}");
                        Result = (null, "The servers could not be looked up.");
                    }

                    lock (Lock) New.Until = Environment.TickCount64 + (Result.Found != null ? KeepSeconds : KeepErrorSeconds) * 1000;

                    return Result;
                });

                return New.Task;
            }
        }

        private static async Task<(List<FoundServer>, string)> Fetch(long PlaceId, bool Fullest)
        {
            List<FoundServer> Found = new List<FoundServer>();
            HashSet<string> Seen = new HashSet<string>(StringComparer.Ordinal); // one can move to the next page while they are read

            bool Take(ServersInfo Page)
            {
                foreach (ServerData Each in Page.data)
                    if (Each?.id != null && Seen.Add(Each.id)) Found.Add(new FoundServer { JobId = Each.id, Players = Each.playing, MaxPlayers = Each.maxPlayers, Ping = Each.ping });

                return true;
            }

#if DEBUG
            // Tests only: a file with one page as Roblox sends it, instead of Roblox. Each look adds a line to a file beside it.
            if (Environment.GetEnvironmentVariable("RAM_TEST_SERVERS") is string TestFile)
            {
                System.IO.File.AppendAllText(TestFile + ".log", $"{PlaceId} {Fullest}\n");
                await Task.Delay(300);

                if (PlaceId == 404) return (null, "404 Not Found");

                Take(JsonConvert.DeserializeObject<ServersInfo>(System.IO.File.ReadAllText(TestFile)));

                return (Found, null);
            }
#endif

            ServerQuery Query = new ServerQuery { PlaceId = PlaceId, SortOrder = Fullest ? "Desc" : "Asc", ExcludeFullGames = true, MaxPages = MaxPages, RateLimitAttempts = 2, PageDelay = TimeSpan.FromMilliseconds(250) };
            string Error = await PublicServers.ForEachPage(Query, Take);

            return Found.Count > 0 || Error == null ? (Found, null) : (null, "Roblox did not send the servers: " + Error); // what was read before an error is still good
        }
    }
}
