using MoonSharp.Interpreter;
using RBX_Alt_Manager.UI;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Nexus
{
    /// <summary>
    /// Scripts the user writes in the app (Account Control, Scripts tab) and that run inside it, not in Roblox: plain Lua
    /// with functions to list accounts, launch and close them, and wait for their clients to connect.
    ///
    /// Each run has its own thread and its own Lua state. The state gets no file, process or library loading functions,
    /// so a script can only do what the functions registered in <see cref="ScriptRun"/> allow.
    /// </summary>
    public static partial class AppScripts
    {
        public const string Extension = ".lua";
        private const int MaxOutputLines = 2000, MaxWaitingLines = 400, MaxScriptBytes = 1024 * 1024;

        public static string Folder => Path.Combine(Program.DataFolder, "Scripts");

        /// <summary>What the scripts printed, newest last. Only changed on the interface thread.</summary>
        public static readonly ObservableCollection<string> Output = new ObservableCollection<string>();

        /// <summary>A script started or ended. May be raised on any thread.</summary>
        public static event Action RunsChanged;

        private static readonly Dictionary<string, ScriptRun> Runs = new Dictionary<string, ScriptRun>(StringComparer.OrdinalIgnoreCase);

        #region Saved scripts

        /// <summary>Whether a script may be called this: it becomes a file name in <see cref="Folder"/>.</summary>
        public static bool IsName(string Name) =>
            !string.IsNullOrWhiteSpace(Name) && Name.Length <= 60 && Name == Name.Trim() && Name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
            !Name.StartsWith(".") && !Name.EndsWith(".") && !ReservedNames.Contains(Name.Split('.')[0].ToUpperInvariant());

        private static readonly HashSet<string> ReservedNames = new HashSet<string>
        {
            "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        };

        private static string PathOf(string Name)
        {
            if (!IsName(Name)) throw new ArgumentException("That is not a usable script name.");

            return Path.Combine(Folder, Name + Extension);
        }

        public static List<string> Saved()
        {
            try
            {
                if (!Directory.Exists(Folder)) return new List<string>();

                return Directory.GetFiles(Folder, "*" + Extension).Select(Path.GetFileNameWithoutExtension).Where(IsName)
                    .OrderBy(Name => Name, StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException)
            {
                Program.Logger.Error($"Scripts: could not list {Folder}: {x.Message}");

                return new List<string>();
            }
        }

        public static string Read(string Name)
        {
            string Target = PathOf(Name);

            if (new FileInfo(Target).Length > MaxScriptBytes) throw new IOException("That script is larger than 1 MB.");

            return File.ReadAllText(Target);
        }

        public static void Save(string Name, string Code)
        {
            string Target = PathOf(Name);

            if (Encoding.UTF8.GetByteCount(Code ?? string.Empty) > MaxScriptBytes) throw new IOException("That script is larger than 1 MB.");

            Directory.CreateDirectory(Folder);
            File.WriteAllText(Target, Code ?? string.Empty, new UTF8Encoding(false));
        }

        public static void Delete(string Name)
        {
            string Target = PathOf(Name);

            if (File.Exists(Target)) File.Delete(Target);
        }

        /// <summary>Gives a saved script another name. Fails when that name is taken by a different script.</summary>
        public static void Rename(string Name, string To)
        {
            string Source = PathOf(Name), Target = PathOf(To);

            if (!string.Equals(Name, To, StringComparison.OrdinalIgnoreCase) && File.Exists(Target)) throw new IOException($"There is already a script called {To}.");

            File.Move(Source, Target);
        }

        public static bool Exists(string Name) => IsName(Name) && File.Exists(PathOf(Name));

        /// <summary>When the saved script was last written, to notice that it was changed outside the app.</summary>
        public static DateTime Written(string Name)
        {
            try { return Exists(Name) ? File.GetLastWriteTimeUtc(PathOf(Name)) : DateTime.MinValue; }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { return DateTime.MinValue; }
        }

        #endregion

        #region Running

        public static bool IsRunning(string Name)
        {
            lock (Runs) return Name != null && Runs.ContainsKey(Name);
        }

        public static List<string> Running()
        {
            lock (Runs) return Runs.Keys.ToList();
        }

        /// <summary>
        /// Starts a script under a name. One name runs once at a time: false when it is running already. With EndsPanicStop off (a phone
        /// asked for it) it is also false while the panic stop is on, and the panic stop stays on.
        /// </summary>
        public static bool Start(string Name, string Code, bool EndsPanicStop = true)
        {
            ScriptRun Run;

            lock (Runs)
            {
                if (Runs.ContainsKey(Name)) return false;
                if (!EndsPanicStop && AccountManager.Halted) return false; // under the lock: a panic stop from here on finds the script in Runs, and stops it

                Runs[Name] = Run = new ScriptRun(Name, Code ?? string.Empty);
            }

            if (EndsPanicStop) AccountManager.Resume(); // the user runs it, so it may launch accounts again after a panic stop
            Run.Begin();
            Changed();

            return true;
        }

        /// <summary>Asks a script to stop. It ends at its next step, or as soon as the function it is waiting in returns.</summary>
        public static void Stop(string Name)
        {
            ScriptRun Run;

            lock (Runs)
                if (!Runs.TryGetValue(Name ?? string.Empty, out Run)) return;

            Run.Stop();
        }

        public static void StopAll()
        {
            List<ScriptRun> All;

            lock (Runs) All = Runs.Values.ToList();

            foreach (ScriptRun Run in All) Run.Stop();
        }

        internal static void Ended(ScriptRun Run)
        {
            lock (Runs)
                if (Runs.TryGetValue(Run.Name, out ScriptRun Current) && Current == Run) Runs.Remove(Run.Name);

            Changed();
        }

        private static void Changed()
        {
            try { RunsChanged?.Invoke(); }
            catch (Exception x) { Program.Logger.Error($"Scripts: a listener failed: {x.Message}"); }
        }

        #endregion

        #region Output

        // Lines wait here until the interface thread takes them, a batch at a time and at most ten times a second, as
        // work that ranks below clicks and repainting: a script that prints in a tight loop must not freeze the window,
        // or the Stop button with it.
        private static readonly List<string> Waiting = new List<string>();
        private static bool FlushPosted;
        private static int Dropped;

        private const int KeptLines = 15;

        /// <summary>The newest lines of the output, for a phone. May be read on any thread.</summary>
        internal static volatile string[] LastLines = Array.Empty<string>();

        /// <summary>Empties the output, on phones too. Interface thread.</summary>
        public static void ClearOutput()
        {
            Output.Clear();
            LastLines = Array.Empty<string>();
        }

        /// <summary>Adds a line to the output. Safe from any thread. Lines printed faster than they can be shown are left out, unless <paramref name="Always"/> is set (how a script ended must not be one of them; of a long text its first lines).</summary>
        public static void Print(string Name, string Text, bool Always = false)
        {
            // Lines only carry their script's name while several scripts run at once, when it is needed to tell them apart
            bool Several;

            lock (Runs) Several = Runs.Count > 1;

            string Stamp = Several ? $"{DateTime.Now:HH:mm:ss}  [{Name}] " : $"{DateTime.Now:HH:mm:ss}  ";

            int Added = 0;

            lock (Waiting)
            {
                foreach (string Line in (Text ?? string.Empty).Replace("\r\n", "\n").Split('\n'))
                {
                    if (Waiting.Count >= MaxWaitingLines && !(Always && Added < 20))
                    {
                        Dropped++;
                        continue;
                    }

                    Added++;

                    Waiting.Add(Stamp + (Line.Length > 4000 ? Line.Substring(0, 4000) + "..." : Line));
                }

                if (FlushPosted) return;

                FlushPosted = true;
            }

            Task.Delay(100).ContinueWith(Later =>
            {
                System.Windows.Threading.Dispatcher Target = Ui.Dispatcher;

                if (Target != null && !Target.HasShutdownStarted) Target.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(Flush));
            });
        }

        private static void Flush()
        {
            List<string> Lines;
            int Lost;

            lock (Waiting)
            {
                Lines = new List<string>(Waiting);
                Lost = Dropped;

                Waiting.Clear();
                Dropped = 0;
                FlushPosted = false;
            }

            if (Lost > 0) Lines.Insert(Math.Min(Lines.Count, MaxWaitingLines), $"{DateTime.Now:HH:mm:ss}  ({Lost} more lines were printed faster than they could be shown, and were left out)");

            for (int Spare = Output.Count + Lines.Count - MaxOutputLines; Spare > 0 && Output.Count > 0; Spare--) Output.RemoveAt(0);

            foreach (string Line in Lines) Output.Add(Line);

            LastLines = LastLines.Concat(Lines.TakeLast(KeptLines)).TakeLast(KeptLines).ToArray();
        }

        #endregion

#if DEBUG
        /// <summary>
        /// Tests only: RAM_TEST_SCRIPT names a script file, which is run once the app is up. What it prints goes to the
        /// same path with ".out" added, and ".done" is written when it ends. Creating ".stop" there presses Stop.
        /// </summary>
        public static void RunTestScript()
        {
            if (Environment.GetEnvironmentVariable("RAM_TEST_SWITCH") is string Switches) Task.Run(() => FollowTestSwitches(Switches));

            string Source = Environment.GetEnvironmentVariable("RAM_TEST_SCRIPT");

            if (string.IsNullOrEmpty(Source) || !File.Exists(Source)) return;

            ScriptRun.TestOutput = Source + ".out";

            File.WriteAllText(ScriptRun.TestOutput, string.Empty);

            RunsChanged += () =>
            {
                if (!IsRunning("test")) File.WriteAllText(Source + ".done", "done");
            };

            Start("test", File.ReadAllText(Source));

            Task.Run(async () =>
            {
                while (!File.Exists(Source + ".stop")) await Task.Delay(100);

                Stop("test");
            });
        }

        // Tests only: RAM_TEST_SWITCH names a file that, once it is there, holds "gamma Shared true": what a click on that box
        // does, which cannot be done from outside. The file is gone when it is done.
        private static async Task FollowTestSwitches(string FileName)
        {
            while (true)
            {
                await Task.Delay(50);

                try
                {
                    if (!File.Exists(FileName)) continue;

                    string[] Words = File.ReadAllText(FileName).Split(' ');

                    if (Words.Length != 3) continue; // still being written

                    System.Windows.Application.Current.Dispatcher.Invoke(() => typeof(ControlledAccount).GetProperty(Words[1]).SetValue(NexusServer.Find(Words[0]), bool.Parse(Words[2])));
                    NexusServer.SaveAccounts();
                    File.Delete(FileName);
                }
                catch (IOException) { } // being written
            }
        }
#endif
    }

    /// <summary>One run of one script.</summary>
    internal sealed partial class ScriptRun
    {
        // How many Lua steps run before the script is paused to see whether it was asked to stop
        private const int StepsBetweenChecks = 1000;
        private const double DefaultWaitSeconds = 120, LongestWaitSeconds = 7 * 24 * 3600;
        private const long MemoryLimitBytes = 512L * 1024 * 1024;

        // Everything a script may see besides the app's own functions. Whatever else the interpreter brought is removed.
        private static readonly Dictionary<string, string[]> Allowed = new Dictionary<string, string[]>
        {
            [""] = new[] { "_G", "_VERSION", "assert", "error", "ipairs", "next", "pairs", "pcall", "print", "select", "tonumber", "tostring", "type", "unpack", "string", "table", "math", "os", "bit32" },
            ["string"] = new[] { "byte", "char", "find", "format", "gmatch", "gsub", "len", "lower", "match", "rep", "reverse", "sub", "upper" },
            ["table"] = new[] { "concat", "insert", "pack", "remove", "sort", "unpack" },
            ["os"] = new[] { "clock", "date", "difftime", "time" },
        };

        // table.sort and string.gsub call back into the script (the comparing and the replacing function). Done by the
        // interpreter that cannot be interrupted, so they are written in Lua here instead. string.rep gets a size limit.
        private const string Prelude = @"
local type, error, tostring, select = type, error, tostring, select
local find, sub, concat, rawgsub, rawrep, unpack = string.find, string.sub, table.concat, string.gsub, string.rep, table.unpack or unpack

function table.sort(list, before)
	if type(list) ~= 'table' then error(""table.sort needs a table"", 2) end
	if before ~= nil and type(before) ~= 'function' then error(""table.sort's second value must be a function"", 2) end

	-- Sorted between two tables of its own and copied back at the end, so a comparing function that fails half way
	-- leaves the list as it was
	local count, from, to, width = #list, {}, {}, 1

	for index = 1, count do from[index] = list[index] end

	while width < count do
		local start = 1

		while start <= count do
			local middle, stop = start + width, start + 2 * width

			if middle > count + 1 then middle = count + 1 end
			if stop > count + 1 then stop = count + 1 end

			local left, right, at = start, middle, start

			while left < middle and right < stop do
				local swap

				if before then swap = before(from[right], from[left]) else swap = from[right] < from[left] end

				if swap then
					to[at] = from[right]
					right = right + 1
				else
					to[at] = from[left]
					left = left + 1
				end

				at = at + 1
			end

			while left < middle do to[at] = from[left] left = left + 1 at = at + 1 end
			while right < stop do to[at] = from[right] right = right + 1 at = at + 1 end

			start = start + 2 * width
		end

		from, to = to, from
		width = width * 2
	end

	for index = 1, count do list[index] = from[index] end
end

local rawunpack = unpack

local function capped(list, first, last)
	first, last = first or 1, last or #list

	if type(first) ~= 'number' or type(last) ~= 'number' then error('unpack needs numbers for where to start and stop', 2) end
	if last - first >= 10000 then error('unpack: more than 10000 values at once', 2) end

	return rawunpack(list, first, last)
end

_G.unpack = capped
table.unpack = capped

function string.gsub(text, pattern, with, most)
	if type(with) ~= 'function' then return rawgsub(text, pattern, with, most) end

	text = tostring(text)

	if most ~= nil then
		most = tonumber(most)

		if not most then error(""string.gsub's fourth value must be a number"", 2) end
	end

	if sub(pattern, 1, 1) == '^' and (not most or most > 1) then most = 1 end

	local out, position, count = {}, 1, 0

	while position <= #text + 1 and (not most or count < most) do
		local found = { find(text, pattern, position) }
		local first, last = found[1], found[2]

		if not first then break end

		local whole = sub(text, first, last)
		local value

		if #found > 2 then value = with(unpack(found, 3)) else value = with(whole) end

		if value == nil or value == false then
			value = whole
		elseif type(value) ~= 'string' and type(value) ~= 'number' then
			error('string.gsub: the function gave a ' .. type(value) .. ' to put in, it must be text or a number', 2)
		end

		out[#out + 1] = sub(text, position, first - 1)
		out[#out + 1] = tostring(value)
		count = count + 1

		if last >= first then
			position = last + 1
		else
			out[#out + 1] = sub(text, first, first)
			position = first + 1
		end
	end

	out[#out + 1] = sub(text, position)

	return concat(out), count
end

function string.rep(text, times, between)
	text, times = tostring(text), tonumber(times) or 0

	if times > 0 and (#text + #tostring(between or '')) * times > 1000000 then error('string.rep: the result would be longer than a million characters', 2) end

	return rawrep(text, times, between)
end
";

        public readonly string Name;

        private readonly string Code;
        private readonly CancellationTokenSource Stopping = new CancellationTokenSource();
        private Script Lua;
        private Table AccountMethods;

#if DEBUG
        internal static string TestOutput;
#endif

        public ScriptRun(string Name, string Code)
        {
            this.Name = Name;
            this.Code = Code;
        }

        // Its own, roomy stack: reading a script with absurdly deep brackets must not be able to run the app out of stack
        public void Begin() => new Thread(Run, 16 * 1024 * 1024) { IsBackground = true, Name = $"Script {Name}" }.Start();

        public void Stop() => Stopping.Cancel(); // never disposed, so this is safe at any time

        private void Tell(string Text) => Say(Text, true);

        private void Say(string Text) => Say(Text, false);

        private void Say(string Text, bool Always)
        {
#if DEBUG
            if (TestOutput != null)
                lock (typeof(ScriptRun)) File.AppendAllText(TestOutput, Text + "\n");
#endif

            AppScripts.Print(Name, Text, Always);
        }

        private void Run()
        {
            Stopwatch Took = Stopwatch.StartNew();

            try
            {
                // No io, no os.execute, no load/require/dofile. Also no coroutines and no metatables: code that the
                // interpreter's own functions call back into (a coroutine's body, a metamethod) cannot be interrupted, so
                // Stop would not work on it and it could run the whole app out of stack.
                Lua = new Script(CoreModules.Preset_HardSandbox | CoreModules.ErrorHandling | CoreModules.OS_Time);
                Lua.Options.DebugPrint = Say;

                Confine();
                Register();

                MemoryAtStart = GC.GetTotalMemory(false);

                Coroutine Main = Lua.CreateCoroutine(Lua.LoadString(Code, null, Name)).Coroutine;

                Main.AutoYieldCounter = StepsBetweenChecks;

                Program.Logger.Info($"Scripts: {Name} started");
                Tell("Started.");

                while (!Stopping.IsCancellationRequested)
                {
                    Main.Resume();

                    if (Main.State == CoroutineState.Dead)
                    {
                        if (Handlers.Count > 0)
                        {
                            Main = null;
                            Tell("Now waiting for something to happen. It runs until you stop it.");
                            Attend(null);
                        }

                        break;
                    }

                    if (OverMemory())
                    {
                        Lua = null;
                        Main = null;
                        GC.Collect();

                        throw new ScriptRuntimeException("the script used too much memory (over 512 MB) and was stopped");
                    }
                }

                Tell(Stopping.IsCancellationRequested ? "Stopped." : $"Finished after {Describe(Took.Elapsed)}.");
            }
            catch (SyntaxErrorException x) { Tell($"This script has a mistake and was not run: {x.DecoratedMessage ?? x.Message}"); }
            catch (InterpreterException x)
            {
                Tell(Stopping.IsCancellationRequested && !x.Message.Contains("too much memory") ? "Stopped." : $"Error: {x.DecoratedMessage ?? x.Message}");
            }
            catch (IndexOutOfRangeException) when (!Stopping.IsCancellationRequested) { Tell("Error: a function called itself too many times (stack overflow)."); }
            catch (OutOfMemoryException)
            {
                Lua = null;
                GC.Collect();

                Tell("Error: the script used too much memory and was stopped.");
            }
            catch (Exception x)
            {
                if (Stopping.IsCancellationRequested) Tell("Stopped.");
                else
                {
                    Program.Logger.Error($"Scripts: {Name} failed: {x}");
                    Tell($"Error: {x.Message}");
                }
            }
            finally
            {
                Program.Logger.Info($"Scripts: {Name} ended");

                AppScripts.Ended(this);
            }
        }

        private static string Describe(TimeSpan Time) =>
            Time.TotalSeconds < 1 ? "less than a second" : Time.TotalMinutes < 1 ? $"{Time.TotalSeconds:0} s" : $"{(int)Time.TotalMinutes} min {Time.Seconds} s";

        #region What scripts can call

        private void Confine()
        {
            foreach (KeyValuePair<string, string[]> Each in Allowed)
            {
                Table Library = Each.Key.Length == 0 ? Lua.Globals : Lua.Globals.Get(Each.Key).Table;

                if (Library == null) continue;

                foreach (DynValue Key in Library.Keys.ToList())
                    if (Key.Type != DataType.String || !Each.Value.Contains(Key.String)) Library.Remove(Key);
            }

            Lua.DoString(Prelude, null, "built in");
        }

        private void Register()
        {
            AccountMethods = new Table(Lua);

            void Add(string FunctionName, Func<CallbackArguments, DynValue> Work, bool Method = true)
            {
                DynValue Function = DynValue.NewCallback((Context, Arguments) =>
                {
                    CheckStopped();

                    try { return Work(Arguments); }
                    catch (OperationCanceledException) { throw Halt(); }
                }, FunctionName);

                Lua.Globals[FunctionName] = Function;

                if (Method) AccountMethods[FunctionName] = Function; // so Launch(Account, ...) can also be written Account:Launch(...)
            }

            Add("GetAccounts", GetAccounts, false);
            Add("GetAccount", GetAccount, false);
            Add("Wait", WaitSeconds, false);
            Add("Stop", Arguments => { Stop(); throw Halt(); }, false);

            Add("Launch", Launch);
            Add("Close", Close);
            Add("IsConnected", Arguments => DynValue.NewBoolean(Every(Targets(Arguments, 0, "IsConnected"), Each => Controlled(Each)?.IsOnline == true)));
            Add("IsReady", Arguments => DynValue.NewBoolean(Every(Targets(Arguments, 0, "IsReady"), Each => IsReady(Controlled(Each)))));
            Add("WaitForConnection", Arguments => WaitFor(Arguments, "WaitForConnection", Each => Each.IsOnline));
            Add("WaitForReady", Arguments => WaitFor(Arguments, "WaitForReady", IsReady));
            Add("WaitForDisconnect", Arguments => WaitFor(Arguments, "WaitForDisconnect", Each => !Each.IsOnline));
            Add("AddToAccountControl", AddToControl);
            Add("Execute", Execute);
            Add("Message", Message);
            Add("SetAlias", SetAlias);

            RegisterEvents(Add);

            Lua.Globals["wait"] = Lua.Globals["Wait"];
        }

        // All of them, and there is at least one: an empty list is not "everyone is connected"
        private static bool Every(List<Account> Who, Func<Account, bool> Fits) => Who.Count > 0 && Who.All(Fits);

        private void CheckStopped()
        {
            if (Stopping.IsCancellationRequested) throw Halt();

            if (OverMemory())
            {
                Stop(); // an error alone could be caught by the script's pcall
                throw new ScriptRuntimeException("the script used too much memory (over 512 MB) and was stopped");
            }
        }

        private long MemoryAtStart;

        // A script that keeps filling a table would otherwise take the app down with it. Looked at after every few
        // hundred steps and on every call into the app. The quick figure includes what is only waiting to be cleared
        // away, so it is checked again, properly, before a script is ended over it.
        private bool OverMemory() =>
            GC.GetTotalMemory(false) - MemoryAtStart > MemoryLimitBytes && GC.GetTotalMemory(true) - MemoryAtStart > MemoryLimitBytes;

        private static ScriptRuntimeException Halt() => new ScriptRuntimeException("the script was stopped");

        private static ScriptRuntimeException Wrong(string Message) => new ScriptRuntimeException(Message);

        // Waits without holding the script past a Stop
        private void Pause(TimeSpan Time)
        {
            if (Time < TimeSpan.Zero) Time = TimeSpan.Zero;

            if (Stopping.Token.WaitHandle.WaitOne(Time)) throw Halt();
        }

        private static List<Account> AllAccounts()
        {
            List<Account> All = null;

            Ui.Invoke(() => All = AccountManager.AccountsList.ToList()); // the list belongs to the interface thread

            return All ?? new List<Account>();
        }

        private static ControlledAccount Controlled(Account Linked)
        {
            lock (NexusServer.Accounts) return NexusServer.Accounts.Find(Each => Each.LinkedAccount == Linked);
        }

        private static bool IsReady(ControlledAccount Account) => Account != null && Account.IsOnline && Account.Ready;

        private static bool Same(string Have, string Want) => string.Equals(Have ?? "", Want, StringComparison.OrdinalIgnoreCase);

        // Groups may carry a number in front that only orders them ("2 Farmers"); the name without it fits as well
        private static bool SameGroup(string Have, string Want) => Same(Have, Want) || Same(GroupTitleConverter.Title(Have ?? ""), Want);

        private DynValue Describe(Account Linked)
        {
            Table Row = new Table(Lua);

            Fill(Row, Linked);

            Row.MetaTable = new Table(Lua) { ["__index"] = AccountMethods, ["__tostring"] = DynValue.NewCallback((Context, Arguments) => DynValue.NewString(Linked.Username ?? "")) };

            return DynValue.NewTable(Row);
        }

        private static void Fill(Table Row, Account Linked)
        {
            ControlledAccount Control = Controlled(Linked);

            Row["Username"] = Linked.Username ?? "";
            Row["DisplayName"] = Linked.DisplayName ?? "";
            Row["Alias"] = Linked.Alias ?? "";
            Row["Description"] = Linked.Description ?? "";
            Row["Group"] = Linked.Group ?? "";
            Row["UserId"] = (double)Linked.UserID;
            Row["SignedIn"] = !Linked.NeedsLogin;
            Row["InAccountControl"] = Control != null;
            Row["Connected"] = Control?.IsOnline == true;
            Row["Ready"] = IsReady(Control);
            Row["JobId"] = Control?.IsOnline == true ? Control.InGameJobId ?? "" : "";
            Row["LockedBy"] = Control?.LockedBy ?? "";
        }

        private static readonly string[] FilterKeys = { "Username", "Group", "Alias", "Description", "Match", "Connected", "Ready", "InAccountControl", "SignedIn", "Exclude" };

        // GetAccounts()                      every account
        // GetAccounts("Farmers")             those whose username, group or alias is that
        // GetAccounts({ Group = "Farmers" }) those that fit everything in the table
        // GetAccounts({ Group = "Farmers", Exclude = { Alias = "Done", Username = { "bob", "amy" } } })
        //                                    and leaves out every account that fits anything Exclude lists
        private DynValue GetAccounts(CallbackArguments Arguments)
        {
            DynValue Filter = Arguments.Count > 0 ? Arguments[0] : DynValue.Nil;
            Func<Account, bool> Fits;

            if (Filter.IsNil()) Fits = Each => true;
            else if (Filter.Type == DataType.String) Fits = Named(Filter.String);
            else if (Filter.Type == DataType.Table && !IsAccountRow(Filter)) Fits = Filtering(Filter.Table, false);
            else throw Wrong("GetAccounts takes nothing, a name, or a table such as { Group = \"Farmers\" }.");

            Table Found = new Table(Lua);

            foreach (Account Each in AllAccounts().Where(Fits)) Found.Append(Describe(Each));

            return DynValue.NewTable(Found);
        }

        // A plain name fits a username, a group or an alias
        private static Func<Account, bool> Named(string Name)
        {
            string Want = Name.Trim();

            return Each => Same(Each.Username, Want) || SameGroup(Each.Group, Want) || Same(Each.Alias, Want);
        }

        // An account table GetAccounts gave (it carries the account methods), not a filter someone wrote
        private bool IsAccountRow(DynValue Value) =>
            Value.Type == DataType.Table && Value.Table.MetaTable != null && Value.Table.MetaTable.RawGet("__index")?.Type == DataType.Table &&
            Value.Table.MetaTable.RawGet("__index").Table == AccountMethods;

        // A filter table. Normally an account has to fit everything in it; for Exclude (Any) fitting one thing is enough
        private Func<Account, bool> Filtering(Table Filter, bool Any)
        {
            string Where = Any ? "GetAccounts' Exclude" : "GetAccounts";

            foreach (TablePair Pair in Filter.Pairs)
                if (Pair.Key.Type != DataType.String || !FilterKeys.Contains(Pair.Key.String))
                    throw Wrong($"{Where} does not know the filter '{Pair.Key.ToPrintString()}'. It knows: {string.Join(", ", FilterKeys)}.");

            // Text filters take one text or a list of them, and then any of them fits
            List<string> Texts(string Key)
            {
                DynValue Value = Filter.Get(Key);

                if (Value.IsNil()) return null;
                if (Value.Type == DataType.String || Value.Type == DataType.Number) return new List<string> { Value.CastToString().Trim() };

                if (Value.Type == DataType.Table)
                {
                    if (IsAccountRow(Value)) return new List<string> { Value.Table.Get("Username").CastToString() ?? "" };

                    List<string> List = new List<string>();

                    foreach (TablePair Pair in Value.Table.Pairs)
                    {
                        DynValue Item = Pair.Value;

                        if (Pair.Key.Type != DataType.Number) throw Wrong($"{Where}: {Key} must be text or a list of texts.");
                        if (Item.Type == DataType.String || Item.Type == DataType.Number) List.Add(Item.CastToString().Trim());
                        else if (IsAccountRow(Item)) List.Add(Item.Table.Get("Username").CastToString() ?? "");
                        else throw Wrong($"{Where}: {Key} must be text or a list of texts.");
                    }

                    if (List.Count == 0) throw Wrong($"{Where}: {Key} is an empty list.");

                    return List;
                }

                throw Wrong($"{Where}: {Key} must be text or a list of texts.");
            }

            bool? Flag(string Key)
            {
                DynValue Value = Filter.Get(Key);

                if (Value.IsNil()) return null;
                if (Value.Type != DataType.Boolean) throw Wrong($"{Where}: {Key} must be true or false.");

                return Value.Boolean;
            }

            static bool Contains(string Have, string Part) => (Have ?? "").IndexOf(Part, StringComparison.OrdinalIgnoreCase) >= 0;

            List<Func<Account, bool>> Tests = new List<Func<Account, bool>>();

            List<string> Username = Texts("Username"), Group = Texts("Group"), Alias = Texts("Alias"), Description = Texts("Description"), Match = Texts("Match");
            bool? Connected = Flag("Connected"), Ready = Flag("Ready"), InControl = Flag("InAccountControl"), SignedIn = Flag("SignedIn");

            if (Username != null) Tests.Add(Each => Username.Any(Want => Same(Each.Username, Want)));
            if (Group != null) Tests.Add(Each => Group.Any(Want => SameGroup(Each.Group, Want)));
            if (Alias != null) Tests.Add(Each => Alias.Any(Want => Same(Each.Alias, Want)));
            if (Description != null) Tests.Add(Each => Description.Any(Want => Contains(Each.Description, Want)));
            if (Match != null) Tests.Add(Each => Match.Any(Want => Same(Each.Username, Want) || SameGroup(Each.Group, Want) || Same(Each.Alias, Want) || Contains(Each.Description, Want)));
            if (SignedIn != null) Tests.Add(Each => SignedIn != Each.NeedsLogin);
            if (InControl != null) Tests.Add(Each => InControl == (Controlled(Each) != null));
            if (Connected != null) Tests.Add(Each => Connected == (Controlled(Each)?.IsOnline == true));
            if (Ready != null) Tests.Add(Each => Ready == IsReady(Controlled(Each)));

            DynValue Leave = Filter.Get("Exclude");

            if (!Leave.IsNil())
            {
                if (Any) throw Wrong("GetAccounts: an Exclude cannot hold another Exclude.");

                Func<Account, bool> Excluded = Excluding(Leave);

                Tests.Add(Each => !Excluded(Each));
            }

            return Any ? Each => Tests.Any(Test => Test(Each)) : Each => Tests.All(Test => Test(Each));
        }

        // What Exclude takes out: a name, an account, a table of filters (fitting any one of them is enough),
        // or a list of those, where a table in the list is a whole filter (it must all fit)
        private Func<Account, bool> Excluding(DynValue Leave)
        {
            if (Leave.Type == DataType.String || Leave.Type == DataType.Number) return Named(Leave.CastToString());
            if (IsAccountRow(Leave)) return Named(Leave.Table.Get("Username").CastToString() ?? "");
            if (Leave.Type != DataType.Table) throw Wrong("GetAccounts: Exclude must be a name, an account, a table such as { Group = \"Mains\" }, or a list of those.");

            bool Numbered = false, Named_ = false;

            foreach (TablePair Pair in Leave.Table.Pairs)
                if (Pair.Key.Type == DataType.Number) Numbered = true; else Named_ = true;

            if (Numbered && Named_) throw Wrong("GetAccounts: Exclude is either a list, or a table of filters such as { Group = \"Mains\" }, not both at once.");
            if (!Numbered) return Filtering(Leave.Table, true);

            List<Func<Account, bool>> Each_ = new List<Func<Account, bool>>();

            foreach (DynValue Item in Leave.Table.Values)
            {
                if (Item.Type == DataType.String || Item.Type == DataType.Number) Each_.Add(Named(Item.CastToString()));
                else if (IsAccountRow(Item)) Each_.Add(Named(Item.Table.Get("Username").CastToString() ?? ""));
                else if (Item.Type == DataType.Table)
                {
                    if (!Item.Table.Get("Exclude").IsNil()) throw Wrong("GetAccounts: an Exclude cannot hold another Exclude.");

                    Each_.Add(Filtering(Item.Table, false));
                }
                else throw Wrong("GetAccounts: Exclude's list may only hold names, accounts and filter tables.");
            }

            return Each => Each_.Any(Test => Test(Each));
        }

        private DynValue GetAccount(CallbackArguments Arguments)
        {
            if (Arguments.Count == 0 || Arguments[0].Type != DataType.String) throw Wrong("GetAccount takes a username.");

            Account Found = AllAccounts().Find(Each => Same(Each.Username, Arguments[0].String.Trim()));

            return Found == null ? DynValue.Nil : Describe(Found);
        }

        // One account from an argument: a username, or a table GetAccounts gave
        private static Account One(DynValue Value, List<Account> All, string Function)
        {
            string Username =
                Value.Type == DataType.String ? Value.String :
                Value.Type == DataType.Table && Value.Table.Get("Username").Type == DataType.String ? Value.Table.Get("Username").String :
                throw Wrong($"{Function} needs an account: a username, or an account from GetAccounts.");

            return All.Find(Each => Same(Each.Username, Username.Trim())) ?? throw Wrong($"{Function}: there is no account called '{Username}'.");
        }

        // One or several accounts from an argument: a username, an account, or a list of either
        private static List<Account> Targets(CallbackArguments Arguments, int Index, string Function)
        {
            DynValue Value = Arguments.Count > Index ? Arguments[Index] : DynValue.Nil;
            List<Account> All = AllAccounts();

            if (Value.Type == DataType.Table && Value.Table.Get("Username").IsNil())
            {
                List<Account> Found = new List<Account>();

                foreach (DynValue Each in Value.Table.Values)
                {
                    Account Next = One(Each, All, Function);

                    if (!Found.Contains(Next)) Found.Add(Next);
                }

                return Found;
            }

            return new List<Account> { One(Value, All, Function) };
        }

        private static double Number(CallbackArguments Arguments, int Index, double Otherwise, string What)
        {
            DynValue Value = Arguments.Count > Index ? Arguments[Index] : DynValue.Nil;

            if (Value.IsNil()) return Otherwise;

            double? Given = Value.CastToNumber();

            if (Given == null || double.IsNaN(Given.Value)) throw Wrong($"{What} must be a number.");

            return Given.Value;
        }

        private static string Text(CallbackArguments Arguments, int Index, string What, bool Needed = true)
        {
            DynValue Value = Arguments.Count > Index ? Arguments[Index] : DynValue.Nil;

            if (Value.IsNil() && !Needed) return null;
            if (Value.Type != DataType.String && Value.Type != DataType.Number) throw Wrong($"{What} must be text.");

            return Value.CastToString();
        }

        // Wait(Seconds) -> how long it really was
        private DynValue WaitSeconds(CallbackArguments Arguments)
        {
            double Seconds = Math.Max(0.01, Math.Min(LongestWaitSeconds, Number(Arguments, 0, 0.05, "Wait's time")));
            Stopwatch Took = Stopwatch.StartNew();

            if (InHandler || Handlers.Count == 0) Pause(TimeSpan.FromSeconds(Seconds));
            else Attend(TimeSpan.FromSeconds(Seconds)); // what its functions listen for is handled meanwhile

            return DynValue.NewNumber(Took.Elapsed.TotalSeconds);
        }

        // Launch(Account, PlaceId, JobId) -> true, or false and why
        private DynValue Launch(CallbackArguments Arguments)
        {
            Account Target = One(Arguments.Count > 0 ? Arguments[0] : DynValue.Nil, AllAccounts(), "Launch");
            double Place = Number(Arguments, 1, double.NaN, "Launch's place id");
            string Job = Text(Arguments, 2, "Launch's job id", false);

            if (double.IsNaN(Place) || Place < 1 || Place > 9e15 || Place != Math.Floor(Place)) throw Wrong("Launch needs a place id, for example Launch(Account, 4483381587).");
            if (Job != null && Job.Length > 200) throw Wrong("Launch's job id is too long.");

            ControlledAccount Control = Controlled(Target);

            if (Control != null)
            {
                // An account that was just freed is having its Roblox closed: a Roblox started now would be closed with it
                if (Control.Closing) return DynValue.NewTuple(DynValue.False, DynValue.NewString("its Roblox is still being closed, try again in a few seconds"));

                Control.LastPing = DateTime.Now; // gives auto relaunch its usual wait before it looks at this account
            }

            Target.LaunchedByUserAt = DateTime.UtcNow; // the user's script counts as the user: a schedule leaves this game open

            Task<string> Started = Task.Run(() => NexusServer.Launcher(Target, (long)Place, Job ?? string.Empty, false));
            string Result;

            try
            {
                Started.Wait(Stopping.Token);

                Result = Started.Result ?? string.Empty;
            }
            catch (OperationCanceledException) { throw; } // stopped while the launch was under way: the launch itself carries on
            catch (AggregateException x)
            {
                Exception Cause = x.GetBaseException();

                Program.Logger.Error($"Scripts: {Name} could not launch {Target.Username}: {Cause}");
                Result = "ERROR: " + Cause.Message;
            }

            if (Result == "Success") return DynValue.True;

            return DynValue.NewTuple(DynValue.False, DynValue.NewString(Result.StartsWith("ERROR: ") ? Result.Substring(7) : Result));
        }

        // Close(Accounts) -> how many Roblox clients were closed
        private DynValue Close(CallbackArguments Arguments)
        {
            List<Account> Who = Targets(Arguments, 0, "Close");
            int Closed = Who.Sum(Each => NexusServer.CloseClient(Each));

            Pause(TimeSpan.FromSeconds(1.5)); // a Roblox that was only just started may not exist yet, or still be its launcher

            return DynValue.NewNumber(Closed + Who.Sum(Each => NexusServer.CloseClient(Each)));
        }

        // WaitForConnection(Accounts, Seconds) -> true, or false and the usernames that did not make it
        private DynValue WaitFor(CallbackArguments Arguments, string Function, Func<ControlledAccount, bool> There)
        {
            List<Account> Who = Targets(Arguments, 0, Function);
            double Seconds = Math.Max(0, Math.Min(LongestWaitSeconds, Number(Arguments, 1, DefaultWaitSeconds, $"{Function}'s time")));
            Stopwatch Took = Stopwatch.StartNew();

            if (Who.Count == 0) throw Wrong($"{Function} was given an empty list of accounts, so there is nobody to wait for.");
            if (!NexusServer.Running) throw Wrong($"{Function}: Account Control is switched off, so no client can connect. Switch it on first.");

            foreach (Account Each in Who)
                if (Controlled(Each) == null)
                    throw Wrong($"{Function}: {Each.Username} is not in Account Control, so its client cannot connect. Add it there, or call AddToAccountControl first.");

            while (true)
            {
                List<Account> Missing = Who.Where(Each => { ControlledAccount Control = Controlled(Each); return Control == null || !There(Control); }).ToList();

                if (Missing.Count == 0) return DynValue.True;

                if (Took.Elapsed.TotalSeconds >= Seconds)
                {
                    Table Names = new Table(Lua);

                    foreach (Account Each in Missing) Names.Append(DynValue.NewString(Each.Username));

                    return DynValue.NewTuple(DynValue.False, DynValue.NewTable(Names));
                }

                Pause(TimeSpan.FromMilliseconds(200));
            }
        }

        // AddToAccountControl(Accounts) -> how many were not there already
        private DynValue AddToControl(CallbackArguments Arguments)
        {
            List<Account> Who = Targets(Arguments, 0, "AddToAccountControl");
            int Added = 0;

            Ui.Invoke(() => Added = NexusServer.AddAccounts(Who)); // the list is loaded and saved on the interface thread

            return DynValue.NewNumber(Added);
        }

        private static List<ControlledAccount> Online(List<Account> Who) =>
            Who.Select(Controlled).Where(Each => Each != null && Each.IsOnline).ToList();

        // Execute(Accounts, Code) -> how many connected clients it was sent to
        private DynValue Execute(CallbackArguments Arguments)
        {
            List<ControlledAccount> Clients = Online(Targets(Arguments, 0, "Execute"));
            string Source = Text(Arguments, 1, "Execute's code");

            int Sent = 0;

            foreach (ControlledAccount Each in Clients)
                try
                {
                    Each.SendMessage($"execute {Source}");
                    Sent++;
                }
                catch (Exception x) { Program.Logger.Error($"Scripts: {Name} could not send code to {Each.Username}: {x.Message}"); }

            return DynValue.NewNumber(Sent);
        }

        // SetAlias(Accounts, Text) -> how many accounts it was set on. "" clears it
        private DynValue SetAlias(CallbackArguments Arguments)
        {
            List<Account> Who = Targets(Arguments, 0, "SetAlias");
            string Alias = Text(Arguments, 1, "SetAlias's alias").Trim(); // the GetAccounts filter trims what it looks for

            if (Alias.Length > 50) throw Wrong("SetAlias's alias is too long (50 characters at most).");

            int Changed = 0;

            Ui.Invoke(() => // accounts are shown and saved on the interface thread
            {
                foreach (Account Each in Who)
                {
                    Each.Alias = Alias;

                    if (Each.Alias == Alias) Changed++;
                }
            });

            // The account tables the script already holds show the new alias as well
            DynValue Given = Arguments[0];

            if (Given.Type == DataType.Table)
            {
                if (Given.Table.RawGet("Username") != null) Given.Table["Alias"] = Alias;
                else
                    foreach (DynValue Each in Given.Table.Values)
                        if (Each.Type == DataType.Table && Each.Table.RawGet("Username") != null) Each.Table["Alias"] = Alias;
            }

            return DynValue.NewNumber(Changed);
        }

        // Message(Accounts, Text) -> how many connected clients got it (as Nexus.AccountMessage, from "Account Control")
        private DynValue Message(CallbackArguments Arguments)
        {
            List<ControlledAccount> Clients = Online(Targets(Arguments, 0, "Message"));
            string Content = Text(Arguments, 1, "Message's text");

            return DynValue.NewNumber(Clients.Count == 0 ? 0 : NexusServer.Announce(Content, Clients));
        }

        #endregion
    }
}
