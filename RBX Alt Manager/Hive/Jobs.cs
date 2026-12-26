using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Hive
{
    // Hive.Jobs: lists of work that accounts share out between them. A job is with one account at a time. When that account
    // crashes, disconnects for too long or runs out of time, the job goes back to the front of its list for another one.
    // A job may have to wait before it can be taken: for a time, or until other jobs are done. One that repeats comes back after it is over.
    public partial class ControlledAccount
    {
        /// <summary>Handles a "Hive.Jobs.*" command. Returns false when the name is not one.</summary>
        private bool HandleJobs(string Name, Func<string, string> Value, HiveConnection From, Action<bool, string, Dictionary<string, object>> Reply)
        {
            if (!Name.StartsWith("Hive.Jobs.", StringComparison.Ordinal)) return false;
            if (Program.Closed) return true; // it may not be saved any more. Without an answer the script says it again after the restart

            double Number(string Key, double Most = HiveServer.MaxJobSeconds) => double.TryParse(Value(Key), NumberStyles.Float, CultureInfo.InvariantCulture, out double Read) && Read > 0 ? Math.Min(Read, Most) : 0;

            switch (Name)
            {
                case "Hive.Jobs.Add":
                case "Hive.Jobs.Take":
                case "Hive.Jobs.Count":
                case "Hive.Jobs.Clear":
                {
                    string Queue = Value("Queue"), Data = Value("Data"), Once = Value("Once");
                    string Wrong = HiveServer.NameProblem(Queue, "The queue's name")
                        ?? (Data == null ? null : HiveJson.Problem(Data))
                        ?? (Once == null ? null : HiveServer.NameProblem(Once, "The name in Once"))
                        // Both are kept while the account waits, the token for as long as it has the job
                        ?? (Name == "Hive.Jobs.Take" && (Value("Token")?.Length > HiveServer.MaxNameLength || Value("Id")?.Length > HiveServer.MaxNameLength) ? $"Token and Id may have at most {HiveServer.MaxNameLength} characters." : null);

                    if (Name == "Hive.Jobs.Add")
                    {
                        List<long> After = null;

                        Wrong ??= HiveServer.ReadJobIds(Value("After"), out After);

                        if (Wrong != null) Reply(false, Wrong, null);
                        else HiveServer.AddJob(this, new HiveServer.Job
                        {
                            Queue = Queue,
                            Data = Data,
                            Once = Once,
                            Tries = Number("Tries") is double Tries && Tries >= 1 ? (int)Math.Min(Tries, 100) : 3,
                            Priority = double.TryParse(Value("Priority"), NumberStyles.Float, CultureInfo.InvariantCulture, out double Priority) && !double.IsNaN(Priority) ? (int)Math.Clamp(Priority, -1000, 1000) : 0,
                            NotBefore = Number("In", HiveServer.MaxJobWait) is double In && In > 0 ? DateTime.UtcNow.AddSeconds(In) : null,
                            Every = Number("Every", HiveServer.MaxJobWait) is double Every && Every > 0 ? Math.Max(1, Every) : 0,
                            After = After
                        }, Reply);
                    }
                    else if (Wrong != null) Reply(false, Wrong, null);
                    else if (Name == "Hive.Jobs.Take") HiveServer.TakeJob(this, From, Queue, Value("Token"), Number("Wait"), Number("Seconds"), Reply);
                    else if (Name == "Hive.Jobs.Count") HiveServer.CountJobs(Queue, Reply);
                    else Reply(true, null, new Dictionary<string, object> { ["Count"] = HiveServer.ClearJobs(Queue) });

                    return true;
                }

                case "Hive.Jobs.Remove":
                {
                    if (long.TryParse(Value("Job"), NumberStyles.None, CultureInfo.InvariantCulture, out long Which)) Reply(true, null, new Dictionary<string, object> { ["Removed"] = HiveServer.RemoveJob(Which) });
                    else Reply(false, "Job must be what Hive.Jobs:Add returned.", null);

                    return true;
                }

                case "Hive.Jobs.Cancel": HiveServer.CancelTake(this, From, Value("Token")); return true;
                case "Hive.Jobs.Mine": HiveServer.JobsOf(this, From, Reply); return true;

                case "Hive.Jobs.Done":
                case "Hive.Jobs.Fail":
                case "Hive.Jobs.Keep":
                {
                    if (!long.TryParse(Value("Job"), NumberStyles.None, CultureInfo.InvariantCulture, out long Job) || !int.TryParse(Value("Turn"), NumberStyles.None, CultureInfo.InvariantCulture, out int Turn)) { Reply(false, "Job and Turn are needed.", null); return true; }

                    if (Name == "Hive.Jobs.Keep") { HiveServer.KeepJob(this, From, Job, Turn, Reply); return true; }

                    bool Done = Name == "Hive.Jobs.Done";
                    string Result = Done ? Value("Result") : null, Reason = Value("Reason") ?? "no reason given";
                    string Wrong = Result == null ? null : HiveJson.Problem(Result);

                    if (Wrong != null) Reply(false, Wrong, null);
                    else HiveServer.FinishJob(this, Job, Turn, Done, Result, Reason.Length > 1000 ? Reason.Substring(0, 1000) : Reason, Reply);

                    return true;
                }

                default: return false;
            }
        }
    }

    public static partial class HiveServer
    {
        internal const double MaxJobSeconds = 24 * 60 * 60, MaxJobWait = 30 * MaxJobSeconds;

        private const int MaxJobs = 10000, MaxAfter = 50, MaxHeldEach = 100, MaxTakesEach = 20;
        private const long MaxJobBytes = 8 * 1024 * 1024;

        internal sealed class Job
        {
            [JsonProperty("Id")] public long Number;
            public string Queue, Data, Once, AddedBy;
            public int Tries;     // how many more times it may be handed out
            public int Turn;      // how many times it was; an account that lost it and comes back late has an older number
            public string TakenBy; // null while it waits
            public double Seconds; // how long an account may take, 0 = as long as it likes
            public int Priority;   // the highest is handed out first
            public DateTime? NotBefore; // UTC
            public List<long> After;    // the jobs that have to be done first; null when there are none (any more)
            public double Every;        // it comes back this many seconds after it is over, 0 = it does not
            public int TriesEach;       // how many tries it has then

            [JsonIgnore] public string Token; // which Take it was handed to
            [JsonIgnore] public HiveConnection Holder; // null after a restart, until its account says it still has it
            [JsonIgnore] public DateTime? Gone, Due;    // since when its account is away; when its time is up
            [JsonIgnore] public LinkedListNode<Job> Place; // in its list, while it waits

            public long Size() => (Queue.Length + (long)(Data?.Length ?? 0) + (Once?.Length ?? 0)) * sizeof(char) + 200 + AfterSize;

            [JsonIgnore] public int AfterSize; // as it was at first, so it takes away what it added
        }

        private sealed class JobTaker
        {
            public ControlledAccount Account;
            public HiveConnection From;
            public string Queue, Token;
            public double Seconds;
            public DateTime Until;
            public Action<bool, string, Dictionary<string, object>> Reply;
        }

        private sealed class JobQueue
        {
            public readonly LinkedList<Job> Waiting = new LinkedList<Job>(); // the highest priority first
            public readonly HashSet<Job> Later = new HashSet<Job>(); // those that cannot be taken yet
            public readonly LinkedList<JobTaker> Takers = new LinkedList<JobTaker>(); // only while nothing is waiting
            public int Taken;
        }

        // Everything here is under JobLock. Answers are only put in a connection's own outgoing list there, never waited for;
        // HiveLock and Accounts are not taken inside it.
        private static readonly object JobLock = new object();
        private static readonly Dictionary<long, Job> Jobs = new Dictionary<long, Job>();
        private static readonly Dictionary<string, JobQueue> JobQueues = new Dictionary<string, JobQueue>(StringComparer.Ordinal);
        private static readonly Dictionary<(string Queue, string Once), Job> OnceJobs = new Dictionary<(string, string), Job>();
        private static readonly HashSet<Job> TakenJobs = new HashSet<Job>(), TimedJobs = new HashSet<Job>(); // TimedJobs: those of Later that wait for a time
        private static readonly Dictionary<long, HashSet<Job>> WaitingFor = new Dictionary<long, HashSet<Job>>(); // by job: those that can only be taken after it
        private static readonly Dictionary<string, int> HeldBy = new Dictionary<string, int>(StringComparer.Ordinal); // how many of those each account has
        private static long LastJob = DateTime.UtcNow.Ticks, JobBytes;
        private static bool JobsLoaded;
        private static DateTime LastJobSweep = DateTime.MaxValue;

        #region Commands

        private static JobQueue QueueOf(string Name)
        {
            if (!JobQueues.TryGetValue(Name, out JobQueue Found)) JobQueues[Name] = Found = new JobQueue();

            return Found;
        }

        // A list nobody uses any more is not kept: scripts may make up a new name for every round
        private static void DropIfEmpty(string Name)
        {
            if (JobQueues.TryGetValue(Name, out JobQueue Found) && Found.Waiting.Count == 0 && Found.Later.Count == 0 && Found.Takers.Count == 0 && Found.Taken == 0) JobQueues.Remove(Name);
        }

        private static string IdText(long Id) => Id.ToString(CultureInfo.InvariantCulture); // as text: too long for a script's number

        private static Dictionary<string, object> DescribeJob(Job Which)
        {
            Dictionary<string, object> About = new Dictionary<string, object> { ["Job"] = IdText(Which.Number), ["Turn"] = Which.Turn, ["Queue"] = Which.Queue, ["AddedBy"] = Which.AddedBy };

            if (Which.Data != null) About["Data"] = new JRaw(Which.Data);

            return About;
        }

        /// <summary>The jobs in the option After, with commas between them. Returns what is wrong with it, or null.</summary>
        internal static string ReadJobIds(string Text, out List<long> Ids)
        {
            Ids = null;

            if (string.IsNullOrEmpty(Text)) return null;

            string[] Parts = Text.Length > MaxAfter * 21 ? null : Text.Split(',');

            if (Parts == null || Parts.Length > MaxAfter) return $"A job can wait for at most {MaxAfter} others.";

            Ids = new List<long>();

            foreach (string Each in Parts)
                if (long.TryParse(Each, NumberStyles.None, CultureInfo.InvariantCulture, out long Id)) Ids.Add(Id);
                else return "After must be what Hive.Jobs:Add returned, or a list of those.";

            return null;
        }

        internal static void AddJob(ControlledAccount By, Job New, Action<bool, string, Dictionary<string, object>> Reply)
        {
            lock (JobLock)
            {
                if (New.Once != null && OnceJobs.TryGetValue((New.Queue, New.Once), out Job There))
                {
                    // Its queue was cleared while an account was at it, or it did not repeat before: it comes back from now on
                    if (There.TakenBy != null && There.Every == 0 && New.Every > 0)
                    {
                        There.Every = New.Every;
                        WriteDown(There, false);
                        JobFile.Changed();
                    }

                    Reply(true, null, new Dictionary<string, object> { ["Job"] = IdText(There.Number), ["Existed"] = true });
                    return;
                }

                New.Number = LastJob + 1;
                New.AddedBy = By.Username;
                New.TriesEach = New.Tries;
                New.After = New.After?.Where(Jobs.ContainsKey).Distinct().ToList(); // the others are over already

                if (New.After?.Count == 0) New.After = null;

                New.AfterSize = (New.After?.Count ?? 0) * 100;

                if (Jobs.Count >= MaxJobs) { Reply(false, $"There are already {MaxJobs} jobs.", null); return; }
                if (JobBytes + New.Size() > MaxJobBytes) { Reply(false, $"There is no room for more jobs ({MaxJobBytes / 1024 / 1024} MB in all).", null); return; }

                LastJob++;
                Keep(New);
                bool Kept = WriteDown(New, true);
                if (!PutOff(New)) Offer(New, false);

                Reply(true, Kept ? null : NotKept, new Dictionary<string, object> { ["Job"] = IdText(New.Number) });
                JobFile.Changed();
            }

            Touch();
        }

        // Call inside JobLock.
        private static void Keep(Job New)
        {
            Jobs[New.Number] = New;
            JobBytes += New.Size();

            if (New.Once != null) OnceJobs[(New.Queue, New.Once)] = New;
        }

        // Call inside JobLock, once TakenBy is set.
        private static void AddTaken(Job Which)
        {
            TakenJobs.Add(Which);
            QueueOf(Which.Queue).Taken++;
            HeldBy[Which.TakenBy] = HeldBy.GetValueOrDefault(Which.TakenBy) + 1;
        }

        // Call inside JobLock, while TakenBy is still set.
        private static void RemoveTaken(Job Which)
        {
            if (!TakenJobs.Remove(Which)) return;

            QueueOf(Which.Queue).Taken--;

            if (--HeldBy[Which.TakenBy] == 0) HeldBy.Remove(Which.TakenBy);
        }

        // Call inside JobLock. The job is over, whichever way.
        private static bool Forget(Job Old)
        {
            if (!Jobs.Remove(Old.Number)) return true;

            bool Kept = JobFile.Changes.Add(JsonConvert.SerializeObject(new JobChange { Number = Old.Number, Gone = true }));

            JobBytes -= Old.Size();

            if (Old.Once != null) OnceJobs.Remove((Old.Queue, Old.Once));

            JobQueue Queue = QueueOf(Old.Queue);

            if (Old.Place != null) { Queue.Waiting.Remove(Old.Place); Old.Place = null; }
            TakeFromLater(Old);
            RemoveTaken(Old);

            DropIfEmpty(Old.Queue);

            return Kept;
        }

        // Call inside JobLock. To whoever has waited longest, or into the list.
        private static void Offer(Job Free, bool First)
        {
            JobQueue Queue = QueueOf(Free.Queue);

            while (Queue.Takers.First is LinkedListNode<JobTaker> Next)
            {
                Queue.Takers.RemoveFirst();

                if (Next.Value.From.IsClosed || !Next.Value.Account.InHive) { Next.Value.Reply(false, "This account may no longer take jobs.", null); continue; }

                Hand(Free, Next.Value);
                return;
            }

            PlaceInLine(Queue, Free, First);

            if (First) WriteDown(Free, false, true); // a new one is written down already, and stands at the end
        }

        // Call inside JobLock. Before or behind the others of the same priority.
        private static void PlaceInLine(JobQueue Queue, Job Free, bool First)
        {
            LinkedListNode<Job> At;

            if (First)
            {
                for (At = Queue.Waiting.First; At?.Value.Priority > Free.Priority; At = At.Next) { }

                Free.Place = At == null ? Queue.Waiting.AddLast(Free) : Queue.Waiting.AddBefore(At, Free);
            }
            else
            {
                for (At = Queue.Waiting.Last; At?.Value.Priority < Free.Priority; At = At.Previous) { }

                Free.Place = At == null ? Queue.Waiting.AddFirst(Free) : Queue.Waiting.AddAfter(At, Free);
            }
        }

        // Call inside JobLock. False when it can be taken right away.
        private static bool PutOff(Job Which)
        {
            if (Which.NotBefore == null && Which.After == null) return false;

            QueueOf(Which.Queue).Later.Add(Which);

            if (Which.NotBefore != null) TimedJobs.Add(Which);

            foreach (long Id in Which.After ?? Enumerable.Empty<long>())
            {
                if (!WaitingFor.TryGetValue(Id, out HashSet<Job> Those)) WaitingFor[Id] = Those = new HashSet<Job>();

                Those.Add(Which);
            }

            return true;
        }

        // Call inside JobLock.
        private static void TakeFromLater(Job Which)
        {
            if (!QueueOf(Which.Queue).Later.Remove(Which)) return;

            TimedJobs.Remove(Which);

            foreach (long Id in Which.After ?? Enumerable.Empty<long>())
                if (WaitingFor.TryGetValue(Id, out HashSet<Job> Those) && Those.Remove(Which) && Those.Count == 0) WaitingFor.Remove(Id);
        }

        // Call inside JobLock, once something it waited for is over.
        private static void OfferIfReady(Job Which)
        {
            if (Which.NotBefore != null || Which.After != null) return;

            TakeFromLater(Which);
            WriteDown(Which, false);
            Offer(Which, false);
        }

        // Call inside JobLock. This one is done: those that waited for it wait for one less.
        private static void ReleaseAfter(long Id)
        {
            if (!WaitingFor.Remove(Id, out HashSet<Job> Those)) return;

            foreach (Job Each in Those.OrderByDescending(Each => Each.Priority).ThenBy(Each => Each.Number)) // in the order they are handed out: somebody may wait for one
            {
                Each.After.Remove(Id);

                if (Each.After.Count == 0) Each.After = null;

                if (Each.After == null && Each.NotBefore == null) OfferIfReady(Each);
                else if (Jobs.ContainsKey(Id)) WriteDown(Each, false); // one that is gone is not waited for after a restart anyway, and the list can be long
            }
        }

        // Call inside JobLock. It repeats and this round is over, done or not: it waits for the next one.
        private static bool NextRound(Job Which)
        {
            RemoveTaken(Which);

            Which.TakenBy = null;
            Which.Holder = null;
            Which.Token = null;
            Which.Gone = Which.Due = null;
            Which.Tries = Which.TriesEach;
            Which.NotBefore = DateTime.UtcNow.AddSeconds(Which.Every);

            PutOff(Which);

            return WriteDown(Which, false);
        }

        // Call inside JobLock. It will not be done, and so neither will those that wait for it. Returns how many of those there were.
        // Not one inside the other: a chain of them can be thousands long.
        private static int GiveUp(Job Lost, string Reason)
        {
            if (!Jobs.ContainsKey(Lost.Number)) return 0;

            List<Job> Over = new List<Job> { Lost };
            HashSet<Job> Known = new HashSet<Job> { Lost }; // one can wait for two of them

            for (int i = 0; i < Over.Count; i++)
                if (WaitingFor.TryGetValue(Over[i].Number, out HashSet<Job> Those)) Over.AddRange(Those.Where(Known.Add));

            // The last first: one that is gone counts as done, so if the app ends in between, what waited for it may not be there still
            for (int i = Over.Count - 1; i >= 0; i--) Forget(Over[i]);

            if (Reason != null) TellAdder(Lost, false, null, Reason);

            foreach (Job Each in Over.Skip(1)) TellAdder(Each, false, null, "a job it waited for was not done");

            return Over.Count - 1;
        }

        // Call inside JobLock.
        private static void Hand(Job Free, JobTaker To)
        {
            Free.TakenBy = To.Account.Username;
            Free.Holder = To.From;
            Free.Token = To.Token;
            Free.Gone = null;
            Free.Seconds = To.Seconds;
            Free.Due = To.Seconds > 0 ? DateTime.UtcNow.AddSeconds(To.Seconds) : null;
            Free.Turn++;
            Free.Tries--;

            AddTaken(Free);
            WriteDown(Free, false);

            Dictionary<string, object> About = DescribeJob(Free);

            if (To.Token != null) About["Token"] = To.Token; // to give it back with, when the script that waited is gone

            To.Reply(true, null, About);
        }

        internal static void TakeJob(ControlledAccount Who, HiveConnection From, string Queue, string Token, double Wait, double Seconds, Action<bool, string, Dictionary<string, object>> Reply)
        {
            lock (JobLock)
            {
                string Refused = From == null || From.IsClosed ? "Not connected."
                    : HeldBy.GetValueOrDefault(Who.Username) >= MaxHeldEach ? $"This account already has {MaxHeldEach} jobs. Finish some first."
                    : Wait > 0 && JobQueues.Values.Sum(Each => Each.Takers.Count(Taker => Taker.From == From)) >= MaxTakesEach ? $"This account is already waiting for a job {MaxTakesEach} times."
                    : null;

                if (Refused != null) { Reply(false, Refused, null); return; }

                JobTaker Taker = new JobTaker { Account = Who, From = From, Queue = Queue, Token = Token, Seconds = Seconds, Until = DateTime.UtcNow.AddSeconds(Wait), Reply = Reply };

                if (JobQueues.TryGetValue(Queue, out JobQueue Found) && Found.Waiting.First is LinkedListNode<Job> First)
                {
                    Found.Waiting.RemoveFirst();
                    First.Value.Place = null;
                    Hand(First.Value, Taker);
                    JobFile.Changed();
                }
                else if (Wait > 0) QueueOf(Queue).Takers.AddLast(Taker);
                else Reply(true, null, null); // nothing to do right now
            }

            Touch();
        }

        /// <summary>The script stopped waiting. If a job was on its way to it just then, that goes back as if it was never handed out.</summary>
        internal static void CancelTake(ControlledAccount Who, HiveConnection From, string Token)
        {
            if (string.IsNullOrEmpty(Token)) return;

            lock (JobLock)
            {
                if (TakenJobs.FirstOrDefault(Each => Each.Holder == From && Each.Token == Token) is Job OnItsWay)
                {
                    GiveBack(OnItsWay, null, false);
                    JobFile.Changed();
                    return;
                }

                foreach (KeyValuePair<string, JobQueue> Each in JobQueues)
                    if (Each.Value.Takers.FirstOrDefault(Taker => Taker.From == From && Taker.Token == Token) is JobTaker Mine)
                    {
                        Each.Value.Takers.Remove(Mine);
                        DropIfEmpty(Each.Key);
                        return; // the list being walked changed
                    }
            }
        }

        // Call inside JobLock. Null (and the script is told) when the job is not with this account any more.
        private static Job Held(ControlledAccount Who, long Id, int Turn, Action<bool, string, Dictionary<string, object>> Reply)
        {
            if (Jobs.TryGetValue(Id, out Job Found) && Found.TakenBy == Who.Username && Found.Turn == Turn) return Found;

            Reply(false, "This job is not with this account any more.", new Dictionary<string, object> { ["Lost"] = true });

            return null;
        }

        internal static void FinishJob(ControlledAccount Who, long Id, int Turn, bool Done, string Result, string Reason, Action<bool, string, Dictionary<string, object>> Reply)
        {
            lock (JobLock)
            {
                Job Mine = Held(Who, Id, Turn, Reply);

                if (Mine == null) return;

                bool Kept = true;

                if (Done)
                {
                    TellAdder(Mine, true, Result, null);

                    if (Mine.Every > 0)
                    {
                        ReleaseAfter(Id); // first: if the app ends in between, they would wait for the next round as well
                        Kept = NextRound(Mine);
                    }
                    else
                    {
                        Kept = Forget(Mine); // first: then nothing has to be written for those that wait for others too
                        ReleaseAfter(Id);
                    }
                }
                else GiveBack(Mine, Reason, true); // when that is not written, a crash gives it back as well

                Reply(true, Kept ? null : NotKept, null);
                JobFile.Changed();
            }

            Touch();
        }

        /// <summary>After a reconnect: the account still has this job.</summary>
        internal static void KeepJob(ControlledAccount Who, HiveConnection From, long Id, int Turn, Action<bool, string, Dictionary<string, object>> Reply)
        {
            lock (JobLock)
            {
                Job Mine = Held(Who, Id, Turn, Reply);

                if (Mine == null) return;

                Mine.Holder = From;
                Mine.Token = null; // it arrived: a Take of this script that is given up on later may have the same token
                Mine.Gone = null;
                Reply(true, null, null);
            }
        }

        /// <summary>The jobs this account has, for a script that started again (after a teleport or a rejoin). They stay with it.</summary>
        internal static void JobsOf(ControlledAccount Who, HiveConnection From, Action<bool, string, Dictionary<string, object>> Reply)
        {
            lock (JobLock)
            {
                List<Job> Mine = TakenJobs.Where(Each => Each.TakenBy == Who.Username).OrderBy(Each => Each.Number).ToList();

                foreach (Job Each in Mine) { Each.Holder = From; Each.Token = null; Each.Gone = null; } // the tokens are the last script's: this one counts from 1 again

                Reply(true, null, new Dictionary<string, object> { ["Jobs"] = Mine.Select(DescribeJob).ToList() });
            }
        }

        internal static void CountJobs(string Queue, Action<bool, string, Dictionary<string, object>> Reply)
        {
            lock (JobLock)
            {
                JobQueues.TryGetValue(Queue, out JobQueue Found);

                Reply(true, null, new Dictionary<string, object> { ["Waiting"] = Found?.Waiting.Count ?? 0, ["Taken"] = Found?.Taken ?? 0, ["Later"] = Found?.Later.Count ?? 0 });
            }
        }

        /// <summary>Forgets one job, also while an account is at it, and those that wait for it. False when it was over already.</summary>
        internal static bool RemoveJob(long Id)
        {
            lock (JobLock)
            {
                if (!Jobs.TryGetValue(Id, out Job Found)) return false;
                if (Found.TakenBy != null) TellHolder(Found, "This job was removed.");

                GiveUp(Found, null);
                JobFile.Changed();
            }

            Touch();

            return true;
        }

        /// <summary>Forgets the jobs of a list that nobody has taken yet; with null those of every list, and the taken ones too.</summary>
        public static int ClearJobs(string Queue = null)
        {
            int Cleared;

            lock (JobLock)
            {
                List<Job> Old = Queue == null ? Jobs.Values.ToList() : JobQueues.TryGetValue(Queue, out JobQueue Found) ? Found.Waiting.Concat(Found.Later).ToList() : new List<Job>();

                foreach (Job Each in Old)
                {
                    if (Each.TakenBy != null) TellHolder(Each, "The jobs were cleared in Account Control.");

                    GiveUp(Each, null); // those that wait for it in another list go too
                }

                // One that repeats and is being done now does not come back
                if (Queue != null)
                    foreach (Job Each in TakenJobs)
                        if (Each.Queue == Queue && Each.Every > 0) { Each.Every = 0; WriteDown(Each, false); }

                Cleared = Old.Count;

                if (Cleared > 0) JobFile.Changed();
            }

            Touch();

            return Cleared;
        }

        /// <summary>For the Teamwork tab: how many jobs can be taken, how many are being done and how many cannot be taken yet.</summary>
        public static (int Waiting, int Taken, int Later) JobTotals()
        {
            lock (JobLock)
            {
                int Later = JobQueues.Values.Sum(Each => Each.Later.Count);

                return (Jobs.Count - TakenJobs.Count - Later, TakenJobs.Count, Later);
            }
        }

        #endregion

        #region Going back

        // Call inside JobLock. The account did not finish it: back to the front of its list, or given up on.
        private static void GiveBack(Job Lost, string Reason, bool CostsATry)
        {
            RemoveTaken(Lost);

            Lost.TakenBy = null;
            Lost.Holder = null;
            Lost.Gone = Lost.Due = null;

            if (!CostsATry) Lost.Tries++;

            if (Lost.Tries > 0) Offer(Lost, true);
            else
            {
                int Others = 0;

                if (Lost.Every > 0)
                {
                    TellAdder(Lost, false, null, Reason);
                    NextRound(Lost);
                }
                else Others = GiveUp(Lost, Reason);

                Note(Flat($"A job in {Lost.Queue} was given up on: {Shorten(Reason)}{(Lost.Every > 0 ? ". It comes back later." : Others > 0 ? $". {Others} that waited for it went too." : "")}"));
            }
        }
        // One line in the activity list, whatever a script put in it: these characters start a new one there, which could look like Account Control's own
        private static string Flat(string Text) => string.Concat(Text.Select(Each => char.IsControl(Each) || Each == '\u2028' || Each == '\u2029' ? ' ' : Each));

        private static void TellHolder(Job Lost, string Reason) =>
            Lost.Holder?.Send("hive:job " + JsonConvert.SerializeObject(new Dictionary<string, object> { ["Lost"] = IdText(Lost.Number), ["Turn"] = Lost.Turn, ["Reason"] = Reason }));

        // Whoever added it hears how it ended, if it is connected. Found through the connections: JobLock may not wait for Accounts.
        private static void TellAdder(Job Over, bool Ok, string Result, string Reason)
        {
            HiveConnection To = ContextList.FirstOrDefault(Each => !Each.Key.IsClosed && Each.Value.Username == Over.AddedBy && Each.Value.InHive).Key;

            if (To == null) return;

            Dictionary<string, object> About = DescribeJob(Over);

            About["Finished"] = true;
            About["Ok"] = Ok;

            if (Over.TakenBy != null) About["By"] = Over.TakenBy;
            if (Result != null) About["Result"] = new JRaw(Result);
            if (Reason != null) About["Reason"] = Reason;

            To.Send("hive:job " + JsonConvert.SerializeObject(About));
        }

        // A connection ended: its waiting takes are over, and its jobs have the grace time to be claimed back.
        private static void JobsConnectionEnded(HiveConnection Ended)
        {
            lock (JobLock)
            {
                foreach (KeyValuePair<string, JobQueue> Each in JobQueues.Where(Each => Each.Value.Takers.Any(Taker => Taker.From == Ended)).ToList())
                {
                    for (LinkedListNode<JobTaker> At = Each.Value.Takers.First, Next; At != null; At = Next)
                    {
                        Next = At.Next;

                        if (At.Value.From == Ended) Each.Value.Takers.Remove(At);
                    }

                    DropIfEmpty(Each.Key);
                }

                foreach (Job Each in TakenJobs)
                    if (Each.Holder == Ended) { Each.Holder = null; Each.Gone = DateTime.UtcNow; }
            }
        }

        // Every 2 seconds: takes that waited long enough, and jobs whose account is gone, frozen, too slow or not allowed any more.
        private static void SweepJobs(ControlledAccount[] All)
        {
            DateTime Now = DateTime.UtcNow;
            int Grace = LockGraceSeconds;
            bool Changed = false;
            Dictionary<string, ControlledAccount> Owners = null;

            lock (JobLock)
            {
                TimeSpan Gap = Now - LastJobSweep;

                LastJobSweep = Now;

                // The PC slept or the app stalled: nobody is to blame for the time that passed (see SweepLocks). What was noted
                // after that, but before this sweep, did not have to wait: never more than the usual time from now
                if (Gap.TotalSeconds > 10 && Gap.TotalDays < 3650)
                {
                    foreach (Job Each in TakenJobs)
                    {
                        if (Each.Gone is DateTime Gone) Each.Gone = Earlier(Gone + Gap, Now.AddSeconds(Math.Max(0, RestoreGraceSeconds - Grace)));
                        if (Each.Due is DateTime Due) Each.Due = Earlier(Due + Gap, Now.AddSeconds(Each.Seconds));
                    }

                    return;
                }

                foreach (string Name in JobQueues.Where(Each => Each.Value.Takers.Count > 0).Select(Each => Each.Key).ToList())
                {
                    LinkedList<JobTaker> Takers = JobQueues[Name].Takers;

                    for (LinkedListNode<JobTaker> At = Takers.First, Next; At != null; At = Next)
                    {
                        Next = At.Next;

                        if (At.Value.Until > Now) continue;

                        Takers.Remove(At);
                        At.Value.Reply(true, null, null);
                    }

                    DropIfEmpty(Name);
                }

                foreach (Job Each in TimedJobs.Where(Each => Each.NotBefore <= Now).OrderByDescending(Each => Each.Priority).ThenBy(Each => Each.NotBefore).ToList())
                {
                    Each.NotBefore = null;
                    TimedJobs.Remove(Each);
                    OfferIfReady(Each);
                    Changed = true;
                }

                if (TakenJobs.Count > 0) Owners = All.GroupBy(Each => Each.Username).ToDictionary(Each => Each.Key, Each => Each.First());

                foreach (Job Each in TakenJobs.ToList())
                {
                    Owners.TryGetValue(Each.TakenBy, out ControlledAccount Owner);

                    string Reason = null;
                    bool Allowed = Owner?.InHive == true;

                    // A connection that is still open but says nothing any more is a frozen or crashed client
                    if (Each.Holder != null && Allowed && IsAlive(Owner, DateTime.Now)) Each.Gone = null;
                    else Each.Gone ??= Now;

                    if (!Allowed) Reason = $"{Each.TakenBy} may no longer work with other accounts";
                    else if (Each.Due <= Now) Reason = $"{Each.TakenBy} ran out of time";
                    else if (Each.Gone is DateTime Gone && (Now - Gone).TotalSeconds >= Grace) Reason = $"{Each.TakenBy} disconnected";

                    if (Reason == null) continue;

                    TellHolder(Each, Reason);
                    GiveBack(Each, Reason, Allowed);
                    Changed = true;
                }

                if (Changed) JobFile.Changed();
            }

            if (Changed) Touch();
        }

        private static DateTime Earlier(DateTime One, DateTime Other) => One < Other ? One : Other;

        private static void StartJobs()
        {
            int Grace = LockGraceSeconds;

            LoadJobs();

            lock (JobLock)
            {
                LastJobSweep = DateTime.UtcNow;

                // Whoever had a job has at least half a minute to connect again, as with the locks
                foreach (Job Each in TakenJobs)
                {
                    Each.Holder = null;
                    Each.Gone = LastJobSweep.AddSeconds(Math.Max(0, RestoreGraceSeconds - Grace));
                    Each.Due = Each.Seconds > 0 ? LastJobSweep.AddSeconds(Each.Seconds) : null;
                }
            }
        }

        private static void StopJobs()
        {
            lock (JobLock)
                foreach (string Name in JobQueues.Keys.ToList())
                {
                    foreach (JobTaker Each in JobQueues[Name].Takers) Each.Reply(false, "Account Control was stopped.", null);

                    JobQueues[Name].Takers.Clear();
                    DropIfEmpty(Name);
                }
        }

        #endregion

        #region The file

        // What became of a job, for the changes beside the file (see ChangeLog): a new one whole, otherwise only what changes
        private sealed class JobChange
        {
            [JsonProperty("Id")] public long Number;
            public Job New;
            public string TakenBy;
            public int Tries, Turn;
            public double Seconds, Every;
            public DateTime? NotBefore;
            public List<long> After;
            public bool First, Gone; // First: back in front of its list
        }

        // Call inside JobLock, before anyone is told of it: what an account was told has to be so after a crash as well.
        private static bool WriteDown(Job Which, bool New, bool First = false) =>
            JobFile.Changes.Add(JsonConvert.SerializeObject(New ? new JobChange { Number = Which.Number, New = Which }
                : new JobChange { Number = Which.Number, TakenBy = Which.TakenBy, Tries = Which.Tries, Turn = Which.Turn, Seconds = Which.Seconds, Every = Which.Every, NotBefore = Which.NotBefore, After = Which.After, First = First }, ShortJson));

        private static readonly JsonSerializerSettings ShortJson = new JsonSerializerSettings { DefaultValueHandling = DefaultValueHandling.Ignore };

        // The jobs of the file with every later change made to them, those that wait in the order they are handed out.
        private static List<Job> SavedJobs()
        {
            LinkedList<Job> Order = new LinkedList<Job>();
            Dictionary<long, LinkedListNode<Job>> ById = new Dictionary<long, LinkedListNode<Job>>();

            foreach (Job Each in JobFile.Read<List<Job>>() ?? new List<Job>())
                if (Each != null) ById.TryAdd(Each.Number, Order.AddLast(Each));

            int Found = 0;

            foreach (string Line in JobFile.Changes.Read())
            {
                JobChange Change = null;

                try { Change = JsonConvert.DeserializeObject<JobChange>(Line); } catch (JsonException) { } // cut off: the PC went off while it was written

                if (Change == null) continue;

                Found++;
                ById.Remove(Change.Number, out LinkedListNode<Job> At);

                if (At != null) Order.Remove(At);
                if (Change.Gone || (Change.New == null && At == null)) continue; // over: the file is from after that, or the last change says so

                Job Now = Change.New ?? At.Value;

                if (Change.New == null) (Now.TakenBy, Now.Tries, Now.Turn, Now.Seconds, Now.Every, Now.NotBefore, Now.After) = (Change.TakenBy, Change.Tries, Change.Turn, Change.Seconds, Change.Every, Change.NotBefore, Change.After);

                ById[Now.Number] = Change.First ? Order.AddFirst(Now) : Order.AddLast(Now);
            }

            if (Found > 0)
            {
                Program.Logger.Info($"Account Control: {Found} change(s) of the jobs were not in their file yet and were made again");
                JobFile.Changed();
            }

            return Order.ToList();
        }

        private static readonly LateFile JobFile = new LateFile(Path.Combine(Program.DataFolder, "AccountControlJobs.json"), "the Account Control jobs", Target =>
        {
            List<Job> Now;
            long UpTo;

            // In the order they are handed out. The copies are of the few fields only; the data's text is shared.
            lock (JobLock)
            {
                UpTo = JobFile.Changes.Cut();
                Now = TakenJobs.OrderBy(Each => Each.Number).Concat(JobQueues.Values.SelectMany(Each => Each.Waiting.Concat(Each.Later.OrderBy(One => One.Number))))
                    .Select(Each => new Job { Number = Each.Number, Queue = Each.Queue, Data = Each.Data, Once = Each.Once, AddedBy = Each.AddedBy, Tries = Each.Tries, Turn = Each.Turn, TakenBy = Each.TakenBy, Seconds = Each.Seconds, Priority = Each.Priority, NotBefore = Each.NotBefore, After = Each.After?.ToList(), Every = Each.Every, TriesEach = Each.TriesEach }).ToList();
            }

            Newtonsoft.Json.JsonSerializer.CreateDefault().Serialize(Target, Now);

            return () => { lock (JobLock) JobFile.Changes.Drop(UpTo); };
        }, () => JobBytes);

        private static void LoadJobs()
        {
            lock (JobLock)
            {
                if (JobsLoaded) return;

                JobsLoaded = true;

                foreach (Job Each in SavedJobs())
                {
                    if (Each == null || Each.Number <= 0 || NameProblem(Each.Queue, "") != null || (Each.Data != null && HiveJson.Problem(Each.Data) != null) || Jobs.ContainsKey(Each.Number)) continue;
                    if (!(Each.Seconds >= 0 && Each.Seconds <= MaxJobSeconds)) continue; // a time that cannot be added to a date would keep Account Control from starting
                    if (!(Each.Every >= 0 && Each.Every <= MaxJobWait)) Each.Every = 0;
                    if (Each.TriesEach < 1) Each.TriesEach = 3;

                    Each.AfterSize = (Each.After?.Count ?? 0) * 100;

                    if (Jobs.Count >= MaxJobs || JobBytes + Each.Size() > MaxJobBytes) break;

                    Keep(Each);
                    LastJob = Math.Max(LastJob, Each.Number);

                }

                // Now that all are known: whatever one waits for and is not there any more was done
                foreach (Job Each in Jobs.Values)
                {
                    Each.After = Each.After?.Where(Id => Id != Each.Number && Jobs.ContainsKey(Id)).Distinct().ToList();

                    if (Each.After?.Count == 0) Each.After = null;
                    if (Each.NotBefore?.ToUniversalTime() is DateTime Until) Each.NotBefore = Earlier(Until, DateTime.UtcNow.AddSeconds(MaxJobWait));

                    if (Each.TakenBy != null) AddTaken(Each);
                    else if (!PutOff(Each)) PlaceInLine(QueueOf(Each.Queue), Each, false);
                }
            }
        }

        #endregion
    }

    /// <summary>A file that is written a moment after what is in it changed, off the thread that changed it, and never half. What changes until then is in <see cref="Changes"/>.</summary>
    internal sealed class LateFile
    {
        private const int DelayMs = 1000, MaxDelayMs = 20000, TryAgainMs = 10000;
        private const long BytesPerSecond = 512 * 1024; // a large file written every second would wear the disk out

        private readonly string FilePath, What;
        private readonly Func<TextWriter, Action> Write;
        private readonly object Writing = new object(); // Write may take other locks inside it; Changed never waits for it
        private readonly Func<long> Size;
        private int Unsaved;
        private bool NotRead; // the file is still the one that could not be read
        private long Planned = long.MaxValue; // when the next save is, on TickCount64

        /// <summary>For whoever changes something to write that down at once, under the lock that Write takes too.</summary>
        public readonly ChangeLog Changes;

        /// <param name="Write">Writes everything there is, and returns what to do once that is on the disk.</param>
        /// <param name="Size">About how many bytes there are to write now. Asked in Changed, on the thread that calls it.</param>
        public LateFile(string FilePath, string What, Func<TextWriter, Action> Write, Func<long> Size = null)
        {
            Changes = new ChangeLog(FilePath, What);
            this.Size = Size;
            this.FilePath = FilePath;
            this.What = What;
            this.Write = Write;
        }

        /// <summary>Plans a save, a second from now and later when there is a lot to write. Any number of changes until then are one save.</summary>
        public void Changed()
        {
            System.Threading.Interlocked.Exchange(ref Unsaved, 1); // before looking at Planned, as Save looks at them the other way round

            int Delay = (int)Math.Min(MaxDelayMs, DelayMs + (Size?.Invoke() ?? 0) * 1000 / BytesPerSecond);
            long Due = Environment.TickCount64 + Delay;

            // One is on its way. Only when much was taken out since then is it worth a sooner one
            if (System.Threading.Interlocked.Read(ref Planned) <= Due + DelayMs) return;

            System.Threading.Interlocked.Exchange(ref Planned, Due);

            Task.Delay(Delay).ContinueWith(_ => Save(), TaskScheduler.Default);
        }

        public void Save()
        {
            lock (Writing)
            {
                System.Threading.Interlocked.Exchange(ref Planned, long.MaxValue);

                if (System.Threading.Interlocked.Exchange(ref Unsaved, 0) == 0) return;

                try
                {
                    Action Written = null;

                    if (NotRead) { WholeFile.SetAside(FilePath); NotRead = false; }

                    WholeFile.Write(FilePath, Target => Written = Write(Target));
                    Written();
                    SaveProblems.Saved(What);
                }
                catch (Exception x)
                {
                    System.Threading.Volatile.Write(ref Unsaved, 1);

                    Program.Logger.Error($"Account Control: could not save {What}: {x.Message}");
                    SaveProblems.Failed(What, x.Message, Save);

                    Task.Delay(TryAgainMs).ContinueWith(_ => { if (System.Threading.Volatile.Read(ref Unsaved) == 1) Save(); }, TaskScheduler.Default); // a virus scanner or a backup may only have had it open for a moment
                }
            }
        }

        public T Read<T>() where T : class
        {
            try { return WholeFile.Read(FilePath) is string Text ? JsonConvert.DeserializeObject<T>(Text) : null; }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
            {
                Program.Logger.Error($"Account Control: could not read {What}, so the file is put aside as \"{Path.GetFileName(FilePath)}.unread\" and not written over: {x.Message}");

                NotRead = true;

                return null;
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Account Control: could not read {What}: {x.Message}");

                try { File.Copy(FilePath, FilePath + ".damaged", true); } catch { } // the next save would take its place

                return null;
            }
        }
    }
}
