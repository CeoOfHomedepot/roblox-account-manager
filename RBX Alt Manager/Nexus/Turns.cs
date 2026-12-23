using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RBX_Alt_Manager.Nexus
{
    // Whose turn it is. Nexus:Leader('Farm'): one of the accounts that joined leads, and another takes over when it goes away.
    // Nexus:Lock('Trader', Function): so many accounts at a time do something, the others wait in line.
    public partial class ControlledAccount
    {
        private bool HandleTurns(string Command, Func<string, string> Value, NexusConnection From, Action<bool, string, Dictionary<string, object>> Reply)
        {
            if (Command is not ("Hive.Leader.Join" or "Hive.Leader.Leave" or "Hive.Leader.Pass" or "Hive.Lock" or "Hive.Lock.Leave" or "Hive.Lock.Free")) return false;

            if (Command == "Hive.Lock.Free")
            {
                NexusServer.FreeTurn(From, Value("Turn"));
                Reply(true, null, null);
                return true;
            }

            string Name = Value("Name"), Wrong = NexusServer.NameProblem(Name, "The name");

            if (Value("Id")?.Length > NexusServer.MaxNameLength) Wrong ??= "The id of the request is too long."; // it is kept until the answer comes

            if (Wrong != null) { Reply(false, Wrong, null); return true; }

            switch (Command)
            {
                case "Hive.Leader.Join":
                    Wrong = NexusServer.JoinLeader(From, Name); // who leads is told before this answer
                    Reply(Wrong == null, Wrong, Wrong == null && !InHive ? new Dictionary<string, object> { ["Waiting"] = WaitsForSwitches } : null);
                    break;

                case "Hive.Leader.Leave":
                    NexusServer.LeaveLeader(From, Name);
                    Reply(true, null, null);
                    break;

                case "Hive.Leader.Pass":
                    Wrong = NexusServer.PassLeader(From, Name);
                    Reply(Wrong == null, Wrong, null);
                    break;

                case "Hive.Lock.Leave": // the script that waited with this request was stopped
                    NexusServer.LeaveTurns(Each => Each.From == From && Each.Id == Value("Waiting"), null, false);
                    Reply(true, null, null);
                    break;

                case "Hive.Lock":
                    if (!(int.TryParse(Value("Places") ?? "1", NumberStyles.None, CultureInfo.InvariantCulture, out int Places) && Places >= 1 && Places <= NexusServer.MaxPlaces))
                    {
                        Reply(false, $"The number of places must be a whole number from 1 to {NexusServer.MaxPlaces}.", null);
                        break;
                    }

                    // Without a time it waits until it is its turn
                    long? GiveUpAt = double.TryParse(Value("Seconds"), NumberStyles.Float, CultureInfo.InvariantCulture, out double Seconds) && !double.IsNaN(Seconds) ? Environment.TickCount64 + (long)(Math.Clamp(Seconds, 0, 86400) * 1000) : null;

                    NexusServer.WaitForTurn(Name, Places, new NexusServer.Turn { Who = this, From = From, Id = Value("Id"), GiveUpAt = GiveUpAt, Reply = Reply });
                    break;
            }

            return true;
        }
    }

    public static partial class NexusServer
    {
        // Everything below is under TurnLock. Nothing else is locked and nothing is sent while it is held.
        private static readonly object TurnLock = new object();

        // Connected, but silent for so long that they do not count. Only the sweep decides that: after the PC slept, every
        // client looks silent for a moment.
        private static HashSet<NexusConnection> Silent = new HashSet<NexusConnection>();
        private static DateTime LastTurnSweep = DateTime.MaxValue; // DateTime.Now, as LastPing is: that clock can also jump without a sleep
        private static long JudgeFrom; // Environment.TickCount64: until then nobody is newly found silent

        private static bool MayTakeTurns(NexusConnection From) => !From.IsClosed && !Silent.Contains(From) && MayHear(From);

        #region Leaders

        private const int MaxTeamsEach = 20;

        private sealed class Member
        {
            public NexusConnection From;
            public string Told; // who it was last told leads; null: nobody
        }

        private sealed class Team
        {
            public readonly List<Member> Members = new List<Member>(); // in the order they came; the first that can leads next
            public Member Leader;
        }

        private static readonly Dictionary<string, Team> Teams = new Dictionary<string, Team>(StringComparer.Ordinal);

        private static long LeaderTerm; // counts up with each round of telling: a client ignores one that comes after a newer one

        internal static string JoinLeader(NexusConnection From, string Name)
        {
            if (From == null || From.IsClosed) return "Not connected.";

            lock (TurnLock)
            {
                if (Teams.TryGetValue(Name, out Team Joined) && Joined.Members.Exists(Each => Each.From == From)) return null;
                if (Teams.Values.Count(Each => Each.Members.Exists(One => One.From == From)) >= MaxTeamsEach) return $"An account can join at most {MaxTeamsEach} teams.";

                if (Joined == null) Teams[Name] = Joined = new Team();

                Joined.Members.Add(new Member { From = From });
            }

            ChooseLeaders(Name, false);

            // It ended in this very moment, and may have been cleaned up before it was there
            if (From.IsClosed) LeaveLeader(From, null);

            return null;
        }

        /// <summary>Leaves one team, or with null every team (the connection ended).</summary>
        internal static void LeaveLeader(NexusConnection From, string Name)
        {
            bool Left = false;

            lock (TurnLock)
                foreach (Team Each in Name == null ? Teams.Values.ToList() : Teams.TryGetValue(Name, out Team One) ? new List<Team> { One } : new List<Team>())
                    Left |= Each.Members.RemoveAll(Member => Member.From == From) > 0;

            if (Left) ChooseLeaders(Name, Name == null);
        }

        internal static string PassLeader(NexusConnection From, string Name)
        {
            lock (TurnLock)
            {
                if (!Teams.TryGetValue(Name, out Team Mine) || Mine.Leader?.From != From) return "This account does not lead that team.";

                Member Me = Mine.Leader;

                if (!Mine.Members.Exists(Each => Each != Me && MayTakeTurns(Each.From))) return "No other account can take over.";

                Mine.Members.Remove(Me);
                Mine.Members.Add(Me);
                Mine.Leader = null;
            }

            ChooseLeaders(Name, false);

            return null;
        }

        // Sees to it that each team (or only the one of that name) has a leader that can lead, and that whoever joined knows who it is.
        private static void ChooseLeaders(string Only, bool Mention)
        {
            List<(NexusConnection To, string Team, string Leader, long Term)> Tell = new List<(NexusConnection, string, string, long)>();
            List<string> Notes = new List<string>();

            lock (TurnLock)
            {
                long Term = ++LeaderTerm;

                foreach ((string Name, Team Each) in Only == null ? Teams.ToList() : Teams.Where(Each => Each.Key == Only).ToList())
                {
                    if (Each.Members.Count == 0) { Teams.Remove(Name); continue; }

                    if (Each.Leader == null || !Each.Members.Contains(Each.Leader) || !MayTakeTurns(Each.Leader.From))
                    {
                        // It froze, or may not lead any more: when it can again it is behind the others, like one that comes back
                        if (Each.Leader != null && Each.Members.Remove(Each.Leader)) Each.Members.Add(Each.Leader);

                        Each.Leader = Each.Members.Find(One => MayTakeTurns(One.From));

                        if (Mention && Each.Leader != null && ContextList.TryGetValue(Each.Leader.From, out ControlledAccount Next)) Notes.Add($"{Next.Username} took over as the leader of {Name}.");
                    }

                    string Leader = Each.Leader != null && ContextList.TryGetValue(Each.Leader.From, out ControlledAccount Leads) ? Leads.Username : null;

                    foreach (Member One in Each.Members)
                    {
                        string Hears = MayHear(One.From) ? Leader : null; // one that may not work with others only hears that it does not lead

                        if (One.Told == Hears) continue;

                        One.Told = Hears;
                        Tell.Add((One.From, Name, Hears, Term));
                    }
                }
            }

            foreach ((NexusConnection To, string Name, string Leader, long Term) in Tell)
                To.Send("hive:leader " + JsonConvert.SerializeObject(new Dictionary<string, object> { ["Name"] = Name, ["Leader"] = Leader, ["Term"] = Term }));

            foreach (string Each in Notes) Note(Each);
        }

        #endregion

        #region Locks

        internal const int MaxPlaces = 200;
        private const int MaxTurnsEach = 50;

        internal sealed class Turn
        {
            public ControlledAccount Who;
            public NexusConnection From;
            public string Id;      // of its request
            public string Ticket;  // once it is its turn; nobody can guess it
            public long? GiveUpAt; // Environment.TickCount64: the PC's clock can be set while it waits
            public Action<bool, string, Dictionary<string, object>> Reply;
        }

        private sealed class Room
        {
            public int Places;
            public readonly List<Turn> Inside = new List<Turn>(), Waiting = new List<Turn>(); // in the order they came
        }

        private static readonly Dictionary<string, Room> Rooms = new Dictionary<string, Room>(StringComparer.Ordinal);

        internal static void WaitForTurn(string Name, int Places, Turn Mine)
        {
            string Wrong = null;

            lock (TurnLock)
            {
                Rooms.TryGetValue(Name, out Room At);

                if (Mine.From == null || Mine.From.IsClosed) Wrong = "Not connected.";
                else if (At != null && At.Places != Places) Wrong = $"Other scripts use that lock with {At.Places} place{(At.Places == 1 ? "" : "s")}, not {Places}.";
                else if (Rooms.Values.Sum(Each => Each.Inside.Count(One => One.From == Mine.From) + Each.Waiting.Count(One => One.From == Mine.From)) >= MaxTurnsEach) Wrong = $"An account can have or wait for at most {MaxTurnsEach} locks at once.";
                else if (Mine.GiveUpAt <= Environment.TickCount64 && At != null && (At.Inside.Count >= At.Places || At.Waiting.Exists(Each => MayTakeTurns(Each.From)))) Wrong = "It is in use."; // asked not to wait
                else
                {
                    if (At == null) Rooms[Name] = At = new Room { Places = Places };

                    At.Waiting.Add(Mine);
                }
            }

            if (Wrong != null) { Mine.Reply(false, Wrong, null); return; }

            LetIn();

            if (Mine.From.IsClosed) LeaveTurns(Each => Each.From == Mine.From, null, false);
        }

        internal static void FreeTurn(NexusConnection From, string Ticket)
        {
            if (!string.IsNullOrEmpty(Ticket)) LeaveTurns(Each => Each.From == From && Each.Ticket == Ticket, null, false);
        }

        /// <summary>Takes out those that wait (they hear why, if a reason is given) and those whose turn it is (they are told that it is over, if they should be).</summary>
        internal static void LeaveTurns(Func<Turn, bool> Which, string Why, bool TellInside)
        {
            List<Turn> Waited = new List<Turn>(), Had = new List<Turn>();

            lock (TurnLock)
                foreach (Room Each in Rooms.Values)
                {
                    Waited.AddRange(Each.Waiting.Where(Which));
                    Had.AddRange(Each.Inside.Where(Which));
                    Each.Waiting.RemoveAll(Waited.Contains);
                    Each.Inside.RemoveAll(Had.Contains);
                }

            if (Waited.Count + Had.Count == 0) return;

            if (Why != null) foreach (Turn Each in Waited) Each.Reply(false, Why, null);
            if (TellInside) foreach (Turn Each in Had) Each.From.Send("hive:turnover " + Each.Ticket);

            LetIn();
        }

        private static void LetIn()
        {
            List<Turn> Go = new List<Turn>();

            lock (TurnLock)
                foreach ((string Name, Room At) in Rooms.ToList())
                {
                    while (At.Inside.Count < At.Places && At.Waiting.Find(Each => MayTakeTurns(Each.From)) is Turn Next)
                    {
                        Next.Ticket = Guid.NewGuid().ToString("N");
                        Next.GiveUpAt = null;

                        At.Waiting.Remove(Next);
                        At.Inside.Add(Next);
                        Go.Add(Next);
                    }

                    if (At.Inside.Count + At.Waiting.Count == 0) Rooms.Remove(Name);
                }

            foreach (Turn Each in Go) Each.Reply(true, null, new Dictionary<string, object> { ["Turn"] = Each.Ticket });
        }

        #endregion

        /// <summary>One of its switches was turned on, or its connection ended: that can change whose turn it is.</summary>
        internal static void TurnsChanged(NexusConnection Ended)
        {
            if (Ended != null)
            {
                LeaveLeader(Ended, null);
                LeaveTurns(Each => Each.From == Ended, null, false);
            }
            else
            {
                ChooseLeaders(null, false);
                LetIn();
            }
        }

        // Called every 2 seconds
        private static void SweepTurns()
        {
            long Tick = Environment.TickCount64;
            HashSet<NexusConnection> Quiet;

            lock (TurnLock)
            {
                DateTime Now = DateTime.Now;

                // The PC slept or its clock was changed: nobody is to blame for the silence, and some take longer than others to go on
                if ((Now - LastTurnSweep).TotalSeconds > 10) JudgeFrom = Tick + SilentSeconds * 1000;

                LastTurnSweep = Now;

                if (Teams.Count + Rooms.Count == 0) { Silent.Clear(); return; }

                Quiet = Teams.Values.SelectMany(Each => Each.Members.Select(One => One.From)).Concat(Rooms.Values.SelectMany(Each => Each.Inside.Concat(Each.Waiting).Select(One => One.From)))
                    .Where(Each => !ContextList.TryGetValue(Each, out ControlledAccount Account) || (!IsAlive(Account, Now) && (Tick >= JudgeFrom || Silent.Contains(Each)))).ToHashSet();

                Silent = Quiet;
            }

            ChooseLeaders(null, true);

            LeaveTurns(Each => Each.GiveUpAt <= Tick, "It did not come free in time.", false);
            LeaveTurns(Each => !Each.Who.InHive, "This account may not work with other accounts any more.", true);
            LeaveTurns(Each => Each.Ticket != null && Quiet.Contains(Each.From), null, true); // one that froze would keep the others waiting for ever
            LetIn();
        }
    }
}
