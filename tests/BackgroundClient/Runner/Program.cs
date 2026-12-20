using log4net;
using log4net.Appender;
using log4net.Config;
using log4net.Core;
using Microsoft.Win32;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Scenarios for RobloxBackground (Roblox's background "tray" process), run against stand-ins (FakeRbx.exe), a throw-away
/// copy of appStorage.json and logs folder under %TEMP%, and a throw-away registry key. Never touches real Roblox.
///   Runner.exe <app build folder> <FakeRbx.exe> [scenario numbers...]
/// </summary>
internal static class Runner
{
    private const string TestKey = @"Software\RAMBackgroundTest";
    private const string FakeName = "FakeRbx";
    private const int CrashCode = -1073740791; // 0xC0000409, what the stuck hand-off crash ends with

    private static string AppDir, FakeExe, Work, Storage, Logs;
    private static Type RB => typeof(RobloxBackground); // a property: a field would load the app before AssemblyResolve is set up
    private static readonly List<string> Failures = new List<string>();
    private static int Passed;
    private static readonly List<Process> Mine = new List<Process>();
    private static readonly List<(int Pid, DateTime At)> AdoptedEvents = new List<(int, DateTime)>();
    private static int Posts; // work the app queued for its interface thread (the stuck hand-off dialog)
    private static MemoryAppender LogCapture;

    private static int Main(string[] Args)
    {
        AppDir = Path.GetFullPath(Args[0]);
        FakeExe = Path.GetFullPath(Args[1]);
        HashSet<string> Only = new HashSet<string>(Args.Skip(2));

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string File = Path.Combine(AppDir, new AssemblyName(e.Name).Name + ".dll");
            return System.IO.File.Exists(File) ? Assembly.LoadFrom(File) : null;
        };

        return Run(Only);
    }

    // Kept apart from Main so the app's types are only loaded once AssemblyResolve is in place
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int Run(HashSet<string> Only)
    {
        Work = Path.Combine(Path.GetTempPath(), "RAMBackgroundTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(Work, "LocalStorage"));
        Directory.CreateDirectory(Path.Combine(Work, "logs"));
        Storage = Path.Combine(Work, "LocalStorage", "appStorage.json");
        Logs = Path.Combine(Work, "logs");
        Environment.CurrentDirectory = Work;

        LogCapture = new MemoryAppender();
        BasicConfigurator.Configure(LogManager.GetRepository(typeof(RobloxBackground).Assembly), LogCapture);

        StartFakeInterface();

        Set("ProcessName", FakeName);
        Set("LogsFolder", Logs);
        Set("AppStoragePath", Storage);
        Set("RunKeyPath", TestKey + @"\Run");
        Set("RunValueName", "RobloxPlayerBeta");
        Set("SettingOn", (Func<bool>)(() => true));
        Set("HandOffWait", TimeSpan.FromSeconds(10));

        RobloxBackground.Adopted += Pid => { lock (AdoptedEvents) AdoptedEvents.Add((Pid, DateTime.Now)); };

        (string Id, Action Body)[] Scenarios =
        {
            ("1", S1_AppStorage), ("2", S2_RunKey), ("3", S3_IsIdle), ("4", S4_BeforeLaunch), ("5", S5_HandOff),
            ("6", S6_AmbiguousAndTimeout), ("7", S7_Stuck), ("8", S8_Concurrency), ("10", S10_BackToTray), ("11", S11_ReviewFixes),
        };

        try
        {
            foreach ((string Id, Action Body) in Scenarios)
            {
                if (Only.Count > 0 && !Only.Contains(Id)) continue;

                Console.WriteLine($"\n== Scenario {Id}");
                Set("ProcessName", FakeName); // before every scenario

                try { Body(); }
                catch (Exception x) { Fail($"{Id}: scenario threw", x.ToString()); }
                finally { KillMine(); }
            }
        }
        finally
        {
            KillMine();
            try { Registry.CurrentUser.DeleteSubKeyTree(TestKey, false); } catch (Exception x) { Console.WriteLine("Could not delete test key: " + x.Message); }
            Environment.CurrentDirectory = Path.GetTempPath(); // the work folder can't be deleted while it is the current one
            try { Directory.Delete(Work, true); } catch (Exception x) { Console.WriteLine("Could not delete work folder: " + x.Message); }
        }

        Console.WriteLine($"\n{Passed} passed, {Failures.Count} failed");
        foreach (string Each in Failures) Console.WriteLine("  FAILED: " + Each);

        return Failures.Count == 0 ? 0 : 1;
    }

    #region Helpers

    private static void Pass(string Step, string Evidence) { Passed++; Console.WriteLine($"PASS {Step} | {Evidence}"); }

    private static void Fail(string Step, string Evidence) { Failures.Add(Step); Console.WriteLine($"FAIL {Step} | {Evidence}"); }

    private static void Check(string Step, bool Ok, string Evidence) { if (Ok) Pass(Step, Evidence); else Fail(Step, Evidence); }

    private static void Set(string Field, object Value) => RB.GetField(Field, BindingFlags.NonPublic | BindingFlags.Static).SetValue(null, Value);

    private static object Get(string Field) => RB.GetField(Field, BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);

    private static object Call(string Method, params object[] Arguments)
    {
        try { return RB.GetMethod(Method, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static).Invoke(null, Arguments); }
        catch (TargetInvocationException x) { throw x.InnerException; }
    }

    /// <summary>Calls a member and reports any exception as a failure of the step.</summary>
    private static bool NoThrow(string Step, Action Work)
    {
        try { Work(); return true; }
        catch (Exception x) { Fail(Step, "threw " + x.GetType().Name + ": " + x.Message); return false; }
    }

    private static Dictionary<int, DateTime> Idle(RobloxBackground.Snapshot Snapshot) =>
        (Dictionary<int, DateTime>)typeof(RobloxBackground.Snapshot).GetField("Idle", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(Snapshot);

    private static string[] TakeLogs()
    {
        string[] Lines = LogCapture.GetEvents().Select(Each => $"{Each.Level}: {Each.RenderedMessage}").ToArray();
        LogCapture.Clear();
        return Lines;
    }

    private static bool WaitFor(Func<bool> Condition, int Milliseconds)
    {
        Stopwatch Clock = Stopwatch.StartNew();
        while (Clock.ElapsedMilliseconds < Milliseconds) { if (Condition()) return true; Thread.Sleep(50); }
        return Condition();
    }

    private static bool HasWindow(int Pid)
    {
        try { using Process Found = Process.GetProcessById(Pid); return Found.MainWindowHandle != IntPtr.Zero; }
        catch (ArgumentException) { return false; }
    }

    private static void KillMine()
    {
        lock (Mine)
        {
            foreach (Process Each in Mine)
                try { if (!Each.HasExited) { Each.Kill(); Each.WaitForExit(5000); } } catch (Exception) { }
                finally { Each.Dispose(); }

            Mine.Clear();
        }
    }

    private static void Kill(Fake Which) { Which.Process.Kill(); Which.Process.WaitForExit(5000); }

    private sealed class Fake
    {
        public Process Process;
        public EventWaitHandle ShowEvent, HideEvent;
        public int Id => Process.Id;
        public void Show() => ShowEvent.Set();
        public void Hide() => HideEvent.Set();
    }

    /// <summary>Starts a stand-in that runs with no window until told to show one. Arguments are put on its command line.</summary>
    private static Fake StartFake(string Arguments)
    {
        string Tag = Guid.NewGuid().ToString("N");
        Fake Started = new Fake
        {
            ShowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\FakeRbxShow" + Tag),
            HideEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\FakeRbxHide" + Tag),
        };

        using EventWaitHandle Ready = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\FakeRbxReady" + Tag);

        Started.Process = Process.Start(new ProcessStartInfo(FakeExe, $"{Arguments} --ready Local\\FakeRbxReady{Tag} --show Local\\FakeRbxShow{Tag} --hide Local\\FakeRbxHide{Tag}") { UseShellExecute = false });
        lock (Mine) Mine.Add(Started.Process);

        if (!Ready.WaitOne(15000)) throw new TimeoutException("stand-in did not start");

        return Started;
    }

    private static Fake StartTray() => StartFake("--launch-to-tray");

    private static Fake StartClient(string Tracker = "770000000001") => StartFake($"roblox-player:1+launchmode:play+gameinfo:x+placelauncherurl:y+browsertrackerid:{Tracker}+robloxLocale:en_us");

    private static Process StartLauncher(int ExitAfter, int Code, string LogPath = null, string LogText = null)
    {
        string Log = "";

        if (LogPath != null && LogText.Length > 4000) // too long for a command line: handed over in a file
        {
            string Staged = Path.Combine(Work, Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(Staged, LogText);
            Log = $" --log \"{LogPath}\" --text-file \"{Staged}\"";
        }
        else if (LogPath != null) Log = $" --log \"{LogPath}\" --text-b64 {Convert.ToBase64String(Encoding.UTF8.GetBytes(LogText))}";
        Process Started = Process.Start(new ProcessStartInfo(FakeExe, $"launcher --exit-after {ExitAfter} --code {Code}{Log}") { UseShellExecute = false });
        lock (Mine) Mine.Add(Started);
        return Started;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo { public int cb; public string lpReserved, lpDesktop, lpTitle; public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags; public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcess(string Application, StringBuilder CommandLine, IntPtr ProcessAttributes, IntPtr ThreadAttributes, bool InheritHandles, int Flags, IntPtr Environment, string Directory, ref StartupInfo Startup, out ProcessInformation Information);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr Handle);

    /// <summary>A stand-in for Roblox's helper process, whose command line starts with \??\.</summary>
    private static Process StartHelper()
    {
        string Tag = Guid.NewGuid().ToString("N");
        using EventWaitHandle Ready = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\FakeRbxReady" + Tag);
        StartupInfo Startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };

        if (!CreateProcess(FakeExe, new StringBuilder($"\\??\\{FakeExe} helper --ready Local\\FakeRbxReady{Tag}"), IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, null, ref Startup, out ProcessInformation Info))
            throw new Win32Exception();

        CloseHandle(Info.hThread);
        CloseHandle(Info.hProcess);

        Process Started = Process.GetProcessById(Info.dwProcessId);
        lock (Mine) Mine.Add(Started);

        if (!Ready.WaitOne(15000)) throw new TimeoutException("helper stand-in did not start");

        return Started;
    }

    private static Account NewAccount(string Name, long UserID, string Tracker) => new Account { Username = Name, UserID = UserID, BrowserTrackerID = Tracker };

    /// <summary>
    /// A fake interface thread: WPF's Application exists (so Ui.Post queues work) but its dispatcher never runs, so
    /// nothing queued (like the stuck hand-off dialog) is ever shown. Queued work is counted.
    /// </summary>
    private static void StartFakeInterface()
    {
        using ManualResetEventSlim Ready = new ManualResetEventSlim();

        Thread Interface = new Thread(() =>
        {
            System.Windows.Application App = new System.Windows.Application();
            App.Dispatcher.Hooks.OperationPosted += (s, e) => Interlocked.Increment(ref Posts);
            Ready.Set();
            Thread.Sleep(Timeout.Infinite);
        }) { IsBackground = true };

        Interface.SetApartmentState(ApartmentState.STA);
        Interface.Start();
        Ready.Wait();
    }

    private static bool AfterEarlyExit(Process Launcher, RobloxBackground.Snapshot Before, Account For) =>
        RobloxBackground.AfterEarlyExit(Launcher, Before, For).GetAwaiter().GetResult();

    private static int AdoptedCount(int Pid) { lock (AdoptedEvents) return AdoptedEvents.Count(Each => Each.Pid == Pid); }

    #endregion

    #region 1. appStorage.json

    private static string ReadStorage() => File.ReadAllText(Storage);

    private static void WriteStorage(string Text, bool Bom = false) => File.WriteAllText(Storage, Text, new UTF8Encoding(Bom));

    private static void Turn() => Call("TurnOffInRobloxSettings");

    private static bool TempLeft() => File.Exists(Storage + ".ram-tmp");

    private static void S1_AppStorage()
    {
        // (a) missing
        if (File.Exists(Storage)) File.Delete(Storage);
        Set("CheckedStorage", null);
        if (NoThrow("1a missing file", Turn))
            Check("1a missing file -> not created", !File.Exists(Storage) && !TempLeft(), $"exists after: {File.Exists(Storage)}");

        // (b) keys missing, everything else must survive
        string Long = new string('x', 100_000) + string.Concat(Enumerable.Range(0, 20000).Select(i => (char)('a' + i % 26))) + new string('é', 80_000); // about 300 KB once written
        JsonObject Source = new JsonObject
        {
            ["AppInstallId"] = "3f2c4d1e-0000-4000-8000-000000000001",
            ["名前"] = "テスト 😀 ñ ü",
            ["Big"] = JsonNode.Parse("12345678901234567890"),
            ["Dec"] = JsonNode.Parse("1.50"),
            ["Bool"] = true,
            ["Null"] = null,
            ["Arr"] = JsonNode.Parse("[1,\"two\",{\"three\":3}]"),
            ["Obj"] = JsonNode.Parse("{\"nested\":\"\\u00e9\\u003c\"}"),
            ["Long"] = Long,
        };
        // Built by hand so the original escapes really are in the file
        string Original = Source.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }).TrimEnd('}') + // non-ASCII written as is, like Roblox does
            ",\"Escaped\":\"{\\\"a\\\":1,\\\"b\\\":\\\"<x> & 'y'\\\",\\\"c\\\":\\\"\\\\u003c\\\"}\"" +
            ",\"Lt\":\"\\u003cscript\\u003e\\u0026\\u2028\\\"q\\\"\\\\\"" +
            ",\"SystemTrayModalShown\":\"false\"}";
        WriteStorage(Original, Bom: true);
        Set("CheckedStorage", null);

        if (NoThrow("1b keys missing", Turn))
        {
            string After = ReadStorage();
            JsonObject Before = JsonNode.Parse(Original).AsObject(), Now = JsonNode.Parse(After).AsObject();
            bool Values = Now["MinimizeToTray"]?.GetValue<string>() == "false" && Now["LaunchAtStartup"]?.GetValue<string>() == "false" && Now["SystemTrayModalShown"]?.GetValue<string>() == "true";
            Before.Remove("SystemTrayModalShown");
            foreach (string Key in new[] { "MinimizeToTray", "LaunchAtStartup", "SystemTrayModalShown" }) Now.Remove(Key);
            bool Same = JsonNode.DeepEquals(Before, Now);
            long Size = new FileInfo(Storage).Length;
            Check("1b keys missing -> both \"false\", SystemTrayModalShown \"true\", rest identical", Values && Same && !TempLeft(),
                $"values ok={Values}, others DeepEquals={Same}, size {Original.Length}->{Size} bytes, Big raw kept={After.Contains("12345678901234567890")}, Dec raw kept={After.Contains("1.50")}, BMP non-ASCII kept literal={After.Contains("テスト") && After.Contains("é")}, emoji literal={After.Contains("😀")}, \\u003c re-encoded as '<'={After.Contains("\"<script>")}");

            byte[] Head = File.ReadAllBytes(Storage).Take(3).ToArray();
            Check("1g no BOM written (source had one)", !(Head.Length == 3 && Head[0] == 0xEF && Head[1] == 0xBB && Head[2] == 0xBF), $"first bytes {BitConverter.ToString(Head)}");
        }

        // (c) already off: not rewritten; then the cached stamp means it is not even read
        string AlreadyOff = "{\"a\":1,\"MinimizeToTray\":\"false\",\"LaunchAtStartup\":\"false\",\"SystemTrayModalShown\":\"true\",\"z\":\"\\u003c\"}";
        WriteStorage(AlreadyOff);
        DateTime Old = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Storage, Old);
        Set("CheckedStorage", null);
        if (NoThrow("1c already false", Turn))
            Check("1c already \"false\" -> not rewritten", File.GetLastWriteTimeUtc(Storage) == Old && ReadStorage() == AlreadyOff, $"write time {File.GetLastWriteTimeUtc(Storage):O}, bytes identical={ReadStorage() == AlreadyOff}, cached stamp={Get("CheckedStorage")}");

        // Same size, same write time, but now wrong: a call that read the file would fix it
        string SameSizeWrong = AlreadyOff.Replace("\"MinimizeToTray\":\"false\"", "\"MinimizeToTray\":\"FALSE\"");
        WriteStorage(SameSizeWrong);
        File.SetLastWriteTimeUtc(Storage, Old);
        Turn();
        Check("1c unchanged stamp -> file not read again", ReadStorage() == SameSizeWrong, "a same-size edit with the old write time was left as it was, so the file was not read");
        File.SetLastWriteTimeUtc(Storage, DateTime.UtcNow);
        Turn();
        Check("1c changed stamp -> read again", JsonNode.Parse(ReadStorage())["MinimizeToTray"]?.GetValue<string>() == "false", "after the write time changed, \"FALSE\" was fixed to \"false\"");

        // (d) true values: the string "true" -> "false", a JSON true -> JSON false (the kind of value is kept)
        WriteStorage("{\"MinimizeToTray\":\"true\",\"LaunchAtStartup\":true,\"SystemTrayModalShown\":\"true\",\"k\":\"v\"}");
        Set("CheckedStorage", null);
        if (NoThrow("1d true values", Turn))
        {
            JsonObject Now = JsonNode.Parse(ReadStorage()).AsObject();
            Check("1d \"true\" -> \"false\", true -> false", Now["MinimizeToTray"]?.GetValue<string>() == "false" && Now["LaunchAtStartup"]?.GetValueKind() == System.Text.Json.JsonValueKind.False && Now["k"]?.GetValue<string>() == "v", ReadStorage());
        }

        // (e) not a JSON object: left alone
        foreach ((string Name, string Text) in new[] { ("invalid JSON", "{\"MinimizeToTray\":\"true\","), ("JSON array", "[{\"MinimizeToTray\":\"true\"}]"), ("null literal", "null"), ("empty", ""), ("whitespace", "   \r\n") })
        {
            WriteStorage(Text);
            Set("CheckedStorage", null);
            TakeLogs();
            if (NoThrow($"1e {Name}", Turn))
                Check($"1e {Name} -> untouched, no exception", ReadStorage() == Text && !TempLeft(), $"bytes identical={ReadStorage() == Text}; log: {string.Join(" / ", TakeLogs())}");
        }

        // (e+) the same key twice: legal JSON text, but System.Text.Json's JsonObject rejects it
        string Twice = "{\"MinimizeToTray\":\"true\",\"MinimizeToTray\":\"true\",\"x\":1}";
        WriteStorage(Twice);
        Set("CheckedStorage", null);
        try { Turn(); Check("1e+ duplicate key -> no exception", true, $"file now: {ReadStorage()}"); }
        catch (Exception x) { Fail("1e+ duplicate key -> no exception", $"TurnOffInRobloxSettings threw {x.GetType().FullName}: {x.Message} (not caught by its filter; BeforeLaunch's outer catch then skips the rest of BeforeLaunch)"); }

        // (f) held open by another program
        string Wrong = "{\"MinimizeToTray\":\"true\",\"LaunchAtStartup\":\"true\",\"keep\":\"me\"}";
        foreach ((string Name, FileShare Share) in new[] { ("exclusively", FileShare.None), ("for reading (shared read)", FileShare.Read) })
        {
            WriteStorage(Wrong);
            Set("CheckedStorage", null);
            TakeLogs();
            using (new FileStream(Storage, FileMode.Open, FileAccess.ReadWrite, Share))
                if (NoThrow($"1f held {Name}", Turn))
                    Check($"1f held {Name} -> no exception, no .ram-tmp left", !TempLeft(), $"temp left={TempLeft()}; log: {string.Join(" / ", TakeLogs())}");
            Turn();
            Check($"1f held {Name} -> fixed once released", JsonNode.Parse(ReadStorage())["MinimizeToTray"]?.GetValue<string>() == "false" && JsonNode.Parse(ReadStorage())["keep"]?.GetValue<string>() == "me", ReadStorage());
        }

        // (f+) read-only file
        WriteStorage(Wrong);
        Set("CheckedStorage", null);
        File.SetAttributes(Storage, FileAttributes.ReadOnly);
        TakeLogs();
        try
        {
            if (NoThrow("1f+ read-only file", Turn))
                Check("1f+ read-only file -> no exception, no .ram-tmp left", !TempLeft(), $"MinimizeToTray now {JsonNode.Parse(ReadStorage())["MinimizeToTray"]}; log: {string.Join(" / ", TakeLogs())}");
        }
        finally { File.SetAttributes(Storage, FileAttributes.Normal); }
    }

    #endregion

    #region 2. Run key

    private static void S2_RunKey()
    {
        Registry.CurrentUser.DeleteSubKeyTree(TestKey, false);

        using (RegistryKey Run = Registry.CurrentUser.CreateSubKey(TestKey + @"\Run"))
        {
            Run.SetValue("RobloxPlayerBeta", "\"C:\\Users\\Someone\\AppData\\Local\\Roblox\\Versions\\version-0123456789abcdef\\RobloxPlayerBeta.exe\" --launch-to-tray");
            Run.SetValue("Discord", "\"C:\\Users\\Someone\\AppData\\Local\\Discord\\Update.exe\" --processStart Discord.exe");
            Run.SetValue("Number", 5, RegistryValueKind.DWord);
        }

        if (NoThrow("2a Roblox's entry", () => Call("RemoveRobloxStartupEntry")))
            using (RegistryKey Run = Registry.CurrentUser.OpenSubKey(TestKey + @"\Run"))
                Check("2a entry pointing at RobloxPlayerBeta.exe --launch-to-tray -> removed, others untouched",
                    Run.GetValue("RobloxPlayerBeta") == null && (string)Run.GetValue("Discord") == "\"C:\\Users\\Someone\\AppData\\Local\\Discord\\Update.exe\" --processStart Discord.exe" && (int)Run.GetValue("Number") == 5,
                    $"values left: {string.Join(", ", Run.GetValueNames())}");

        using (RegistryKey Run = Registry.CurrentUser.CreateSubKey(TestKey + @"\Run"))
            Run.SetValue("RobloxPlayerBeta", "\"C:\\Tools\\MyLauncher.exe\" --minimized");

        if (NoThrow("2b other program's entry", () => Call("RemoveRobloxStartupEntry")))
            using (RegistryKey Run = Registry.CurrentUser.OpenSubKey(TestKey + @"\Run"))
                Check("2b entry pointing elsewhere -> kept", (string)Run.GetValue("RobloxPlayerBeta") == "\"C:\\Tools\\MyLauncher.exe\" --minimized", $"value: {Run.GetValue("RobloxPlayerBeta")}");

        using (RegistryKey Run = Registry.CurrentUser.CreateSubKey(TestKey + @"\Run"))
            Run.SetValue("RobloxPlayerBeta", 7, RegistryValueKind.DWord);

        if (NoThrow("2b+ entry that is not text", () => Call("RemoveRobloxStartupEntry")))
            using (RegistryKey Run = Registry.CurrentUser.OpenSubKey(TestKey + @"\Run"))
                Check("2b+ DWORD entry -> kept, no exception", Run.GetValue("RobloxPlayerBeta") is int, $"value: {Run.GetValue("RobloxPlayerBeta")}");

        using (RegistryKey Run = Registry.CurrentUser.CreateSubKey(TestKey + @"\Run"))
            Run.SetValue("RobloxPlayerBeta", "%LOCALAPPDATA%\\Roblox\\Versions\\version-1\\RobloxPlayerBeta.exe --launch-to-tray", RegistryValueKind.ExpandString);

        if (NoThrow("2a+ expandable string", () => Call("RemoveRobloxStartupEntry")))
            using (RegistryKey Run = Registry.CurrentUser.OpenSubKey(TestKey + @"\Run"))
                Check("2a+ REG_EXPAND_SZ Roblox entry -> removed", Run.GetValue("RobloxPlayerBeta") == null, $"values left: {string.Join(", ", Run.GetValueNames())}");

        Registry.CurrentUser.DeleteSubKeyTree(TestKey, false);
        Check("2c missing key -> no exception", NoThrow("2c missing key", () => Call("RemoveRobloxStartupEntry")), "key deleted first");
    }

    #endregion

    #region 3. IsIdleBackground

    private static bool IsIdle(int Pid) { using Process Found = Process.GetProcessById(Pid); return RobloxBackground.IsIdleBackground(Found); }

    private static void S3_IsIdle()
    {
        Fake Tray = StartTray();
        Check("3a windowless --launch-to-tray -> true", IsIdle(Tray.Id), $"pid {Tray.Id}, window={HasWindow(Tray.Id)}");

        Tray.Show();
        bool Shown = WaitFor(() => HasWindow(Tray.Id), 5000);
        Check("3b same after it shows a window -> false", Shown && !IsIdle(Tray.Id), $"window={Shown}");

        Tray.Hide();
        bool Hidden = WaitFor(() => !HasWindow(Tray.Id), 5000);
        Check("3b+ window hidden again, not adopted -> true again", Hidden && IsIdle(Tray.Id), $"window hidden={Hidden}");

        Fake Client = StartClient();
        Check("3c windowless client without the argument -> false", !IsIdle(Client.Id), $"pid {Client.Id}");

        Kill(Tray);
        Process Dead = Process.GetProcessById(Client.Id);
        Kill(Client);
        Check("3e exited process -> false, no exception", !RobloxBackground.IsIdleBackground(Dead), "Process object of an exited stand-in");
        Dead.Dispose();
        // 3d (an adopted one) is in scenario 10, which needs a real hand-off first
    }

    #endregion

    #region 4. BeforeLaunch

    private static void S4_BeforeLaunch()
    {
        // (a) only idle background processes, setting on: closed
        Set("SettingOn", (Func<bool>)(() => true));
        Fake A = StartTray(), B = StartTray();
        RobloxBackground.Snapshot Snap = RobloxBackground.BeforeLaunch();
        bool Gone = WaitFor(() => A.Process.HasExited && B.Process.HasExited, 3000);
        Check("4a only idle background, setting on -> killed, empty snapshot", Gone && Idle(Snap).Count == 0, $"both exited={Gone}, snapshot={Idle(Snap).Count}; log: {string.Join(" / ", TakeLogs())}");

        // (b) setting off: left running, listed with start times
        Set("SettingOn", (Func<bool>)(() => false));
        A = StartTray(); B = StartTray();
        Snap = RobloxBackground.BeforeLaunch();
        Dictionary<int, DateTime> Listed = Idle(Snap);
        bool Times = Listed.TryGetValue(A.Id, out DateTime TA) && TA == A.Process.StartTime && Listed.TryGetValue(B.Id, out DateTime TB) && TB == B.Process.StartTime;
        Check("4b setting off -> not killed, snapshot lists them with start times", !A.Process.HasExited && !B.Process.HasExited && Listed.Count == 2 && Times, $"snapshot {string.Join(", ", Listed.Select(Each => $"{Each.Key}@{Each.Value:HH:mm:ss.fff}"))}");
        Kill(A); Kill(B);

        // (c) an idle one and a client: not killed even with the setting on
        Set("SettingOn", (Func<bool>)(() => true));
        A = StartTray();
        Fake Client = StartClient();
        Snap = RobloxBackground.BeforeLaunch();
        Listed = Idle(Snap);
        Check("4c idle + another Roblox, setting on -> not killed, snapshot lists the idle one", !A.Process.HasExited && Listed.Count == 1 && Listed.ContainsKey(A.Id), $"tray alive={!A.Process.HasExited}, snapshot={string.Join(",", Listed.Keys)}");
        Kill(A); Kill(Client);

        // (c+) an idle one and Roblox's helper process (\??\ command line): the helper doesn't hold the hand-off, so it is closed
        A = StartTray();
        Process Helper = StartHelper();
        string HelperLine = Helper.GetCommandLine();
        Snap = RobloxBackground.BeforeLaunch();
        Gone = WaitFor(() => A.Process.HasExited, 3000);
        Check("4c+ idle + helper (\\??\\) only -> idle one killed, helper left", Gone && !Helper.HasExited && Idle(Snap).Count == 0, $"helper cmdline starts {HelperLine?.Substring(0, Math.Min(12, HelperLine.Length))}, tray exited={Gone}, helper alive={!Helper.HasExited}");

        // (e) appStorage.json with a duplicate key (see 1e+): does the rest of BeforeLaunch still run?
        KillMine();
        A = StartTray();
        WriteStorage("{\"MinimizeToTray\":\"true\",\"MinimizeToTray\":\"true\"}");
        Set("CheckedStorage", null);
        using (RegistryKey Run = Registry.CurrentUser.CreateSubKey(TestKey + @"\Run")) Run.SetValue("RobloxPlayerBeta", "C:\\R\\RobloxPlayerBeta.exe --launch-to-tray");
        TakeLogs();
        Snap = RobloxBackground.BeforeLaunch();
        Gone = WaitFor(() => A.Process.HasExited, 3000);
        bool EntryLeft;
        using (RegistryKey Run = Registry.CurrentUser.OpenSubKey(TestKey + @"\Run")) EntryLeft = Run.GetValue("RobloxPlayerBeta") != null;
        Check("4e appStorage.json with a duplicate key -> the rest of BeforeLaunch still runs (start-up entry removed, idle one closed)", Gone && !EntryLeft, $"idle closed={Gone}, start-up entry left={EntryLeft}; log: {string.Join(" / ", TakeLogs())}");
        Registry.CurrentUser.DeleteSubKeyTree(TestKey, false);
        File.Delete(Storage);

        // (d) nothing running
        KillMine();
        Snap = RobloxBackground.BeforeLaunch();
        Check("4d nothing running -> empty snapshot", Idle(Snap).Count == 0, "no stand-ins");
        TakeLogs();
    }

    #endregion

    #region 5. Hand-off

    private static void S5_HandOff()
    {
        Set("SettingOn", (Func<bool>)(() => true));
        Set("HandOffWait", TimeSpan.FromSeconds(10));
        Fake Tray = StartTray();
        Fake Other = StartClient("770000000099"); // another Roblox is open, so the idle one is kept and followed
        RobloxBackground.Snapshot Snap = RobloxBackground.BeforeLaunch();
        Check("5 setup: snapshot has the idle stand-in", Idle(Snap).ContainsKey(Tray.Id) && !Tray.Process.HasExited, $"snapshot={string.Join(",", Idle(Snap).Keys)}");

        Account Acc = NewAccount("alpha", 101, "990000000001");
        DateTime Before = DateTime.Now;
        Process Launcher = StartLauncher(1000, 0);
        Launcher.WaitForExit();
        _ = Task.Run(async () => { await Task.Delay(2000); Tray.Show(); });

        Stopwatch Clock = Stopwatch.StartNew();
        bool Result = AfterEarlyExit(Launcher, Snap, Acc);
        string Line = Tray.Process.GetCommandLine();

        Check("5a AfterEarlyExit -> true", Result, $"after {Clock.ElapsedMilliseconds} ms; launcher exit {Launcher.ExitCode}");
        Check("5b TrackerOf(pid, real command line) == account tracker", RobloxBackground.TrackerOf(Tray.Id, Line) == Acc.BrowserTrackerID, $"cmdline \"{Line}\" -> {RobloxBackground.TrackerOf(Tray.Id, Line)}");
        Check("5c IsGameClient true", RobloxBackground.IsGameClient(Tray.Id, Line), "");
        Check("5d AdoptedUser == UserID", RobloxBackground.AdoptedUser(Tray.Id) == 101, $"{RobloxBackground.AdoptedUser(Tray.Id)}");
        Thread.Sleep(200);
        Check("5e Adopted raised once with that pid", AdoptedCount(Tray.Id) == 1 && AdoptedEvents.Count(Each => Each.At >= Before) == 1, $"events for pid: {AdoptedCount(Tray.Id)}");
        Check("5e+ LastAdoption set", RobloxBackground.LastAdoption >= Before, $"{RobloxBackground.LastAdoption:HH:mm:ss.fff}");
        Check("5e+ IsIdleBackground false for it", !IsIdle(Tray.Id), "");
        Check("5e+ other client unaffected", RobloxBackground.AdoptedUser(Other.Id) == 0 && RobloxBackground.TrackerOf(Other.Id, Other.Process.GetCommandLine()) == "770000000099", "");

        int Pid = Tray.Id;
        Kill(Tray);
        Check("5f after it ends -> TrackerOf null, IsGameClient false, AdoptedUser 0",
            RobloxBackground.TrackerOf(Pid, Line) == null && !RobloxBackground.IsGameClient(Pid, Line) && RobloxBackground.AdoptedUser(Pid) == 0, "");
        Check("5f+ adoption entry dropped and its handle disposed", ((System.Collections.IDictionary)Get("Adoptions")).Count == 0, $"entries: {((System.Collections.IDictionary)Get("Adoptions")).Count}");
        Console.WriteLine("   log: " + string.Join(" / ", TakeLogs()));
    }

    #endregion

    #region 6. Ambiguous and timeout

    private static void S6_AmbiguousAndTimeout()
    {
        Set("SettingOn", (Func<bool>)(() => false));
        Set("HandOffWait", TimeSpan.FromSeconds(10));
        Fake A = StartTray(), B = StartTray();
        RobloxBackground.Snapshot Snap = RobloxBackground.BeforeLaunch();
        int EventsBefore = AdoptedEvents.Count;

        Process Launcher = StartLauncher(300, 0);
        A.Show(); B.Show();
        bool Both = WaitFor(() => HasWindow(A.Id) && HasWindow(B.Id), 5000);
        Launcher.WaitForExit();

        bool Result = AfterEarlyExit(Launcher, Snap, NewAccount("beta", 102, "990000000002"));
        Check("6a two snapshot processes both show windows -> false, nothing adopted",
            Both && !Result && RobloxBackground.AdoptedUser(A.Id) == 0 && RobloxBackground.AdoptedUser(B.Id) == 0 && AdoptedEvents.Count == EventsBefore,
            $"both windows={Both}, result={Result}; log: {string.Join(" / ", TakeLogs())}");
        KillMine();

        // (b) none opens a window in time
        Set("HandOffWait", TimeSpan.FromSeconds(2));
        A = StartTray();
        Snap = RobloxBackground.BeforeLaunch();
        Launcher = StartLauncher(200, 0);
        Launcher.WaitForExit();
        Stopwatch Clock = Stopwatch.StartNew();
        Result = AfterEarlyExit(Launcher, Snap, NewAccount("beta", 102, "990000000002"));
        Check("6b none shows a window within HandOffWait (2 s) -> false", !Result && RobloxBackground.AdoptedUser(A.Id) == 0 && Clock.ElapsedMilliseconds >= 1900 && Clock.ElapsedMilliseconds < 4000, $"returned after {Clock.ElapsedMilliseconds} ms");

        // (c) the snapshot process closes instead
        Launcher = StartLauncher(200, 0);
        Launcher.WaitForExit();
        Kill(A);
        Clock.Restart();
        Result = AfterEarlyExit(Launcher, Snap, NewAccount("beta", 102, "990000000002"));
        Check("6c snapshot process gone -> false at once", !Result && Clock.ElapsedMilliseconds < 1000, $"returned after {Clock.ElapsedMilliseconds} ms");

        // (d) empty snapshot / no account
        Launcher = StartLauncher(100, 0);
        Launcher.WaitForExit();
        Check("6d empty snapshot or null account -> false", !AfterEarlyExit(Launcher, RobloxBackground.BeforeLaunch(), NewAccount("x", 1, "1")) && !AfterEarlyExit(Launcher, null, null), "");
        TakeLogs();
        Set("HandOffWait", TimeSpan.FromSeconds(10));
    }

    #endregion

    #region 7. Stuck hand-off

    private const string StuckLog =
        "2026-12-20T12:00:00.001Z,0.001000,1a2b,6 [FLog::Output] Settings Date header was Sun, 20 Dec 2026 12:00:00 GMT\r\n" +
        "2026-12-20T12:00:00.002Z,0.002000,1a2b,6 [FLog::SingleSurfaceApp] launchUWPAppsForPlayer: tray=1\r\n" +
        "2026-12-20T12:00:02.900Z,2.900000,1a2b,6 [FLog::Error] SingleInstanceGuard.cpp(146): failed to hand off to the running instance, error: 1400\r\n";

    private static void ClearLogs() { foreach (string Each in Directory.GetFiles(Logs)) File.Delete(Each); }

    private static string LogName() => Path.Combine(Logs, $"0.700.0.{Environment.TickCount % 100000}_20261220T120000Z_Player_{Guid.NewGuid().ToString("N").Substring(0, 5).ToUpperInvariant()}_last.log");

    private static int Stuck() => (int)Get("StuckShown");

    private static void S7_Stuck()
    {
        RobloxBackground.LaunchWorked();
        ClearLogs();
        int PostsBefore = Volatile.Read(ref Posts);

        Process First = StartLauncher(500, CrashCode, LogName(), StuckLog);
        First.WaitForExit();
        bool R1 = AfterEarlyExit(First, null, NewAccount("gamma", 103, "990000000003"));
        Check("7a non-zero exit + SingleInstanceGuard/1400 log -> reported (StuckShown 1)", !R1 && Stuck() == 1 && Volatile.Read(ref Posts) == PostsBefore + 1, $"exit {First.ExitCode}, StuckShown={Stuck()}, dialogs queued={Volatile.Read(ref Posts) - PostsBefore}");

        Process Second = StartLauncher(300, CrashCode, LogName(), StuckLog);
        Second.WaitForExit();
        AfterEarlyExit(Second, null, NewAccount("delta", 104, "990000000004"));
        Check("7b second crash -> not reported again", Stuck() == 1 && Volatile.Read(ref Posts) == PostsBefore + 1, $"dialogs queued so far={Volatile.Read(ref Posts) - PostsBefore}");

        RobloxBackground.LaunchWorked();
        Check("7c LaunchWorked resets", Stuck() == 0, $"StuckShown={Stuck()}");
        Process Third = StartLauncher(300, CrashCode, LogName(), StuckLog);
        Third.WaitForExit();
        AfterEarlyExit(Third, null, NewAccount("delta", 104, "990000000004"));
        Check("7c after reset -> reported again", Stuck() == 1 && Volatile.Read(ref Posts) == PostsBefore + 2, $"dialogs queued so far={Volatile.Read(ref Posts) - PostsBefore}");
        RobloxBackground.AllClosed();
        Check("7c+ AllClosed resets", Stuck() == 0, "");

        // (d) a crash log without the text
        ClearLogs();
        Process Plain = StartLauncher(300, CrashCode, LogName(), "2026-12-20T12:00:00.001Z,0.001000,1a2b,6 [FLog::Output] something else crashed, error: 5\r\n");
        Plain.WaitForExit();
        AfterEarlyExit(Plain, null, NewAccount("delta", 104, "990000000004"));
        Check("7d log without that text -> not reported", Stuck() == 0, $"StuckShown={Stuck()}");

        // (e) a matching log from before the launch
        ClearLogs();
        string OldLog = LogName();
        File.WriteAllText(OldLog, StuckLog);
        File.SetLastWriteTimeUtc(OldLog, DateTime.UtcNow.AddMinutes(-10));
        Process NoLog = StartLauncher(300, CrashCode);
        NoLog.WaitForExit();
        AfterEarlyExit(NoLog, null, NewAccount("delta", 104, "990000000004"));
        Check("7e matching log older than the launch -> ignored", Stuck() == 0, $"StuckShown={Stuck()}");

        // (f) a matching log larger than 256 KB
        ClearLogs();
        Process Big = StartLauncher(300, CrashCode, LogName(), new string('.', 260 * 1024) + "\r\n" + StuckLog);
        Big.WaitForExit();
        AfterEarlyExit(Big, null, NewAccount("delta", 104, "990000000004"));
        Check("7f matching log larger than 256 KB -> ignored", Stuck() == 0, $"StuckShown={Stuck()}");

        // (g) exit code 0 with the stuck log: a hand-off, never reported as stuck
        ClearLogs();
        Process Zero = StartLauncher(300, 0, LogName(), StuckLog);
        Zero.WaitForExit();
        AfterEarlyExit(Zero, null, NewAccount("delta", 104, "990000000004"));
        Check("7g exit 0 with the stuck log -> not reported", Stuck() == 0, "");

        // (h) the logs folder missing
        Set("LogsFolder", Path.Combine(Work, "no-such-logs"));
        Process Missing = StartLauncher(100, CrashCode);
        Missing.WaitForExit();
        Check("7h logs folder missing -> no exception, not reported", NoThrow("7h", () => AfterEarlyExit(Missing, null, null)) && Stuck() == 0, "");
        Set("LogsFolder", Logs);
        ClearLogs();
        RobloxBackground.LaunchWorked();
        TakeLogs();
    }


    #endregion

    #region 8. Concurrency

    private static void S8_Concurrency()
    {
        Set("SettingOn", (Func<bool>)(() => false));
        Set("HandOffWait", TimeSpan.FromSeconds(10));
        int Rounds = 5, Good = 0;
        List<string> Seen = new List<string>();

        for (int Round = 0; Round < Rounds; Round++)
        {
            Fake Tray = StartTray(), Quiet = StartTray(); // two in the snapshot, only one opens a window
            RobloxBackground.Snapshot Snap = RobloxBackground.BeforeLaunch();
            Process L1 = StartLauncher(400, 0), L2 = StartLauncher(400, 0);
            L1.WaitForExit(); L2.WaitForExit();
            int Before = AdoptedCount(Tray.Id);

            Account A = NewAccount("w1", 201, "880000000001"), B = NewAccount("w2", 202, "880000000002");
            using Barrier Together = new Barrier(2);
            Task<bool> TA = Task.Run(() => { Together.SignalAndWait(); return RobloxBackground.AfterEarlyExit(L1, Snap, A); });
            Task<bool> TB = Task.Run(() => { Together.SignalAndWait(); return RobloxBackground.AfterEarlyExit(L2, Snap, B); });
            Thread.Sleep(Round * 120); // the window opens at a different moment in each round
            Tray.Show();
            Task.WaitAll(TA, TB);
            Thread.Sleep(100);

            int Wins = (TA.Result ? 1 : 0) + (TB.Result ? 1 : 0);
            long Owner = RobloxBackground.AdoptedUser(Tray.Id);
            int Events = AdoptedCount(Tray.Id) - Before;
            bool Ok = Wins <= 1 && Events == Wins && RobloxBackground.AdoptedUser(Quiet.Id) == 0 && (Wins == 0 ? Owner == 0 : Owner == (TA.Result ? 201 : 202));
            if (Ok) Good++;
            Seen.Add($"round {Round}: A={TA.Result} B={TB.Result} owner={Owner} events={Events}");
            KillMine();
        }

        Check("8 two AfterEarlyExit at once, one window -> at most one adoption", Good == Rounds, string.Join("; ", Seen));
        TakeLogs();
    }

    #endregion

    #region 10. An adopted process that goes back to the tray

    private static void S10_BackToTray()
    {
        Set("SettingOn", (Func<bool>)(() => true));
        Set("HandOffWait", TimeSpan.FromSeconds(10));
        Fake Tray = StartTray();
        Fake Other = StartClient("770000000099");
        RobloxBackground.Snapshot Snap = RobloxBackground.BeforeLaunch();
        Process Launcher = StartLauncher(300, 0);
        Launcher.WaitForExit();
        _ = Task.Run(async () => { await Task.Delay(800); Tray.Show(); });
        bool First = AfterEarlyExit(Launcher, Snap, NewAccount("alpha", 101, "990000000001"));
        Check("10 setup: alpha's launch handed to the stand-in", First && RobloxBackground.AdoptedUser(Tray.Id) == 101, "");

        // The game window closes but the process stays, windowless, as Roblox's tray process does after a game closes
        Tray.Hide();
        WaitFor(() => !HasWindow(Tray.Id), 5000);
        Check("3d adopted one, window just closed (process still there) -> IsIdleBackground false at first", !IsIdle(Tray.Id), $"window={HasWindow(Tray.Id)}");

        // After a few seconds without a window it counts as back in the tray: idle, and no longer alpha's
        WaitFor(() => { RobloxBackground.AdoptedUser(Tray.Id); return IsIdle(Tray.Id); }, 8000);
        Check("10a no window for over 5 s -> idle again and no longer alpha's", IsIdle(Tray.Id) && RobloxBackground.AdoptedUser(Tray.Id) == 0, $"idle={IsIdle(Tray.Id)}, AdoptedUser={RobloxBackground.AdoptedUser(Tray.Id)}");

        RobloxBackground.Snapshot Next = RobloxBackground.BeforeLaunch();
        Console.WriteLine($"   next launch's snapshot: [{string.Join(",", Idle(Next).Keys)}], still attributed to user {RobloxBackground.AdoptedUser(Tray.Id)}");

        Launcher = StartLauncher(300, 0);
        Launcher.WaitForExit();
        _ = Task.Run(async () => { await Task.Delay(800); Tray.Show(); });
        bool Second = AfterEarlyExit(Launcher, Next, NewAccount("beta", 102, "990000000002"));
        long Owner = RobloxBackground.AdoptedUser(Tray.Id);
        Check("10 beta's launch later handed to the same (formerly alpha's) background process -> known as beta's",
            Second && Owner == 102,
            $"AfterEarlyExit={Second}, AdoptedUser={Owner}, TrackerOf={RobloxBackground.TrackerOf(Tray.Id, Tray.Process.GetCommandLine())} (alpha=990000000001, beta=990000000002)");
        TakeLogs();
    }

    #endregion

    #region 11. Fixes from the code review

    private static void S11_ReviewFixes()
    {
        Set("SettingOn", (Func<bool>)(() => true));
        Set("HandOffWait", TimeSpan.FromSeconds(10));

        // (a) Nothing looks at an adopted process after its game ends; the next launch's sweep must still see it as back in the tray
        Fake Tray = StartTray();
        Fake Other = StartClient("770000000099");
        RobloxBackground.Snapshot Snap = RobloxBackground.BeforeLaunch();
        Process Launcher = StartLauncher(300, 0);
        Launcher.WaitForExit();
        _ = Task.Run(async () => { await Task.Delay(800); Tray.Show(); });
        bool First = AfterEarlyExit(Launcher, Snap, NewAccount("alpha", 101, "990000000001"));
        Tray.Hide();
        Thread.Sleep(7000); // no lookups at all in this time
        RobloxBackground.Snapshot Next = RobloxBackground.BeforeLaunch();
        Check("11a unseen return to the tray -> next launch's snapshot has it, no longer alpha's", First && Idle(Next).ContainsKey(Tray.Id) && RobloxBackground.AdoptedUser(Tray.Id) == 0,
            $"adopted first={First}, snapshot=[{string.Join(",", Idle(Next).Keys)}], AdoptedUser={RobloxBackground.AdoptedUser(Tray.Id)}");

        // (b) CloseClient: an ordinary client is killed
        Fake Client = StartClient("770000000098");
        bool Killed = RobloxBackground.CloseClient(Client.Process);
        Check("11b CloseClient on an ordinary client -> killed", Killed && Client.Process.WaitForExit(5000), $"returned {Killed}");

        // (c) an idle background process is left alone
        Killed = RobloxBackground.CloseClient(Tray.Process);
        Check("11c CloseClient on an idle background process -> left running", !Killed && !Tray.Process.WaitForExit(500), $"returned {Killed}");

        // (d) a background process with a game window while another Roblox is open: only its window is closed
        Tray.Show();
        WaitFor(() => HasWindow(Tray.Id), 5000);
        Killed = RobloxBackground.CloseClient(Tray.Process);
        bool Hidden = WaitFor(() => !HasWindow(Tray.Id), 5000);
        Check("11d CloseClient on a playing background process, other Roblox open -> window closed, process kept", !Killed && Hidden && !Tray.Process.HasExited, $"returned {Killed}, window gone={Hidden}, exited={Tray.Process.HasExited}");

        // (e) the same with no other Roblox open: killed (nothing is left to hold Roblox's hand-off record)
        Other.Process.Kill(); Other.Process.WaitForExit(5000);
        Tray.Show();
        WaitFor(() => HasWindow(Tray.Id), 5000);
        Killed = RobloxBackground.CloseClient(Tray.Process);
        Check("11e CloseClient on a playing background process, nothing else open -> killed", Killed && Tray.Process.WaitForExit(5000), $"returned {Killed}");
        KillMine();

        // (f) a crash with exit code -1 (closed by the app itself) is not reported as the stuck hand-off
        Set("StuckShown", 0);
        string LogPath = Path.Combine(Logs, $"0.1_{DateTime.UtcNow:yyyyMMddTHHmmss}Z_Player_F11F_last.log");
        Launcher = StartLauncher(300, -1, LogPath, "RBXCRASH: SingleInstanceGuard.cpp(146) Msg:[Failed to send message ID 49902, result: 0, error: 1400]");
        Launcher.WaitForExit();
        AfterEarlyExit(Launcher, new RobloxBackground.Snapshot(), NewAccount("gamma", 103, "990000000003"));
        Check("11f exit code -1 with the stuck log -> not reported", (int)Get("StuckShown") == 0, $"StuckShown={Get("StuckShown")}");
        File.Delete(LogPath);

        // (g) LocalStorage is a junction: the file is not written through it
        string Real = Path.Combine(Work, "RealStorage"), Linked = Path.Combine(Work, "LinkedStorage");
        Directory.CreateDirectory(Real);
        File.WriteAllText(Path.Combine(Real, "appStorage.json"), "{\"MinimizeToTray\":\"true\"}");
        using (Process Mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Linked}\" \"{Real}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })) Mk.WaitForExit();
        Set("AppStoragePath", Path.Combine(Linked, "appStorage.json"));
        Set("CheckedStorage", null);
        Call("TurnOffInRobloxSettings");
        Check("11g LocalStorage is a junction -> left alone", Directory.Exists(Linked) && File.ReadAllText(Path.Combine(Real, "appStorage.json")).Contains("\"true\""), File.ReadAllText(Path.Combine(Real, "appStorage.json")));
        Set("AppStoragePath", Storage);
        try { Directory.Delete(Linked); } catch { }

        // (h) a launch that starts while another one's hand-off is still being followed waits for it, and doesn't take its process
        Tray = StartTray();
        Other = StartClient("770000000097");
        Snap = RobloxBackground.BeforeLaunch();
        Launcher = StartLauncher(300, 0);
        Launcher.WaitForExit();
        _ = Task.Run(async () => { await Task.Delay(3000); Tray.Show(); });
        Task<bool> Following = Task.Run(() => AfterEarlyExit(Launcher, Snap, NewAccount("delta", 104, "990000000004")));
        Thread.Sleep(500);
        Stopwatch Clock = Stopwatch.StartNew();
        RobloxBackground.Snapshot Later = RobloxBackground.BeforeLaunch();
        long Waited = Clock.ElapsedMilliseconds;
        bool Got = Following.Result;
        Check("11h next launch waits for a hand-off being followed, and its snapshot leaves that process out", Got && Waited >= 2000 && !Idle(Later).ContainsKey(Tray.Id),
            $"followed={Got}, waited {Waited} ms, later snapshot=[{string.Join(",", Idle(Later).Keys)}]");
        TakeLogs();
    }

    #endregion
}
