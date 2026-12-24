using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace RBX_Alt_Manager.Classes
{
    public enum PcState { Good, Problem, Fixed, Unknown }

    /// <summary>How much faster the PC may get from one item, at best.</summary>
    public enum PcGain { Low, Medium, High }

    /// <summary>One line of the PC check: what was found and what can be done about it.</summary>
    public sealed class PcItem
    {
        public string Id, Title;
        /// <summary>What it is, how putting it right helps, and what this PC has now.</summary>
        public string What, Helps, Found;
        public PcState State = PcState.Good;
        public PcGain Gain;
        /// <summary>The app can put it right by itself, and back again.</summary>
        public bool CanFix;
        /// <summary>There is a change of the app's own to take back.</summary>
        public bool CanUndo;
        /// <summary>Said next to the button before it is pressed: an administrator prompt, a restart.</summary>
        public string Note;
        /// <summary>The change only counts once Windows has been restarted.</summary>
        public bool RestartWindows;
        /// <summary>For what the app can't do itself: steps to follow, or a page to open and what its button says.</summary>
        public List<string> Guide;
        public string Link, LinkText;
    }

    /// <summary>
    /// The PC check on the Performance page: Windows settings and hardware that hold Roblox back, with a fix for each that
    /// takes one click and can be taken back.
    ///
    /// Before a fix changes anything, the values it replaces are written to PcFixes.json, so they can be put back even after a
    /// crash. Undo only puts a value back while it is still the one the fix set: what the user has changed since is theirs.
    /// </summary>
    public static class PcCheck
    {
        public const string PageFile = "pagefile", Power = "power", Recording = "recording", Graphics = "graphics", Refresh = "refresh",
            MemorySpeed = "memoryspeed", MemorySticks = "memorysticks", Driver = "driver", Drive = "drive";

        private const string AutomaticPageFile = @"?:\pagefile.sys";
        private const string RecordingKey = @"Software\Microsoft\Windows\CurrentVersion\GameDVR", GraphicsKey = @"Software\Microsoft\DirectX\UserGpuPreferences";

        private static readonly Guid PowerSaver = new Guid("a1841308-3541-4fab-bc81-f71556f20b4a"), Balanced = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e"), EfficiencyMode = new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a");

        /// <summary>One line of Windows' page file setting. Anything else is neither written as administrator nor offered to be replaced.</summary>
        private static readonly Regex PageFileLine = new Regex(@"^[A-Za-z?]:\\pagefile\.sys( \d{1,7} \d{1,7})?\z", RegexOptions.CultureInvariant);

        public static PcSystem Pc = new PcSystem();

        #region What was changed

        public sealed class Change
        {
            /// <summary>pagefile, plan, mode, number, text or screen; and which one (a registry key and name, or a screen).</summary>
            public string Kind, Target;
            /// <summary>Null: there was no such value.</summary>
            public string Old, New;
        }

        public sealed class Fix
        {
            public DateTime At; // UTC
            public List<Change> Changes = new List<Change>();
        }

        private sealed class Records
        {
            public Dictionary<string, Fix> Fixes = new Dictionary<string, Fix>();
            /// <summary>When something that needs a restart of Windows was last changed or put back, UTC.</summary>
            public DateTime? RestartSince;
        }

        internal static string FileName = null; // the tests' own
        private static string RecordsFile => FileName ?? Path.Combine(LocalFiles.AppDataFolder, "PcFixes.json"); // about this PC, so not with the accounts, which may be moved to another
        private static readonly object Sync = new object();
        private static Records Loaded;

        private static Records Known
        {
            get
            {
                if (Loaded != null) return Loaded;

                try { if (File.Exists(RecordsFile)) Loaded = JsonConvert.DeserializeObject<Records>(File.ReadAllText(RecordsFile)); }
                catch (Exception x) { Program.Logger.Error($"Could not read the PC fixes that can be undone: {x.Message}"); try { File.Copy(RecordsFile, RecordsFile + ".damaged", true); } catch { } }

                Loaded ??= new Records();
                Loaded.Fixes ??= new Dictionary<string, Fix>();

                foreach (string Broken in Loaded.Fixes.Where(Each => Each.Value?.Changes == null || Each.Value.Changes.Any(One => One?.Target == null || One.Kind == null)).Select(Each => Each.Key).ToList()) Loaded.Fixes.Remove(Broken);

                return Loaded;
            }
        }

        private static void Save()
        {
            string Temp = RecordsFile + ".tmp";

            File.WriteAllText(Temp, JsonConvert.SerializeObject(Loaded, Formatting.Indented));
            File.Move(Temp, RecordsFile, true);
        }

        private static string Get(Change Of)
        {
            switch (Of.Kind)
            {
                case "pagefile": return Pc.PageFiles() is string[] Files ? string.Join("\n", Files) : null;
                case "plan": return Pc.PowerPlan()?.ToString();
                case "mode": return Of.Target == PowerSource ? Pc.PowerMode()?.ToString() : null; // Windows keeps one for the battery and one for the mains
                case "screen": return Pc.Screens().FirstOrDefault(Each => Each.Id == Of.Target)?.Hz.ToString(CultureInfo.InvariantCulture);
                case "number": return Pc.UserValue(KeyOf(Of.Target), NameOf(Of.Target)) is int Number ? Number.ToString(CultureInfo.InvariantCulture) : null;
                case "text": return Pc.UserValue(KeyOf(Of.Target), NameOf(Of.Target)) as string;
                default: return null;
            }
        }

        private static bool Set(Change Of, string Value, bool Keep = true)
        {
            switch (Of.Kind)
            {
                case "pagefile":
                    if (Value == null) return false;
                    string[] Files = Value.Length == 0 ? Array.Empty<string>() : Value.Split('\n');
                    return Files.All(Each => PageFileLine.IsMatch(Each)) && Pc.SetPageFiles(Files); // the file the old value comes from is this user's: nothing else is ever passed on to an administrator
                case "plan": return Guid.TryParse(Value, out Guid Plan) && Pc.SetPowerPlan(Plan);
                case "mode": return Of.Target == PowerSource && Guid.TryParse(Value, out Guid Mode) && Pc.SetPowerMode(Mode);
                case "screen": return int.TryParse(Value, NumberStyles.None, CultureInfo.InvariantCulture, out int Hz) && Hz > 1 && Pc.SetScreen(Of.Target, Hz, Keep);
                case "number":
                    if (KeyOf(Of.Target) != RecordingKey) return false;
                    if (Value == null) return Pc.SetUserValue(RecordingKey, NameOf(Of.Target), null);
                    return int.TryParse(Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int Number) && Pc.SetUserValue(RecordingKey, NameOf(Of.Target), Number);
                case "text": return KeyOf(Of.Target) == GraphicsKey && Pc.SetUserValue(GraphicsKey, NameOf(Of.Target), Value);
                default: return false;
            }
        }

        private static string PowerSource => Pc.OnBattery ? "battery" : "mains";

        private static string KeyOf(string Target) => Target.Split('|')[0];
        private static string NameOf(string Target) => Target.Substring(Target.IndexOf('|') + 1);

        /// <summary>Drivers round a screen's rate up or down (59 and 60, 143 and 144).</summary>
        private static bool Same(Change Of, string A, string B) =>
            A == B || (Of.Kind == "screen" && int.TryParse(A, out int First) && int.TryParse(B, out int Second) && Math.Abs(First - Second) <= 1);

        #endregion

        #region Looking

        /// <summary>Goes through everything. Takes a second or two: not for the interface's thread.</summary>
        public static List<PcItem> Look()
        {
            List<PcItem> Items = new List<PcItem>();

            foreach ((string Id, Func<PcItem> Check) in new (string, Func<PcItem>)[]
            {
                (PageFile, LookAtPageFile), (Graphics, LookAtGraphics), (Power, LookAtPower), (MemorySticks, LookAtSticks), (MemorySpeed, LookAtMemorySpeed),
                (Recording, LookAtRecording), (Refresh, LookAtScreens), (Driver, LookAtDriver), (Drive, LookAtDrive)
            })
            {
                PcItem Item;

                try { Item = Check(); }
                catch (Exception x)
                {
                    Program.Logger.Error($"PC check: could not look at {Id}: {x.Message}");

                    Item = Describe(Id);
                    Item.State = PcState.Unknown;
                    Item.Found = "Windows would not say, so this could not be checked.";
                }

                lock (Sync)
                {
                    if (Known.Fixes.ContainsKey(Id)) { Item.CanUndo = true; if (Item.State == PcState.Good) Item.State = PcState.Fixed; }
                    if (Id == PageFile && Known.RestartSince is DateTime Since && Since > Pc.StartedAt) Item.RestartWindows = true;
                }

                Items.Add(Item);
            }

            return Items.OrderBy(Each => Each.State switch { PcState.Problem => 0, PcState.Fixed => 1, PcState.Unknown => 2, _ => 3 }).ThenByDescending(Each => Each.State == PcState.Problem ? Each.Gain : 0).ToList();
        }

        private static PcItem Describe(string Id) => Id switch
        {
            PageFile => new PcItem { Id = Id, Title = "Room for memory (page file)", Gain = PcGain.High, Note = "Windows asks for an administrator, and it takes effect after restarting Windows.",
                What = "Space on your drive that Windows adds to your RAM. Every Roblox reserves more memory than it really uses, and that has to fit in RAM and page file together.",
                Helps = "With too little, Roblox crashes when you open many accounts, even while RAM looks free. Letting Windows manage it gives you room for more accounts." },
            Graphics => new PcItem { Id = Id, Title = "Graphics card Roblox uses", Gain = PcGain.High, Note = "Counts for each Roblox from its next start.",
                What = "PCs with two graphics chips have a weak one that saves power and a strong one for games. Windows picks one for each program.",
                Helps = "Makes Roblox use the strong one. The app keeps this up when Roblox updates." },
            Power => new PcItem { Id = Id, Title = "Power plan", Gain = PcGain.High,
                What = "How much speed Windows gives up to save electricity.",
                Helps = "A power saving plan slows the processor down for everything, and that hits hardest with several accounts open." },
            MemorySticks => new PcItem { Id = Id, Title = "Number of memory sticks", Gain = PcGain.Medium,
                What = "RAM works at double width when there are two matching sticks in the right slots.",
                Helps = "With one stick the processor waits for memory more often, which lowers FPS and causes stutter." },
            MemorySpeed => new PcItem { Id = Id, Title = "Memory speed", Gain = PcGain.Medium,
                What = "Fast RAM starts at a slower standard speed until its own speed is switched on in the BIOS (called XMP, EXPO or DOCP).",
                Helps = "You already paid for the faster speed. Switching it on gives steadier FPS in games that lean on the processor, like Roblox." },
            Recording => new PcItem { Id = Id, Title = "Background recording", Gain = PcGain.Medium,
                What = "The Xbox Game Bar can keep recording the last minutes of your game all the time, in case you want a clip.",
                Helps = "Turning it off frees graphics power and drive writes. You can still record by hand with Win+Alt+R." },
            Refresh => new PcItem { Id = Id, Title = "Screen refresh rate", Gain = PcGain.Medium, Note = "The screen may flicker once. You are asked whether it looks right, and without an answer it goes back.",
                What = "How many times a second your screen shows a new picture.",
                Helps = "A screen set below what it can do looks less smooth, however many FPS Roblox reaches. It doesn't make background accounts faster." },
            Driver => new PcItem { Id = Id, Title = "Graphics driver", Gain = PcGain.Low,
                What = "The program Windows uses to talk to your graphics card, made by the card's maker.",
                Helps = "A new one can fix crashes and stutter in recent games." },
            _ => new PcItem { Id = Id, Title = "Free space on the Windows drive", Gain = PcGain.Medium,
                What = "Windows and Roblox need free space for the page file, downloads and temporary files.",
                Helps = "A nearly full drive makes the PC slow, stops the page file from growing and can make Roblox updates fail." }
        };

        private static string Size(long Megabytes) => Megabytes >= 1024 ? $"{Megabytes / 1024.0:0.#} GB" : $"{Megabytes} MB";

        /// <summary>The most a page file line can grow to, in MB. Windows' own rule where it manages the size: three times the RAM, but no more than an eighth of the drive.</summary>
        private static long LargestOf(string Line, long Ram)
        {
            string[] Parts = Line.Split(' ');

            if (Parts.Length == 3 && long.TryParse(Parts[2], out long Largest) && Largest > 0) return Largest;

            long Managed = Math.Max(3 * Ram, 4096);

            return Pc.Space(Line[0] == '?' ? Pc.SystemDrive : Line.Substring(0, 3)) is (long, long Total) ? Math.Min(Managed, Total / 8) : 0;
        }

        /// <summary>How much more memory than now the page file could still add by growing, in MB.</summary>
        internal static long PageFileGrowth(PcMemory Memory)
        {
            string[] Files = Pc.PageFiles();

            if (!System.Threading.Monitor.TryEnter(Sync, 200)) return 0; // a fix is waiting for its administrator prompt: a launch asks this on the window's thread, which must not wait for that

            try { if (Known.RestartSince is DateTime Since && Since > Pc.StartedAt) return 0; } // the setting says so already, but Windows only makes the file when it restarts
            finally { System.Threading.Monitor.Exit(Sync); }

            if (Files == null || Files.Length == 0) return 0;

            long Largest = 0, Free = 0;

            foreach (string Line in Files.Where(Each => PageFileLine.IsMatch(Each)))
            {
                Largest += LargestOf(Line, Memory.TotalRam);

                if (Pc.Space(Line[0] == '?' ? Pc.SystemDrive : Line.Substring(0, 3)) is (long Left, long)) Free += Math.Max(0, Left - 10240); // some of the drive stays free for everything else
            }

            return Math.Max(0, Math.Min(Largest - Math.Max(0, Memory.CommitLimit - Memory.TotalRam), Free));
        }

        private static PcItem LookAtPageFile()
        {
            PcItem Item = Describe(PageFile);
            PcMemory Memory = Pc.Memory();
            string[] Files = Pc.PageFiles() ?? throw new InvalidOperationException("no page file setting");
            long Largest = Files.Where(Each => PageFileLine.IsMatch(Each)).Sum(Each => LargestOf(Each, Memory.TotalRam));
            bool Own = Files.Any(Each => !PageFileLine.IsMatch(Each)); // on another path or with another name: someone set this up on purpose

            if (Own) Item.Found = "You have a page file set up by hand, so it is left alone.";
            else if (Files.Length == 0) { Item.State = PcState.Problem; Item.Found = $"There is no page file: Windows has only your {Size(Memory.TotalRam)} of RAM."; if (Memory.TotalRam > 40000) Item.Gain = PcGain.Medium; }
            else if (Files.Contains(AutomaticPageFile)) Item.Found = $"Windows manages it. Right now {Size(Memory.CommitUsed)} of {Size(Memory.CommitLimit)} is in use, and it can grow.";
            else if (Largest < Math.Min(Memory.TotalRam, 32768)) { Item.State = PcState.Problem; Item.Gain = Largest < 4096 ? PcGain.High : PcGain.Medium; Item.Found = $"It is set by hand to {Size(Largest)} at most, which is small for many accounts."; }
            else Item.Found = $"It is set by hand to {Size(Largest)} at most, which is enough.";

            Item.CanFix = Item.State == PcState.Problem;

            return Item;
        }

        private static PcItem LookAtPower()
        {
            PcItem Item = Describe(Power);
            Guid? Plan = Pc.PowerPlan(), Mode = Pc.PowerMode();

            if (Plan == null) throw new InvalidOperationException("no power plan");

            if (Plan == PowerSaver) { Item.State = PcState.Problem; Item.Found = "Windows is on the Power saver plan."; }
            else if (Mode == EfficiencyMode) { Item.State = PcState.Problem; Item.Gain = PcGain.Medium; Item.Found = "Windows' power mode is set to Best power efficiency."; }
            else Item.Found = "Windows is not holding the processor back to save power.";

            if (Item.State == PcState.Problem && Pc.HasBattery) Item.Note = "The battery runs down faster. Undo it when you need the battery to last.";

            Item.CanFix = Item.State == PcState.Problem;

            return Item;
        }

        private static PcItem LookAtRecording()
        {
            PcItem Item = Describe(Recording);
            bool On = Pc.UserValue(RecordingKey, "HistoricalCaptureEnabled") is int Always && Always != 0 && !(Pc.UserValue(RecordingKey, "AppCaptureEnabled") is int Any && Any == 0);

            Item.Found = On ? "Windows is recording your games in the background." : "Background recording is off.";
            Item.State = On ? PcState.Problem : PcState.Good;
            Item.CanFix = On;

            return Item;
        }

        private static string WantedPreference(string Now) =>
            string.Concat((Now ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries).Where(Each => !Each.StartsWith("GpuPreference=", StringComparison.OrdinalIgnoreCase)).Append("GpuPreference=2").Select(Each => Each + ";"));

        private static bool HasPreference(string Program) => (Pc.UserValue(GraphicsKey, Program) as string)?.Contains("GpuPreference=", StringComparison.OrdinalIgnoreCase) == true;
        private static bool PrefersStrong(string Program) => (Pc.UserValue(GraphicsKey, Program) as string)?.Contains("GpuPreference=2", StringComparison.OrdinalIgnoreCase) == true;

        private static PcItem LookAtGraphics()
        {
            PcItem Item = Describe(Graphics);
            List<PcGraphics> Cards = Pc.Graphics();
            PcGraphics Strong = Cards.FirstOrDefault(Each => Each.Separate);
            List<string> Programs = Pc.RobloxPrograms();

            if (Cards.Count == 0) throw new InvalidOperationException("no graphics card found");

            if (Cards.Count == 1 || Strong == null || Cards.All(Each => Each.Separate)) Item.Found = $"There is nothing to choose between: Roblox uses the {(Strong ?? Cards[0]).Name}.";
            else if (Programs.Count == 0) Item.Found = "Roblox is not installed yet.";
            else if (Programs.All(PrefersStrong)) Item.Found = $"Roblox is set to use the {Strong.Name}.";
            else
            {
                Item.State = PcState.Problem;
                Item.CanFix = true;
                Item.Found = $"Windows decides by itself, so Roblox may be running on the {Cards.First(Each => !Each.Separate).Name} instead of the {Strong.Name}.";
            }

            return Item;
        }

        private static IEnumerable<PcScreen> SlowScreens() => Pc.Screens().Where(Each => Each.BestHz > Each.Hz + 2);

        private static string Named(PcScreen Screen, List<PcScreen> All)
        {
            string Name = null;

            try { Name = Pc.ScreenName(Screen.Id); } catch (Exception x) { Program.Logger.Info($"PC check: no name for a screen: {x.Message}"); } // it only makes the text clearer

            return (All.Count == 1 ? "Your screen" : Screen.Main ? "Your main screen" : "Your other screen") + (Name == null ? "" : $" ({Name})");
        }

        private static PcItem LookAtScreens()
        {
            PcItem Item = Describe(Refresh);
            List<PcScreen> All = Pc.Screens(), Slow = SlowScreens().ToList();

            if (All.Count == 0) throw new InvalidOperationException("no screen found");

            Item.Found = Slow.Count > 0 ? string.Join(" ", Slow.Select(Each => $"{Named(Each, All)} runs at {Each.Hz} Hz and can do {Each.BestHz} Hz at {Each.Width}×{Each.Height}."))
                : $"{(All.Count == 1 ? "Your screen runs" : "Your screens run")} at the best rate for the resolution: {string.Join(", ", All.Select(Each => $"{Each.Hz} Hz"))}.";
            Item.State = Slow.Count > 0 ? PcState.Problem : PcState.Good;
            Item.CanFix = Slow.Count > 0;

            return Item;
        }

        private static PcItem LookAtSticks()
        {
            PcItem Item = Describe(MemorySticks);
            List<PcMemoryStick> Sticks = Pc.Sticks();

            if (Sticks.Count == 0) throw new InvalidOperationException("no memory listed");

            if (Sticks.Count == 1)
            {
                Item.State = PcState.Problem;
                Item.Found = $"There is one stick of {Size(Sticks[0].Megabytes)}.";
                Item.Guide = new List<string>
                {
                    "This needs a second stick, so there is nothing to change in Windows. If your PC is fast enough for you, you can leave it.",
                    $"Look up your PC or motherboard{(BoardName() is string Board ? $" ({Board})" : "")} to see whether it has a free memory slot. Some laptops have memory that can't be added to.",
                    $"Buy a stick of the same kind, size and speed as yours ({Kind(Sticks[0])}{Size(Sticks[0].Megabytes)}{(Sticks[0].Rated > 0 ? $", {Sticks[0].Rated} MT/s" : "")}). A matching pair sold together is safest.",
                    "Shut the PC down, pull the power cable out and touch bare metal on the case before you touch the memory.",
                    "Put the sticks in the slots the motherboard's manual names for two sticks. That is usually the second and fourth slot, counted from the processor.",
                    "To go back, shut down and take the new stick out."
                };
            }
            else Item.Found = $"There are {Sticks.Count} sticks, {Size(Sticks.Sum(Each => Each.Megabytes))} together.";

            return Item;
        }

        private static string Kind(PcMemoryStick Stick) => Stick.Type switch { 24 => "DDR3, ", 26 => "DDR4, ", 34 => "DDR5, ", _ => string.Empty };

        private static string BoardName() { try { string Name = Pc.Board(); return string.IsNullOrWhiteSpace(Name) ? null : Name; } catch (Exception) { return null; } }

        private static PcItem LookAtMemorySpeed()
        {
            PcItem Item = Describe(MemorySpeed);
            List<PcMemoryStick> Sticks = Pc.Sticks().Where(Each => Each.Rated > 0 && Each.Running > 0).ToList();

            if (Sticks.Count == 0) throw new InvalidOperationException("no memory speed listed");

            PcMemoryStick Slowest = Sticks.OrderBy(Each => Each.Rated).First(); // different sticks all run at what the slowest can do
            int Running = Math.Abs(2 * Slowest.Running - Slowest.Rated) <= Slowest.Rated / 20 ? Slowest.Rated : Slowest.Running; // the real clock is half the speed memory is sold by, and some boards give that
            bool Slow = Running < Slowest.Rated * 0.93;
            bool Standard = !Slow && !Pc.HasBattery && ((Slowest.Type == 26 && Running <= 2666) || (Slowest.Type == 34 && Running <= 4800)); // Windows often only knows the standard speed, not the one on the box

            Item.Found = Slow ? $"Your memory is made for {Slowest.Rated} MT/s and runs at {Running}."
                : Standard ? $"Your memory runs at {Running} MT/s, a standard speed. If its box or label names a higher one, it isn't switched on."
                : $"Your memory runs at {Running} MT/s, the speed it is made for as far as Windows can tell.";

            if (!Slow && !Standard) return Item;

            string Board = BoardName();
            (string Keys, string Name) = Board == null ? ("Delete or F2", "XMP or EXPO")
                : Board.Contains("ASUS", StringComparison.OrdinalIgnoreCase) ? ("Delete or F2", "DOCP, EXPO or XMP, under \"Ai Overclock Tuner\"")
                : Board.Contains("Micro-Star", StringComparison.OrdinalIgnoreCase) || Board.Contains("MSI", StringComparison.OrdinalIgnoreCase) ? ("Delete", "A-XMP, XMP or EXPO, at the top of the first screen")
                : Board.Contains("Gigabyte", StringComparison.OrdinalIgnoreCase) ? ("Delete", "XMP/EXPO Profile, under Tweaker")
                : Board.Contains("ASRock", StringComparison.OrdinalIgnoreCase) ? ("Delete or F2", "XMP or EXPO Profile, under OC Tweaker")
                : ("Delete or F2 (laptops: F2, F10 or F12)", "XMP or EXPO");

            Item.State = PcState.Problem;
            Item.Gain = Slow ? PcGain.Medium : PcGain.Low;
            Item.Guide = new List<string>
            {
                $"This is a setting of the PC itself, which no program in Windows can change.{(Board == null ? "" : $" Your motherboard is a {Board}.")} PCs from shops and most laptops often don't have the setting; then there is nothing to do.",
                "Save your work. Hold Shift while you click Restart in the Start menu, then choose Troubleshoot, Advanced options, UEFI Firmware Settings, Restart.",
                $"If that choice isn't there, restart normally and keep tapping {Keys} as soon as the PC starts.",
                $"Look for {Name}. Choose Profile 1.",
                "Press F10 and confirm to save and restart. The first start can take a few minutes with a black screen: that is the PC trying out the memory.",
                "Come back here and press Check again. The speed should have gone up.",
                "To go back, open the same setting and choose Auto or Disabled. If the PC doesn't start or crashes, it usually goes back by itself after a few tries; otherwise the motherboard's manual says how to clear the BIOS (\"Clear CMOS\")."
            };

            return Item;
        }

        private static PcItem LookAtDriver()
        {
            PcItem Item = Describe(Driver);
            List<PcGraphics> Cards = Pc.Graphics();
            PcGraphics Card = Cards.FirstOrDefault(Each => Each.Separate) ?? Cards.FirstOrDefault();

            if (Card == null) throw new InvalidOperationException("no graphics card found");

            bool None = Card.Name.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase);
            int Months = Card.DriverDate is DateTime Made ? (int)((DateTime.Now - Made).TotalDays / 30.4) : -1;

            if (None) { Item.State = PcState.Problem; Item.Gain = PcGain.High; Item.Found = "Windows is using its emergency driver, so your graphics card does almost nothing."; }
            else if (Months > 12) { Item.State = PcState.Problem; Item.Found = $"The driver of your {Card.Name} is {(Months >= 24 ? $"{Months / 12} years" : $"{Months} months")} old."; }
            else Item.Found = Months < 0 ? $"Windows doesn't say how old the driver of your {Card.Name} is." : $"The driver of your {Card.Name} is {(Months < 1 ? "less than a month" : Months == 1 ? "a month" : $"{Months} months")} old.";

            if (Item.State != PcState.Problem) return Item;

            string Maker = None ? Card.Id : Card.Name + " " + Card.Id;

            Item.Link = Maker.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || Maker.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase) ? "https://www.nvidia.com/en-us/drivers/"
                : Maker.Contains("AMD", StringComparison.OrdinalIgnoreCase) || Maker.Contains("VEN_1002", StringComparison.OrdinalIgnoreCase) ? "https://www.amd.com/en/support/download/drivers.html"
                : Maker.Contains("Intel", StringComparison.OrdinalIgnoreCase) || Maker.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase) ? "https://www.intel.com/content/www/us/en/support/detect.html" : "ms-settings:windowsupdate";
            Item.LinkText = "Get the driver";
            Item.Note = "Opens the maker's own page; you install it yourself. To go back, use Roll Back Driver in Windows' Device Manager.";

            return Item;
        }

        private static PcItem LookAtDrive()
        {
            PcItem Item = Describe(Drive);

            if (!(Pc.Space(Pc.SystemDrive) is (long Free, long Total))) throw new InvalidOperationException("no drive space");

            Item.Found = $"{Size(Free)} of {Size(Total)} is free.";

            if (Free >= 15360 && Free >= Total / 20) return Item;

            Item.State = PcState.Problem;
            if (Free < 5120) Item.Gain = PcGain.High;
            Item.Link = "ms-settings:storagesense";
            Item.LinkText = "Open clean-up";
            Item.Note = "Opens Windows' own clean-up, where you choose what goes. The app deletes nothing: files can't be brought back.";

            return Item;
        }

        #endregion

        #region Fixing and undoing

        private static List<Change> ChangesFor(string Id)
        {
            switch (Id)
            {
                case PageFile: return new List<Change> { new Change { Kind = "pagefile", Target = "Windows", New = AutomaticPageFile } };

                case Power:
                    List<Change> Wanted = new List<Change>();
                    if (Pc.PowerPlan() == PowerSaver) Wanted.Add(new Change { Kind = "plan", Target = "Windows", New = Balanced.ToString() });
                    if (Pc.PowerMode() == EfficiencyMode) Wanted.Add(new Change { Kind = "mode", Target = PowerSource, New = Guid.Empty.ToString() });
                    return Wanted;

                case Recording: return new List<Change> { new Change { Kind = "number", Target = RecordingKey + "|HistoricalCaptureEnabled", New = "0" } };

                case Graphics:
                    return Pc.RobloxPrograms().Where(Each => !PrefersStrong(Each)).Select(Each => new Change { Kind = "text", Target = GraphicsKey + "|" + Each, New = WantedPreference(Pc.UserValue(GraphicsKey, Each) as string) }).ToList();

                case Refresh: return SlowScreens().Select(Each => new Change { Kind = "screen", Target = Each.Id, New = Each.BestHz.ToString(CultureInfo.InvariantCulture) }).ToList();

                default: return new List<Change>();
            }
        }

        /// <summary>
        /// Puts one item right. Returns what went wrong, or null. Not for the interface's thread: Windows may ask for an administrator.
        /// A new screen rate is only a try until <see cref="KeepScreens"/>.
        /// </summary>
        public static string Apply(string Id)
        {
            lock (Sync)
            {
                Fix Before = Known.Fixes.TryGetValue(Id, out Fix Earlier) ? Earlier : null;
                DateTime? RestartBefore = Known.RestartSince;

                try
                {
                    List<Change> Changes = ChangesFor(Id);

                    if (Changes.Count == 0) return "There is nothing left to change.";

                    foreach (Change Each in Changes) Each.Old = Get(Each);

                    if (Id == PageFile && Changes.Any(Each => Each.Old == null || (Each.Old.Length > 0 && !Each.Old.Split('\n').All(Each => PageFileLine.IsMatch(Each))))) return "Your page file is set up in a way the app doesn't know, so it is left alone.";

                    // An earlier fix's old values stay for what this one doesn't touch (the Roblox of before an update, say)
                    Known.Fixes[Id] = new Fix { At = DateTime.UtcNow, Changes = (Before?.Changes ?? new List<Change>()).Where(Each => !Changes.Any(New => New.Kind == Each.Kind && New.Target == Each.Target)).Concat(Changes).ToList() };

                    if (Id == PageFile) Known.RestartSince = DateTime.UtcNow;

                    Save(); // first, so there is always a way back

                    List<Change> Done = new List<Change>();

                    foreach (Change Each in Changes)
                    {
                        if (Set(Each, Each.New, Id != Refresh) && Same(Each, Get(Each), Each.New)) { Done.Add(Each); continue; }

                        Done.Add(Each); // it may have gone in halfway

                        foreach (Change Back in Done.Where(One => !Same(One, Get(One), One.Old))) Set(Back, Back.Old);

                        PutRecordBack(Id, Before, RestartBefore);

                        return Id == PageFile ? "Nothing was changed: Windows needs an administrator's OK for this." : "Windows did not accept the change, so everything is as it was.";
                    }

                    if (Id == Refresh) Tried = Changes;

                    Program.Logger.Info($"PC check: {Id} was fixed ({string.Join(", ", Changes.Select(Each => $"{Each.Kind}: {Each.Old ?? "nothing"} -> {Each.New}"))})".Replace("\n", " + "));

                    return null;
                }
                catch (Exception x)
                {
                    Program.Logger.Error($"PC check: could not fix {Id}: {x}");

                    try
                    {
                        // Whatever did go in goes back; if even that fails, the record stays so Undo is still there
                        if (Known.Fixes.TryGetValue(Id, out Fix Now) && !ReferenceEquals(Now, Before) && Now.Changes.Any(Each => Same(Each, Get(Each), Each.New) && !Same(Each, Each.Old, Each.New))) return $"Not all of it worked: {x.Message} Press Undo to go back.";

                        PutRecordBack(Id, Before, RestartBefore);
                    }
                    catch (Exception Again) { Program.Logger.Error($"PC check: {Again.Message}"); }

                    return $"It did not work: {x.Message}";
                }
            }
        }

        private static void PutRecordBack(string Id, Fix Before, DateTime? RestartBefore)
        {
            if (Before == null) Known.Fixes.Remove(Id); else Known.Fixes[Id] = Before;

            Known.RestartSince = RestartBefore;

            Save();
        }

        // What the last new screen rates changed, without the ones that were kept before
        private static List<Change> Tried = new List<Change>();

        /// <summary>The new rate does not look right: only this try goes back, a screen that was put right before stays so.</summary>
        public static string DeclineScreens()
        {
            lock (Sync)
            {
                if (!Known.Fixes.TryGetValue(Refresh, out Fix Made)) return null;

                List<Change> Earlier = Made.Changes.Where(Each => !Tried.Contains(Each)).ToList();
                DateTime At = Made.At;

                Made.Changes = Made.Changes.Except(Earlier).ToList();

                string Wrong = Undo(Refresh);

                if (Earlier.Count == 0) return Wrong;

                if (Known.Fixes.TryGetValue(Refresh, out Fix Left)) Left.Changes = Earlier.Concat(Left.Changes).ToList();
                else Known.Fixes[Refresh] = new Fix { At = At, Changes = Earlier };

                try { Save(); }
                catch (Exception x) { Program.Logger.Error($"PC check: could not save what was fixed: {x.Message}"); }

                return Wrong;
            }
        }

        /// <summary>The user said the new rate looks right: from now on Windows starts with it.</summary>
        public static string KeepScreens()
        {
            lock (Sync)
            {
                if (!Known.Fixes.TryGetValue(Refresh, out Fix Made)) return null;

                bool Kept = true;

                foreach (Change Each in Made.Changes)
                    if (Same(Each, Get(Each), Each.New)) Kept &= Set(Each, Each.New);

                return Kept ? null : "It works for now, but Windows did not save it, so it goes back when you sign out.";
            }
        }

        /// <summary>Puts back what a fix replaced. Returns what the user should know, or null when all of it went back.</summary>
        public static string Undo(string Id)
        {
            lock (Sync)
            {
                if (!Known.Fixes.TryGetValue(Id, out Fix Made)) return "There is nothing to undo.";

                try
                {
                    int Theirs = 0;
                    List<Change> Stuck = new List<Change>();

                    foreach (Change Each in Made.Changes)
                    {
                        string Now = Get(Each);

                        if (Same(Each, Now, Each.Old)) continue;
                        if ((Each.Kind == "screen" || Each.Kind == "mode") && Now == null) { Stuck.Add(Each); continue; } // not connected right now, or on the other power source
                        if (!Same(Each, Now, Each.New)) { Theirs++; continue; }
                        if (!Set(Each, Each.Old) || !Same(Each, Get(Each), Each.Old)) Stuck.Add(Each);
                    }

                    if (Stuck.Count > 0)
                    {
                        Made.Changes = Stuck;
                        Save();

                        return Id == PageFile ? "Nothing was changed: Windows needs an administrator's OK for this too." : Id == Refresh ? "A screen could not be put back. Connect it and try again." : Id == Power && Stuck.All(Each => Each.Kind == "mode" && Each.Target != PowerSource) ? $"The power mode was changed while the PC was on {(PowerSource == "mains" ? "battery" : "mains power")}. Switch back to that and press Undo again." : "Windows did not accept the old value. Try again.";
                    }

                    Known.Fixes.Remove(Id);

                    // Fixed and undone without a restart in between: Windows never noticed
                    if (Id == PageFile) Known.RestartSince = Made.At > Pc.StartedAt ? null : DateTime.UtcNow;

                    Save();

                    Program.Logger.Info($"PC check: the fix of {Id} was undone");

                    return Theirs > 0 ? "You have changed this setting yourself since then, so your own choice was kept." : null;
                }
                catch (Exception x)
                {
                    Program.Logger.Error($"PC check: could not undo {Id}: {x}");

                    return $"It did not work: {x.Message}";
                }
            }
        }

        /// <summary>
        /// Before a launch: a Roblox that has updated since the graphics card was fixed is a new program to Windows, so it gets the
        /// same choice. Costs nothing unless that fix is on.
        /// </summary>
        public static void KeepGraphics()
        {
            if (!System.Threading.Monitor.TryEnter(Sync, 200)) return; // a fix is waiting for its administrator prompt: never hold a launch up for that

            try
            {
                if (!Known.Fixes.TryGetValue(Graphics, out Fix Made)) return;

                List<Change> New = Pc.RobloxPrograms().Where(Each => !HasPreference(Each) && !Made.Changes.Any(Had => Had.Target == GraphicsKey + "|" + Each))
                    .Select(Each => new Change { Kind = "text", Target = GraphicsKey + "|" + Each, Old = Pc.UserValue(GraphicsKey, Each) as string, New = WantedPreference(Pc.UserValue(GraphicsKey, Each) as string) }).ToList();

                if (New.Count == 0) return;

                Made.Changes.AddRange(New);
                Save();

                foreach (Change Each in New) Set(Each, Each.New);

                Program.Logger.Info("PC check: the updated Roblox was set to use the strong graphics card too");
            }
            catch (Exception x) { Program.Logger.Error($"PC check: could not set the graphics card for the updated Roblox: {x.Message}"); }
            finally { System.Threading.Monitor.Exit(Sync); }
        }

        #endregion
    }
}
