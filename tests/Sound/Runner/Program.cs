using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

/// <summary>Apart from <see cref="Runner"/>, whose fields need the app's files to be found first.</summary>
internal static class Entry
{
    [STAThread]
    private static int Main(string[] Args)
    {
        if (Args[0] == "client") { Client.Play(); return 0; }

        // The app starts a copy of itself as the guard of its limits. Here that copy is this runner, which is told by its surroundings where the app is
        bool Guard = Args[0] == "-limits-guard", Holder = Args[0] == "holder";
        string AppDir = Guard || Holder ? Environment.GetEnvironmentVariable("RAM_TEST_APP") : Path.GetFullPath(Args[0]);

        Environment.SetEnvironmentVariable("RAM_TEST_APP", AppDir);

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string File = Path.Combine(AppDir, new AssemblyName(e.Name).Name + ".dll");
            return System.IO.File.Exists(File) ? Assembly.LoadFrom(File) : null;
        };

        if (Guard || Holder)
        {
            Runner.AsApp(Assembly.LoadFrom(Path.Combine(AppDir, "Roblox Account Manager.dll")), Args);
            return 0;
        }

        return Runner.Run(Assembly.LoadFrom(Path.Combine(AppDir, "Roblox Account Manager.dll")));
    }
}

internal static class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    private static int Passed, Failed;
    private static Assembly App;

    private static void Check(string What, bool Ok)
    {
        if (Ok) Passed++; else Failed++;
        Console.WriteLine((Ok ? "  ok      " : "  FAILED  ") + What);
    }

    private static bool Soon(Func<bool> What, int Ms = 5000)
    {
        for (long Until = Environment.TickCount64 + Ms; Environment.TickCount64 < Until; Thread.Sleep(20)) if (What()) return true;
        return What();
    }

    private static Type Load(string Name) => App.GetType("RBX_Alt_Manager.Classes." + Name, true);
    private static bool SetMute(int Pid, bool Mute) => (bool)Load("ProcessAudio").GetMethod("SetMute", Any).Invoke(null, new object[] { Pid, Mute });
    private static void UnmuteNew(Dictionary<int, HashSet<string>> Known) => Load("ProcessAudio").GetMethod("UnmuteNew", Any).Invoke(null, new object[] { Known });

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Run(Assembly Tested)
    {
        App = Tested;

        string Work = Path.Combine(Path.GetTempPath(), "RAMSoundTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;

        try
        {
            Focus();
            LettingGo();
            Timer();
            ForceClosed();
            Sound();
        }
        finally
        {
            Client.CloseAll();
            Environment.CurrentDirectory = Path.GetTempPath();
            try { Directory.Delete(Work, true); } catch (IOException) { }
        }

        Console.WriteLine($"\n{Passed} passed, {Failed} failed");
        return Failed == 0 ? 0 : 1;
    }

    private static object NewInstance(Client Of, params (string Name, object Value)[] With)
    {
        Type Kind = Load("PerformanceManager").GetNestedType("Instance", Any);
        object Made = Activator.CreateInstance(Kind, true);

        Kind.GetField("Pid", Any).SetValue(Made, Of.Pid);
        foreach ((string Name, object Value) in With) Kind.GetField(Name, Any).SetValue(Made, Value);

        return Made;
    }

    private static object NewSettings(params (string Name, object Value)[] With)
    {
        object Made = Activator.CreateInstance(Load("PerformanceSettings"));
        foreach ((string Name, object Value) in With) Made.GetType().GetField(Name).SetValue(Made, Value);
        return Made;
    }

    private static void Focus()
    {
        Console.WriteLine("\nWhich client is being used");

        using Client One = new Client(), Two = new Client();
        string[] First = One.Ask("windows").Split(' '), Other = Two.Ask("windows").Split(' ');
        IntPtr Main = (IntPtr)long.Parse(First[0]), Second = (IntPtr)long.Parse(First[1]), Foreign = (IntPtr)long.Parse(Other[0]);
        object Of = NewInstance(One, ("Window", Main));
        MethodInfo Paused = Load("PerformanceManager").GetMethod("PausedForFocus", Any);
        bool InUse(IntPtr Focused, bool Lift = true) => (bool)Paused.Invoke(null, new[] { Of, NewSettings(("PauseWhileFocused", Lift)), Focused });

        Check("its main window in front: limits and mute are lifted", InUse(Main));
        Check("a second window of its own in front: also lifted", InUse(Second));
        Check("another client in front: not lifted", !InUse(Foreign));
        Check("nothing in front: not lifted", !InUse(IntPtr.Zero));
        Check("lifting switched off: not lifted", !InUse(Main, false) && !InUse(Second, false));

        // The pass's own decision, on an instance without an account: only what counts as being used is looked at
        MethodInfo Decide = Load("PerformanceManager").GetMethods(Any).Single(Each => Each.Name == "Evaluate" && Each.GetParameters().Length == 3);
        DateTime Now = DateTime.UtcNow;
        DateTime LastUsed() => (DateTime)Of.GetType().GetField("LastInFront", Any).GetValue(Of);
        PropertyInfo Kept = Load("PerformanceManager").GetProperty("Store", Any);
        Kept.SetValue(null, Activator.CreateInstance(Load("PerformanceStore")));
        Decide.Invoke(null, new[] { Of, Now, Second });
        Check("a second window in front counts as being used", LastUsed() == Now);
        Decide.Invoke(null, new[] { Of, Now.AddSeconds(1.5), Foreign });
        Check("something else in front does not", LastUsed() == Now);

        One.Ask("minimize");
        Check("minimized: not lifted", !InUse(Main) && !InUse(Second));
    }

    /// <summary>A client the app loses sight of while it runs must not keep its CPU cap: nothing could take it off again.</summary>
    private static void LettingGo()
    {
        Console.WriteLine("\nLetting go of a client with a CPU cap");

        using Client One = new Client();
        Type Limiter = Load("PerformanceLimiter");
        object[] Opening = { One.Pid, null };
        object Limits = Limiter.GetMethod("Open", Any).Invoke(null, Opening);
        double Cap = 100.0 / Environment.ProcessorCount; // one core

        One.Ask("work");
        double Free = One.Cores(1500);

        Limiter.GetMethod("Apply", Any).Invoke(Limits, new[] { NewSettings(("CpuCapEnabled", true), ("CpuCapPercent", Math.Max(1, (int)(Cap / 4)))) });
        Thread.Sleep(700);
        double Capped = One.Cores(3000);

        object Of = NewInstance(One, ("Limiter", Limits), ("AppliedSignature", "x"));
        Load("PerformanceManager").GetMethod("Forget", Any).Invoke(null, new[] { Of });
        Thread.Sleep(700);
        double After = One.Cores(1500);

        Check($"it works at {Free:0.00} cores, capped at {Capped:0.00}", Free > 0.7 && Capped < Free * 0.7);
        Check($"let go: back at {After:0.00}", After > Free * 0.85);
        One.Process.Refresh();
        Check("and at normal priority", One.Process.PriorityClass == ProcessPriorityClass.Normal);
    }

    /// <summary>Efficiency mode on a game that is being used: its frames must still come on time.</summary>
    private static void Timer()
    {
        Console.WriteLine("\nEfficiency mode and the frame rate");

        using Client One = new Client();
        Type Limiter = Load("PerformanceLimiter");
        object Limits = Limiter.GetMethod("Open", Any).Invoke(null, new object[] { One.Pid, null });
        void InUse(bool Is) => Limiter.GetMethod("SetInUse", Any).Invoke(Limits, new object[] { Is });
        double Late() { One.Ask("late"); Thread.Sleep(2500); return double.Parse(One.Ask("late"), System.Globalization.CultureInfo.InvariantCulture); }

        One.Ask("frames");
        double Before = Late();
        Limiter.GetMethod("Apply", Any).Invoke(Limits, new[] { NewSettings(("CpuCapEnabled", false)) }); // the Custom preset's starting values, without the cap
        double Background = Late();
        InUse(true);
        double Used = Late();
        InUse(false);
        double Again = Late();

        Check($"a 240 FPS game by itself: {Before:0.0}% of its frames under 100 FPS", Before < 5);
        Console.WriteLine($"          (in the background with efficiency mode: {Background:0.0}%, and once more: {Again:0.0}%)");
        Check($"in use with efficiency mode: {Used:0.0}%", Used < 5);
        Check("in the background Windows still ignores its timer", Environment.OSVersion.Version.Build < 22000 || (Background > 20 && Again > 20));
        ((IDisposable)Limits).Dispose();
    }

    /// <summary>The app is ended from outside while there are limits: the guard has to take them off.</summary>
    private static void ForceClosed()
    {
        Console.WriteLine("\nThe app is force-closed");

        foreach (string Way in new[] { "killed", "killed with everything it started", "killed after its guard was", "closed" })
        {
            using Client One = new Client();
            One.Ask("work");

            using Process Holder = Process.Start(new ProcessStartInfo(Environment.ProcessPath, $"holder {One.Pid}") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true });
            string Said = Holder.StandardOutput.ReadLine();
            if (!int.TryParse(Said, out int GuardPid)) { Check($"{Way}: a guard starts ({Said})", false); Holder.Kill(); continue; }

            using Process Guard = Process.GetProcessById(GuardPid);
            _ = Guard.SafeHandle; // taken while it runs: it can't be opened once it has ended
            Thread.Sleep(700);
            double Capped = One.Cores(2500);

            if (Way == "killed after its guard was")
            {
                Guard.Kill();
                Check("the guard is ended: the app starts another", int.TryParse(Holder.StandardOutput.ReadLine(), out int Next) && Next != GuardPid);
                Check($"and the limits stay on ({One.Cores(2000):0.00} cores)", One.Cores(1000) < 0.7);
            }

            if (Way == "closed") { Holder.StandardInput.WriteLine("stop"); Check("closed: the guard is gone before the app", Holder.WaitForExit(6000) && Guard.HasExited); }
            else Holder.Kill(Way != "killed");

            Stopwatch Ending = Stopwatch.StartNew();
            bool Ended = Guard.WaitForExit(20000); // a busy PC takes a while to start and end programs
            long Took = Ending.ElapsedMilliseconds;
            Thread.Sleep(700);
            double After = One.Cores(1500);
            One.Process.Refresh();

            if (Way == "closed") Check($"closed: a limit the app left on is off as well (back at {After:0.00} cores)", Ended && After > 0.7);
            else Check($"{Way}: capped at {Capped:0.00} cores, then back at {After:0.00}, priority {One.Process.PriorityClass}, and the guard {(Ended ? $"ended after {Took} ms" : "is still there")}", Capped < 0.7 && After > 0.7 && One.Process.PriorityClass == ProcessPriorityClass.Normal && Ended);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void AsApp(Assembly Tested, string[] Args)
    {
        App = Tested;
        Type Kind = Load("LimitGuard");

        if (Args[0] == "-limits-guard") { Kind.GetMethod("RunAsGuard", Any).Invoke(null, new object[] { Args }); return; }

        object Limits = Load("PerformanceLimiter").GetMethod("Open", Any).Invoke(null, new object[] { int.Parse(Args[1]), null });
        Limits.GetType().GetMethod("Apply", Any).Invoke(Limits, new[] { NewSettings(("CpuCapEnabled", true), ("CpuCapPercent", Math.Max(1, 25 / Environment.ProcessorCount))) });
        Kind.GetMethod("Enable", Any).Invoke(null, null);
        Kind.GetMethod("Hold", Any).Invoke(null, new[] { Limits });

        FieldInfo Pipe = Kind.GetField("Pipe", Any);
        Console.WriteLine(Soon(() => Pipe.GetValue(null) != null, 20000) && GetNamedPipeClientProcessId(((System.IO.Pipes.PipeStream)Pipe.GetValue(null)).SafePipeHandle, out int Guard) ? Guard.ToString() : "none");

        Thread Looking = new Thread(() => // as Performance Mode's pass does
        {
            for (object Now = Pipe.GetValue(null); ; Thread.Sleep(300))
            {
                Kind.GetMethod("Rest", Any).Invoke(null, null);
                if (Pipe.GetValue(null) is not System.IO.Pipes.PipeStream New || New == Now) continue;
                Now = New;
                GetNamedPipeClientProcessId(New.SafePipeHandle, out int Another);
                Console.WriteLine(Another);
            }
        }) { IsBackground = true };
        Looking.Start();
        Console.ReadLine();
        Kind.GetMethod("Stop", Any).Invoke(null, null);
    }

    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle Pipe, out int ProcessId);

    private static void Sound()
    {
        Console.WriteLine("\nSound");

        using (Client Background = new Client())
        {
            if (Background.Ask("sound") != "ok") { Console.WriteLine("  skipped: this PC has no sound output"); return; }

            if (!Soon(() => SetMute(Background.Pid, true))) { Check("a session can be muted", false); return; }
            Check("a background client is muted", Background.Ask("muted") == "True");
            Thread.Sleep(1500); // Windows writes it down
        }

        using Client One = new Client(), Two = new Client();
        Dictionary<int, HashSet<string>> Known = new Dictionary<int, HashSet<string>> { [One.Pid] = new HashSet<string>() };

        UnmuteNew(Known);
        Check("no sound yet: nothing to do, and not taken for done", Known[One.Pid].Count == 0);

        One.Ask("sound"); Two.Ask("sound");
        Console.WriteLine($"          (the next client begins muted: {One.Ask("muted")})");
        SetMute(One.Pid, true); SetMute(Two.Pid, true); // so the checks don't depend on Windows remembering

        UnmuteNew(Known);
        Check("its sound opens late and muted: it is unmuted", One.Ask("muted") == "False" && Known[One.Pid].Count > 0);
        Check("a client that should be muted is left alone", Two.Ask("muted") == "True");

        SetMute(One.Pid, true); // as the player does in the volume mixer
        UnmuteNew(Known);
        Check("muted by the player afterwards: stays muted", One.Ask("muted") == "True");

        One.Ask("another"); // a second session, as for another device or voice chat
        Check("a second session that begins muted", One.Ask("anothermuted") == "True");
        UnmuteNew(Known);
        Check("is unmuted as well", One.Ask("anothermuted") == "False");
        Check("and the player's stays muted", One.Ask("muted") == "True");

        SetMute(One.Pid, false); UnmuteNew(Known);
        One.Ask("closesound"); // the game lets go of its sound and opens it again, as when the output device changes
        UnmuteNew(Known);
        SetMute(Two.Pid, true); // the last thing Windows remembers for the program is a mute
        Thread.Sleep(1500);
        One.Ask("sound");
        UnmuteNew(Known);
        Check("sound closed and opened again: not muted", One.Ask("muted") == "False");

        Known[One.Pid].Add("a session that has ended"); // its id can come back with a new one
        UnmuteNew(Known);
        Check("a session that has ended is forgotten", !Known[One.Pid].Contains("a session that has ended") && Known[One.Pid].Count > 0);

        Stopwatch Took = Stopwatch.StartNew();
        for (int i = 0; i < 20; i++) UnmuteNew(Known);
        Console.WriteLine($"          (one look costs {Took.Elapsed.TotalMilliseconds / 20:0.0} ms)");

        SetMute(One.Pid, false); SetMute(Two.Pid, false); // Windows remembers it for this runner
        Thread.Sleep(1500);
    }
}

