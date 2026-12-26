using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>What the limited accounts used together with their limits and without. Processor and graphics card in percent of the whole PC, RAM in MB.</summary>
    public sealed class Savings
    {
        public DateTime At;
        public int Accounts;
        public double ProcessorWith, ProcessorWithout, RamWith, RamWithout;
        public double? CardWith, CardWithout;
        public string Pc;
    }

    /// <summary>
    /// Measures what Performance Mode saves: the running accounts' use with their limits, then with the limits off for a moment,
    /// then with them again. Measuring the limits on both sides keeps a game that gets busier meanwhile from counting as a saving.
    /// </summary>
    public static class SavingsTest
    {
        internal static int FirstSeconds = 45, SettleSeconds = 10, MeasureSeconds = 25; // the first part lasts one round of freeing memory, or its RAM would be a matter of luck
        internal static int OldEnoughSeconds = 60;

        public static int TotalSeconds => FirstSeconds + 2 * (SettleSeconds + MeasureSeconds);

        private static int Busy;

        public static async Task<Savings> Run(Action<string> Say, CancellationToken Stop)
        {
            if (Interlocked.Exchange(ref Busy, 1) == 1) throw new InvalidOperationException("It is already measuring.");

            GpuStats Card = null;

            try
            {
                List<PerformanceInstanceInfo> Limited = PerformanceManager.Snapshot().Where(Each => Each.Limited).ToList();
                List<int> Pids = Limited.Where(Each => Each.AgeSeconds >= OldEnoughSeconds).Select(Each => Each.Pid).ToList();

                if (Limited.Count == 0) throw new InvalidOperationException("No running account has limits on it right now. Turn Performance Mode on for some accounts, launch them and try again.");
                if (Pids.Count == 0) throw new InvalidOperationException("The accounts are still loading. Try again in a minute.");

                Card = await Task.Run(GpuStats.Open);

                Say("Measuring with the limits on…");
                Used First = await Measure(Pids, FirstSeconds, Card, Stop);

                PerformanceManager.Lift(Pids, TimeSpan.FromSeconds(SettleSeconds + MeasureSeconds + 30));

                Say("Limits off for a moment…");
                await Task.Delay(SettleSeconds * 1000, Stop);
                Say("Measuring without the limits…");
                Used Without = await Measure(Pids, MeasureSeconds, Card, Stop);

                PerformanceManager.EndLift();

                Say("Limits back on, measuring once more…");
                await Task.Delay(SettleSeconds * 1000, Stop);
                Used Again = await Measure(Pids, MeasureSeconds, Card, Stop);

                Savings Found = new Savings
                {
                    At = DateTime.UtcNow, Accounts = Pids.Count, Pc = RoomTuning.ThisPc(),
                    ProcessorWith = (First.Processor + Again.Processor) / 2, ProcessorWithout = Without.Processor,
                    RamWith = First.Ram, RamWithout = Without.Ram, // the last part starts right after the limits came back, before memory was freed again
                    CardWith = First.Card is double A && Again.Card is double B ? (A + B) / 2 : null, CardWithout = Without.Card
                };

                if (PerformanceManager.Store != null) { PerformanceManager.Store.LastSavings = Found; PerformanceManager.Store.Save(); }

                return Found;
            }
            finally
            {
                PerformanceManager.EndLift();
                Card?.Dispose();
                Volatile.Write(ref Busy, 0);
            }
        }

        private sealed class Used { public double Processor, Ram; public double? Card; }

        private static async Task<Used> Measure(List<int> Pids, int Seconds, GpuStats Card, CancellationToken Stop)
        {
            List<Process> All = new List<Process>();

            try
            {
                foreach (int Pid in Pids) All.Add(Process.GetProcessById(Pid));

                TimeSpan Before = Total(All);
                Stopwatch Clock = Stopwatch.StartNew();
                double Ram = 0, Drawn = 0;
                int Looks = 0, CardLooks = 0;

                Card?.Look(); // from here on

                while (Clock.Elapsed.TotalSeconds < Seconds)
                {
                    await Task.Delay(1000, Stop);

                    foreach (int Pid in Pids) if (ProcessReader.ReadMemory(Pid, out long Working, out _)) Ram += Working / 1048576.0;

                    Looks++;

                    if (Card?.Look() == true) { Drawn += Pids.Sum(Each => Card.BusyBy.GetValueOrDefault(Each)); CardLooks++; }
                }

                return new Used { Processor = (Total(All) - Before).TotalMilliseconds / Clock.Elapsed.TotalMilliseconds / Environment.ProcessorCount * 100, Ram = Ram / Math.Max(1, Looks), Card = CardLooks > 0 ? Math.Min(100, Drawn / CardLooks) : null };
            }
            catch (Exception x) when (x is ArgumentException || (x is InvalidOperationException && !(x is ObjectDisposedException)) || x is System.ComponentModel.Win32Exception)
            { throw new InvalidOperationException("One of the accounts was closed meanwhile, so the numbers would be wrong. Try again."); }
            finally { foreach (Process Each in All) Each.Dispose(); }
        }

        private static TimeSpan Total(List<Process> All)
        {
            TimeSpan Sum = TimeSpan.Zero;

            foreach (Process Each in All)
            {
                Each.Refresh();

                if (Each.HasExited) throw new InvalidOperationException();

                Sum += Each.TotalProcessorTime;
            }

            return Sum;
        }
    }
}
