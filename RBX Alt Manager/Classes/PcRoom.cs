using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>What one Roblox takes from the PC. Processor in percent of the whole PC, the rest in MB.</summary>
    public sealed class RobloxCost
    {
        public double Processor, Ram, Reserved, Video;
        /// <summary>The part of Processor that has to fit on the cores background accounts share.</summary>
        public double Shared;

        internal RobloxCost Plus(RobloxCost Other, double Times = 1) => new RobloxCost
        {
            Processor = Processor + Other.Processor * Times, Ram = Ram + Other.Ram * Times, Reserved = Reserved + Other.Reserved * Times, Video = Video + Other.Video * Times, Shared = Shared + Other.Shared * Times
        };
    }

    /// <summary>How the real numbers of this PC compare with the typical ones, kept so an estimate is right with nothing open too.</summary>
    public sealed class RoomTuning { public double Processor = 1, Ram = 1, Reserved = 1, Video = 1; public DateTime At; public string Pc;

        /// <summary>Tells one PC from another: these settings are in the app's backups, which may be opened on another PC.</summary>
        internal static string ThisPc() { try { return $"{Environment.ProcessorCount} cores, {PcCheck.Pc.Memory().TotalRam} MB"; } catch (System.ComponentModel.Win32Exception) { return "unknown"; } }
    }

    /// <summary>The accounts with one preset, and how many more of that kind would fit.</summary>
    public sealed class RoomKind
    {
        public string Preset;
        public int Accounts, Running, More, Most;
    }

    /// <summary>The answer to "How many accounts can I run?".</summary>
    public sealed class RoomEstimate
    {
        public int Running, Left;
        /// <summary>How many more fit without slowing the PC down, and how many until Windows runs out of memory and Roblox crashes.</summary>
        public int More, Most;
        /// <summary>What runs out first.</summary>
        public string Limit;
        /// <summary>With numbers of accounts that run now; or with those of an earlier time.</summary>
        public bool Measured, Learned;
        public RobloxCost Each;
        public double Processor, FreeRam, RoomToReserve;
        public List<RoomKind> Kinds = new List<RoomKind>();
    }

    /// <summary>
    /// Works out how many more accounts fit, from what is free now and what each account would take with its own Performance
    /// Mode settings: its preset, FPS caps, processor cap, cores, graphics and memory options.
    ///
    /// The typical numbers below are put right with what the accounts that are running really use. An account with the same
    /// settings as a running one is counted at that one's own numbers.
    /// </summary>
    public static class PcRoom
    {
        private const int OldEnoughSeconds = 90; // a game that is still loading says nothing about later
        private const int AskMost = 999;

        /// <summary>A typical Roblox with these settings, before this PC's own numbers are used. Null settings: Performance Mode is off for it.</summary>
        internal static RobloxCost Typical(PerformanceSettings Settings, int? LiveFps, int Cores, ulong BackgroundCores)
        {
            double Fps = Settings != null && Settings.FpsCapOnLaunch ? Settings.FpsCap : 60;

            if (LiveFps is int Live) Fps = Math.Min(Fps, Live);

            double Processor = (0.25 + 0.5 * Math.Min(Fps, 240) / 60) * 100 / Cores;
            RobloxCost Cost = new RobloxCost { Ram = 1100, Reserved = 1900, Video = 400 };

            if (Settings != null)
            {
                if (Settings.CpuCapEnabled) Processor = Math.Min(Processor, Settings.CpuCapPercent);
                if (Settings.LimitCores) Processor = Math.Min(Processor, 100.0 * PerformancePresets.Count(Settings.CoreMask) / Cores);

                if (Settings.LowGraphicsOnLaunch) { Cost.Ram -= 150; Cost.Reserved -= 100; Cost.Video *= 0.8; }
                if (Settings.LowerTextureQuality && Settings.TextureQuality <= 1) { Cost.Ram -= 100; Cost.Reserved -= 150; Cost.Video *= 0.7; }
                if (Settings.MinimizeWindow || Settings.WindowSize == PerformanceWindowSize.Smallest) Cost.Video *= 0.8;
                if (Settings.TrimRam) Cost.Ram *= 0.6;

                if (Settings.LimitCores && Settings.CoreMask == BackgroundCores) Cost.Shared = Processor; // cores picked by hand are not counted against these
            }

            Cost.Processor = Processor;

            return Capped(Cost, Settings);
        }

        /// <summary>Limits that hold whatever was measured: the memory and processor caps of the account's own settings.</summary>
        private static RobloxCost Capped(RobloxCost Cost, PerformanceSettings Settings)
        {
            if (Settings == null) return Cost;

            if (Settings.HardRamLimit) Cost.Reserved = Math.Min(Cost.Reserved, Settings.HardRamLimitMB);
            if (Settings.RestartOnHighRam) Cost.Reserved = Math.Min(Cost.Reserved, Settings.RestartRamMB);
            if (Settings.CpuCapEnabled) Cost.Processor = Math.Min(Cost.Processor, Settings.CpuCapPercent);

            Cost.Ram = Math.Min(Cost.Ram, Cost.Reserved);
            Cost.Shared = Math.Min(Cost.Shared, Cost.Processor);

            return Cost;
        }

        internal static RobloxCost Tuned(RobloxCost Typical, RoomTuning By, PerformanceSettings Settings) => Capped(By == null ? Typical : new RobloxCost
        {
            Processor = Typical.Processor * By.Processor, Shared = Typical.Shared * By.Processor, Ram = Typical.Ram * By.Ram, Reserved = Typical.Reserved * By.Reserved, Video = Typical.Video * By.Video
        }, Settings);

        /// <summary>How often a cost fits into what is free.</summary>
        internal static int Fits(double Free, double Cost) => Cost <= 0 ? AskMost : Free <= 0 ? 0 : (int)Math.Min(AskMost, Math.Floor(Free / Cost));

        /// <summary>What is free: Shared is the room on the background accounts' cores, Video null when Windows doesn't say.</summary>
        internal sealed class Room { public double Processor, Ram, Reserved, Shared; public double? Video; }

        internal static (int More, int Most, string Limit) Count(Room Free, RobloxCost Each)
        {
            int Most = Fits(Free.Reserved, Each.Reserved);

            List<(int Fit, string What)> All = new List<(int, string)>
            {
                (Most, "the memory Windows can hand out"), (Fits(Free.Ram, Each.Ram), "RAM"), (Fits(Free.Processor, Each.Processor), "the processor"),
                (Fits(Free.Shared, Each.Shared), "the processor cores your background accounts share")
            };

            if (Free.Video is double Video) All.Add((Fits(Video, Each.Video), "graphics memory"));

            (int Fit, string What) First = All.OrderBy(One => One.Fit).First();

            return (First.Fit, Most, First.What);
        }

        private static PerformanceSettings SettingsOf(long UserId) => PerformanceManager.Store?.GetEffective(UserId);
        private static int? LiveFpsOf(long UserId) => PerformanceManager.Store?.GetLiveFps(UserId, out _);
        private static string KeyOf(long UserId) => $"{LiveFpsOf(UserId)}|{SettingsOf(UserId)?.Signature()}";
        private static RobloxCost TypicalOf(long UserId) => Typical(SettingsOf(UserId), LiveFpsOf(UserId), Environment.ProcessorCount, BackgroundCores);
        private static ulong BackgroundCores => PerformancePresets.BackgroundMask(PerformanceManager.Store?.MainCoreShare ?? PerformancePresets.DefaultMainShare);
        private static RoomTuning Learned => PerformanceManager.Store?.RoomTuning is RoomTuning Had && Had.Pc == RoomTuning.ThisPc() ? Had : null;

        /// <summary>Memory that can still be reserved before Windows refuses, keeping a little back for everything else.</summary>
        private static double RoomToReserve(PcMemory Memory) => Memory.CommitLimit + PcCheck.PageFileGrowth(Memory) - Memory.CommitUsed - 1024;

        /// <summary>Looks at the PC for about three seconds and works it out. Not for the interface's thread.</summary>
        public static RoomEstimate Estimate(int WatchMs = 3000)
        {
            Dictionary<int, TimeSpan> Before = RobloxClients.OpenShared().Select(Each => Each.Id).Distinct().ToList().ToDictionary(Pid => Pid, TimeOf);
            CpuLoad Load = new CpuLoad();
            Stopwatch Clock = Stopwatch.StartNew();

            using GpuStats Card = GpuStats.Open();

            Thread.Sleep(WatchMs);

            double Busy = Load.Look(), Ms = Clock.Elapsed.TotalMilliseconds;
            bool CardKnown = Card?.Look() == true;
            List<PerformanceInstanceInfo> Open = PerformanceManager.Snapshot(); // after the wait: coming back to the page, Performance Mode has only just started looking
            int Cores = Environment.ProcessorCount;

            Dictionary<string, List<RobloxCost>> BySettings = new Dictionary<string, List<RobloxCost>>();
            RobloxCost Real = new RobloxCost(), Expected = new RobloxCost();
            double SharedNow = 0;

            foreach (PerformanceInstanceInfo Each in Open)
            {
                TimeSpan After = TimeOf(Each.Pid);

                if (After == TimeSpan.Zero || !Before.TryGetValue(Each.Pid, out TimeSpan Start)) continue; // closed or opened meanwhile

                PerformanceSettings Settings = SettingsOf(Each.AccountId);
                RobloxCost Usual = TypicalOf(Each.AccountId), Used = new RobloxCost
                {
                    Processor = Math.Max(0, (After - Start).TotalMilliseconds / Ms / Cores * 100), Reserved = Each.CommittedMB, Ram = Math.Max(Each.RamMB, Each.PeakRamMB),
                    Video = CardKnown ? Card.MemoryBy.GetValueOrDefault(Each.Pid) : 0
                };

                if (Usual.Shared > 0 && !Each.Unmatched) SharedNow += Used.Shared = Used.Processor;

                if (Each.AgeSeconds < OldEnoughSeconds || Each.Unmatched || !Each.AsSet) continue;

                string Key = KeyOf(Each.AccountId);

                if (!BySettings.TryGetValue(Key, out List<RobloxCost> Alike)) BySettings[Key] = Alike = new List<RobloxCost>();

                Alike.Add(Used);
                Real = Real.Plus(Used);
                Expected = Expected.Plus(Usual);
            }

            PerformanceStore Store = PerformanceManager.Store;
            bool Measured = BySettings.Count > 0;

            if (Measured && Store != null)
            {
                static double Ratio(double Real, double Expected, double Otherwise) => Real > 0 && Expected > 0 ? Math.Clamp(Real / Expected, 0.2, 5) : Otherwise;

                Store.RoomTuning = new RoomTuning
                {
                    Processor = Ratio(Real.Processor, Expected.Processor, 1), Ram = Ratio(Real.Ram, Expected.Ram, 1), Reserved = Ratio(Real.Reserved, Expected.Reserved, 1),
                    Video = Ratio(Real.Video, Expected.Video, Learned?.Video ?? 1), At = DateTime.UtcNow, Pc = RoomTuning.ThisPc()
                };
                Store.Save();
            }

            RoomTuning By = Learned;

            RobloxCost CostOf(long UserId) => BySettings.TryGetValue(KeyOf(UserId), out List<RobloxCost> Alike) ? Average(Alike) : Tuned(TypicalOf(UserId), By, SettingsOf(UserId));

            PcMemory Memory = PcCheck.Pc.Memory();
            long VideoTotal = 0;

            try { VideoTotal = PcCheck.Pc.GraphicsMemory(); } catch (Exception x) { Program.Logger.Error($"Could not read the graphics card's memory: {x.Message}"); }

            Room Free = new Room
            {
                Processor = 85 - Busy, // some is left for Windows and for busy moments
                Ram = Memory.FreeRam - Math.Max(1536, Memory.TotalRam * 0.08),
                Reserved = RoomToReserve(Memory),
                Shared = 100.0 * PerformancePresets.Count(BackgroundCores) / Cores * 0.95 - SharedNow,
                Video = VideoTotal > 0 && CardKnown ? VideoTotal * 0.92 - Card.MemoryUsed : null
            };

            HashSet<long> Running = Open.Where(Each => !Each.Unmatched).Select(Each => Each.AccountId).ToHashSet();
            List<Account> Accounts;

            try { Accounts = AccountManager.ListedAccounts?.Where(Each => Each != null && !Each.NeedsLogin).ToList() ?? new List<Account>(); }
            catch (InvalidOperationException) { Accounts = new List<Account>(); } // the list changed while it was read

            List<Account> Left = Accounts.Where(Each => !Running.Contains(Each.RobloxId)).ToList();
            List<Account> Next = Left.Count > 0 ? Left : Accounts.Where(Each => Store?.GetPreset(Each.RobloxId) != PerformancePreset.Main).ToList(); // there is one main account, so any that comes on top is not like it
            RobloxCost One = Average((Next.Count > 0 ? Next : Accounts).Select(Each => CostOf(Each.RobloxId)).DefaultIfEmpty(CostOf(0)).ToList());
            (int More, int Most, string Limit) = Count(Free, One);

            RoomEstimate Answer = new RoomEstimate { Running = Open.Count, Left = Left.Count, More = More, Most = Most, Limit = Limit, Measured = Measured, Learned = By != null, Each = One, Processor = Busy, FreeRam = Memory.FreeRam, RoomToReserve = Math.Max(0, Free.Reserved) };

            foreach (IGrouping<PerformancePreset, Account> Kind in Accounts.GroupBy(Each => Store?.GetPreset(Each.RobloxId) ?? PerformancePreset.Off).OrderBy(Each => Each.Key))
            {
                (int KindMore, int KindMost, _) = Count(Free, Average(Kind.Select(Each => CostOf(Each.RobloxId)).ToList()));

                Answer.Kinds.Add(new RoomKind { Preset = Kind.Key == PerformancePreset.Off ? "Performance Mode off" : PerformancePresets.Name(Kind.Key), Accounts = Kind.Count(), Running = Kind.Count(Each => Running.Contains(Each.RobloxId)), More = KindMore, Most = KindMost });
            }

            return Answer;
        }

        private static RobloxCost Average(List<RobloxCost> All) => new RobloxCost().Plus(All.Aggregate(new RobloxCost(), (Sum, Each) => Sum.Plus(Each)), 1.0 / Math.Max(1, All.Count));

        private static TimeSpan TimeOf(int Pid)
        {
            try { using Process Found = Process.GetProcessById(Pid); return Found.TotalProcessorTime; }
            catch (Exception x) when (x is ArgumentException || x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { return TimeSpan.Zero; }
        }

        /// <summary>
        /// For a launch: null when the accounts fit, otherwise how many of them do before Windows runs out of memory. Each counts
        /// with its own settings; one that is open already takes the place of itself. Quick: reads a few numbers and no more.
        /// </summary>
        internal static (int Fit, int Of)? TooMany(List<Account> Launching)
        {
            if (PerformanceManager.Store?.WarnBeforeTooMany != true || Launching.Count == 0) return null;

            double Free = RoomToReserve(PcCheck.Pc.Memory());
            RoomTuning By = Learned;
            List<double> Costs(IEnumerable<Account> Of) => Of.Select(Each => Tuned(TypicalOf(Each.RobloxId), By, SettingsOf(Each.RobloxId)).Reserved).ToList();

            if (HowMany(Free, Costs(Launching)) == null) return null; // nearly always, and then nothing more is looked up

            HashSet<string> Open = RobloxClients.OpenShared().Select(Each => RobloxBackground.TrackerOf(Each.Id, ProcessReader.ReadCommandLine(Each.Id))).Where(Each => !string.IsNullOrEmpty(Each)).ToHashSet();
            List<Account> New = Launching.Where(Each => string.IsNullOrEmpty(Each.TrackerId) || !Open.Contains(Each.TrackerId)).ToList();

            return HowMany(Free, Costs(New)) is int Fit ? (Fit, New.Count) : null;
        }

        internal static int? HowMany(double Free, List<double> Costs)
        {
            for (int At = 0; At < Costs.Count; At++)
                if ((Free -= Costs[At]) < 0) return At;

            return null;
        }
    }
}
