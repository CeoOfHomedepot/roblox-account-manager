using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RBX_Alt_Manager.Nexus
{
    // Nexus:Barrier('Start', 5): waits until five accounts are at that point, and then lets all of them go on together.
    public partial class ControlledAccount
    {
        private bool HandleBarrier(string Command, Func<string, string> Value, NexusConnection From, Action<bool, string, Dictionary<string, object>> Reply)
        {
            if (Command != "Hive.Barrier") return false;

            string Name = Value("Name"), Wrong = NexusServer.NameProblem(Name, "The name");

            if (Wrong == null && !(int.TryParse(Value("Count"), NumberStyles.None, CultureInfo.InvariantCulture, out int Read) && Read >= 1 && Read <= NexusServer.MaxAtBarrier)) Wrong = $"The number of accounts must be a whole number from 1 to {NexusServer.MaxAtBarrier}.";
            if (Wrong != null) { Reply(false, Wrong, null); return true; }

            double Seconds = double.TryParse(Value("Seconds"), NumberStyles.Float, CultureInfo.InvariantCulture, out double Given) && Given > 0 ? Math.Min(Given, 3600) : 600;

            NexusServer.WaitAtBarrier(Name, int.Parse(Value("Count"), CultureInfo.InvariantCulture), this, From, DateTime.UtcNow.AddSeconds(Seconds), Reply);

            return true;
        }
    }

    public static partial class NexusServer
    {
        internal const int MaxAtBarrier = 200;
        private const int MaxBarriersEach = 20;

        private sealed class AtBarrier
        {
            public ControlledAccount Who;
            public NexusConnection From;
            public DateTime GiveUpAt;
            public Action<bool, string, Dictionary<string, object>> Reply;
        }

        private sealed class Barrier
        {
            public int Count;
            public readonly List<AtBarrier> Waiting = new List<AtBarrier>(); // in the order they came
        }

        private static readonly object BarrierLock = new object(); // nothing else is locked or sent while it is held
        private static readonly Dictionary<string, Barrier> Barriers = new Dictionary<string, Barrier>(StringComparer.Ordinal);

        internal static void WaitAtBarrier(string Name, int Count, ControlledAccount Who, NexusConnection From, DateTime GiveUpAt, Action<bool, string, Dictionary<string, object>> Reply)
        {
            List<AtBarrier> Go = null;
            AtBarrier Before = null;
            string Wrong = null;

            lock (BarrierLock)
            {
                Barriers.TryGetValue(Name, out Barrier At);

                Before = At?.Waiting.Find(Each => Each.Who == Who);

                // The number in force is that of whoever waits; without this, "of 5" and "of 3" would let go at different times
                if (At != null && At.Count != Count && At.Waiting.Any(Each => Each != Before)) { Wrong = $"Other accounts are waiting there for {At.Count} accounts, not {Count}."; Before = null; }
                else if (Before == null && Barriers.Values.Count(Each => Each.Waiting.Any(One => One.Who == Who)) >= MaxBarriersEach) Wrong = $"An account can wait at no more than {MaxBarriersEach} points at once.";
                else if (From == null || From.IsClosed) Wrong = "Not connected.";
                else
                {
                    if (At == null) Barriers[Name] = At = new Barrier();

                    At.Count = Count;

                    // An account counts once. One that asks again (its script was started again) has the older request ended.
                    if (Before != null) At.Waiting.Remove(Before);

                    At.Waiting.Add(new AtBarrier { Who = Who, From = From, GiveUpAt = GiveUpAt, Reply = Reply });

                    if (At.Waiting.Count >= Count)
                    {
                        Go = At.Waiting;
                        Barriers.Remove(Name);
                    }
                }
            }

            if (Wrong != null) { Reply(false, Wrong, null); return; }

            Before?.Reply(false, "This account started waiting there again.", null);

            if (Go == null) return;

            for (int i = 0; i < Go.Count; i++) Go[i].Reply(true, null, new Dictionary<string, object> { ["Place"] = i + 1 });
        }

        private static void LeaveBarriers(Func<AtBarrier, bool> Which, string Why)
        {
            List<AtBarrier> Gone = new List<AtBarrier>();

            lock (BarrierLock)
                foreach ((string Name, Barrier At) in Barriers.ToList())
                {
                    List<AtBarrier> Leaving = At.Waiting.Where(Which).ToList();

                    if (Leaving.Count == 0) continue;

                    Gone.AddRange(Leaving);
                    At.Waiting.RemoveAll(Leaving.Contains);

                    if (At.Waiting.Count == 0) Barriers.Remove(Name);
                }

            if (Why != null)
                foreach (AtBarrier Each in Gone) Each.Reply(false, Why, null);
        }

        // Called every 2 seconds. An account that may not work with others any more would hold the others up by not being counted on.
        private static void SweepBarriers()
        {
            DateTime Now = DateTime.UtcNow;

            LeaveBarriers(Each => Each.GiveUpAt <= Now, "Not enough accounts came in time.");
            LeaveBarriers(Each => !Each.Who.InHive, "This account may not work with other accounts any more.");
        }
    }
}