/// <summary>A stand-in for a Roblox client: two windows that never take the focus, silence, and one busy thread. Told what to do through its input.</summary>
internal sealed class Client : IDisposable
{
    private static readonly List<Client> All = new List<Client>();

    public readonly Process Process;
    public int Pid => Process.Id;

    public Client()
    {
        Process = Process.Start(new ProcessStartInfo(Environment.ProcessPath, "client") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true });
        All.Add(this);
    }

    public string Ask(string What) { Process.StandardInput.WriteLine(What); return Process.StandardOutput.ReadLine(); }

    /// <summary>How many cores it uses, over this time.</summary>
    public double Cores(int Ms)
    {
        Process.Refresh();
        TimeSpan Before = Process.TotalProcessorTime;
        Stopwatch Took = Stopwatch.StartNew();
        Thread.Sleep(Ms);
        Process.Refresh();
        return (Process.TotalProcessorTime - Before) / Took.Elapsed;
    }

    public void Dispose()
    {
        try { if (!Process.HasExited) { Process.Kill(); Process.WaitForExit(2000); } } catch (InvalidOperationException) { }
        All.Remove(this);
        Process.Dispose();
    }

    public static void CloseAll() { foreach (Client Each in All.ToArray()) Each.Dispose(); }

    private sealed class Quiet : System.Windows.Forms.Form
    {
        protected override bool ShowWithoutActivation => true;
        protected override System.Windows.Forms.CreateParams CreateParams { get { System.Windows.Forms.CreateParams Made = base.CreateParams; Made.ExStyle |= 0x08000000 | 0x80; return Made; } }
    }

    public static void Play()
    {
        Quiet Main = null, Second = null;
        using ManualResetEventSlim Shown = new ManualResetEventSlim();

        Thread Windows = new Thread(() =>
        {
            Main = new Quiet { Text = "Main" }; Second = new Quiet { Text = "Second" };
            Main.Show(); Second.Show();
            Shown.Set();
            System.Windows.Forms.Application.Run();
        }) { IsBackground = true };
        Windows.SetApartmentState(ApartmentState.STA);
        Windows.Start();
        Shown.Wait();

        Playing First = null, Another = null;

        for (string Line; (Line = Console.ReadLine()) != null;)
        {
            string Answer = "ok";

            try
            {
                if (Line == "windows") Main.Invoke(() => Answer = $"{Main.Handle} {Second.Handle}");
                else if (Line == "minimize") Main.Invoke(() => Main.WindowState = System.Windows.Forms.FormWindowState.Minimized);
                else if (Line == "work") new Thread(() => { while (true) { } }) { IsBackground = true }.Start();
                else if (Line == "frames") new Thread(Frames) { IsBackground = true, Priority = ThreadPriority.Highest }.Start();
                else if (Line == "late") { Answer = (100.0 * Interlocked.Exchange(ref Slow, 0) / Math.Max(1, Interlocked.Exchange(ref Count, 0))).ToString(System.Globalization.CultureInfo.InvariantCulture); }
                else if (Line == "sound") First = new Playing(Guid.Empty);
                else if (Line == "closesound") { First.Close(); First = null; }
                else if (Line == "another") { Another = new Playing(Guid.NewGuid()); Another.Muted = true; }
                else if (Line == "muted") Answer = First.Muted.ToString();
                else if (Line == "anothermuted") Answer = Another.Muted.ToString();
            }
            catch (Exception x) { Answer = x.GetType().Name + " " + x.Message.ReplaceLineEndings(" "); }

            Console.WriteLine(Answer);
        }
    }

    private static int Slow, Count;

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint Ms);

    /// <summary>240 frames a second of 1.5 ms of work, waiting for the next one with the timer.</summary>
    private static void Frames()
    {
        timeBeginPeriod(1);

        Stopwatch Clock = Stopwatch.StartNew();
        double Next = 0, Last = 0;

        while (true)
        {
            for (double From = Clock.Elapsed.TotalMilliseconds; Clock.Elapsed.TotalMilliseconds < From + 1.5;) { }

            Next = Math.Max(Next + 1000 / 240.0, Clock.Elapsed.TotalMilliseconds);
            while (Next - Clock.Elapsed.TotalMilliseconds > 1) Thread.Sleep(1);
            while (Clock.Elapsed.TotalMilliseconds < Next) { }

            if (Clock.Elapsed.TotalMilliseconds - Last > 10) Interlocked.Increment(ref Slow);
            Interlocked.Increment(ref Count);
            Last = Clock.Elapsed.TotalMilliseconds;
        }
    }

    /// <summary>An audio session on the default output that plays nothing but silence.</summary>
    private sealed class Playing
    {
        private readonly IAudioClient Sound;
        private readonly ISimpleAudioVolume Volume;

        public Playing(Guid Session)
        {
            IMMDeviceEnumerator Devices = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"), true));
            Marshal.ThrowExceptionForHR(Devices.GetDefaultAudioEndpoint(0, 0, out IMMDevice Device));
            Guid Wanted = typeof(IAudioClient).GUID;
            Marshal.ThrowExceptionForHR(Device.Activate(ref Wanted, 23, IntPtr.Zero, out object Made));
            Sound = (IAudioClient)Made;
            Marshal.ThrowExceptionForHR(Sound.GetMixFormat(out IntPtr Format));
            Marshal.ThrowExceptionForHR(Sound.Initialize(0, 0, 10_000_000, 0, Format, ref Session)); // shared; nothing is ever written to it: silence
            Marshal.FreeCoTaskMem(Format);
            Wanted = typeof(ISimpleAudioVolume).GUID;
            Marshal.ThrowExceptionForHR(Sound.GetService(ref Wanted, out object Found));
            Volume = (ISimpleAudioVolume)Found;
            Marshal.ThrowExceptionForHR(Sound.Start());
        }

        public void Close()
        {
            Sound.Stop();
            Marshal.FinalReleaseComObject(Volume);
            Marshal.FinalReleaseComObject(Sound);
        }

        public bool Muted
        {
            get { Marshal.ThrowExceptionForHR(Volume.GetMute(out bool Is)); return Is; }
            set { Guid Context = Guid.Empty; Marshal.ThrowExceptionForHR(Volume.SetMute(value, ref Context)); }
        }
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int DataFlow, int StateMask, out IntPtr Devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int DataFlow, int Role, out IMMDevice Device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid InterfaceId, int ClsCtx, IntPtr ActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object Interface);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int ShareMode, int StreamFlags, long BufferDuration, long Periodicity, IntPtr Format, ref Guid Session);
        [PreserveSig] int GetBufferSize(out uint Frames);
        [PreserveSig] int GetStreamLatency(out long Latency);
        [PreserveSig] int GetCurrentPadding(out uint Frames);
        [PreserveSig] int IsFormatSupported(int ShareMode, IntPtr Format, IntPtr Closest);
        [PreserveSig] int GetMixFormat(out IntPtr Format);
        [PreserveSig] int GetDevicePeriod(out long Usual, out long Least);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr Event);
        [PreserveSig] int GetService(ref Guid InterfaceId, [MarshalAs(UnmanagedType.IUnknown)] out object Service);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float Level, ref Guid Context);
        [PreserveSig] int GetMasterVolume(out float Level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool Mute, ref Guid Context);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool Mute);
    }
}
