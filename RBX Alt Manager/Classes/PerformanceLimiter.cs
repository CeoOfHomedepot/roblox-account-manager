using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Puts Windows resource limits on one process and takes them off again.
    /// Everything here is an ordinary scheduling or quota setting (the same kind Task Manager changes);
    /// nothing reads or writes the target's memory.
    /// </summary>
    internal sealed class PerformanceLimiter : IDisposable
    {
        public int Pid { get; }

        private IntPtr Handle;
        private IntPtr Job;
        private bool InJob;

        private PerformanceLimiter(int Pid, IntPtr Handle)
        {
            this.Pid = Pid;
            this.Handle = Handle;
        }

        public static PerformanceLimiter Open(int Pid, out string Error)
        {
            Error = null;

            IntPtr Handle = OpenProcess(PROCESS_TERMINATE | PROCESS_SET_QUOTA | PROCESS_SET_INFORMATION | PROCESS_QUERY_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION, false, Pid);

            if (Handle == IntPtr.Zero)
                Handle = OpenProcess(PROCESS_TERMINATE | PROCESS_SET_QUOTA | PROCESS_SET_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION, false, Pid);

            if (Handle == IntPtr.Zero)
            {
                int Code = Marshal.GetLastWin32Error();

                Error = Code == 5 ? "Access denied (is Roblox running as administrator?)" : new Win32Exception(Code).Message;

                return null;
            }

            return new PerformanceLimiter(Pid, Handle);
        }

        /// <summary>For <see cref="LimitGuard"/>: the same limits, by handles another copy of the app gave this one.</summary>
        public static PerformanceLimiter FromHandles(int Pid, IntPtr Process, IntPtr Job) => new PerformanceLimiter(Pid, Process) { Job = Job, InJob = Job != IntPtr.Zero };

        /// <summary>Gives another process its own copies of the handles. The job is zero while there is none, the process when Windows refuses.</summary>
        public (IntPtr Process, IntPtr Job) CopyHandlesTo(SafeProcessHandle Other)
        {
            if (Handle == IntPtr.Zero || !DuplicateHandle(GetCurrentProcess(), Handle, Other, out IntPtr Process, 0, false, DUPLICATE_SAME_ACCESS)) return default;

            IntPtr Shared = IntPtr.Zero;

            if (InJob && !DuplicateHandle(GetCurrentProcess(), Job, Other, out Shared, 0, false, DUPLICATE_SAME_ACCESS)) Shared = IntPtr.Zero;

            return (Process, Shared);
        }

        /// <summary>
        /// Efficiency mode has Windows ignore the timer the process asks for. A game waits for its next frame with it: in front, every other frame
        /// then comes up to 15 ms late, so 240 FPS keeps falling to about 65. So while the window is in use the timer is left alone; the rest of
        /// efficiency mode stays.
        /// </summary>
        public void SetInUse(bool Now)
        {
            if (InUse == Now) return;

            InUse = Now;

            if (Power == PowerMode.Efficiency) SetPowerMode(PowerMode.Efficiency);
        }

        private bool InUse;
        private PowerMode Power = PowerMode.Automatic;

        /// <summary>Applies every limit in <paramref name="Settings"/>. Returns the names of the ones Windows refused.</summary>
        public List<string> Apply(PerformanceSettings Settings)
        {
            List<string> Failed = new List<string>();

            if (!SetPriorityClass(Handle, (uint)Settings.Priority)) Failed.Add("priority");

            if (!SetCores(Settings.LimitCores ? Settings.CoreMask : ulong.MaxValue)) Failed.Add("cores");

            if (!SetPowerMode(Settings.EfficiencyMode ? PowerMode.Efficiency : Settings.FullSpeed ? PowerMode.FullSpeed : PowerMode.Automatic))
                Failed.Add(Settings.FullSpeed && !Settings.EfficiencyMode ? "full speed" : "efficiency mode");

            if (!SetMemoryPriority(Settings.LowMemoryPriority ? MEMORY_PRIORITY_VERY_LOW : MEMORY_PRIORITY_NORMAL)) Failed.Add("memory priority");

            if (!SetIoPriority(Settings.LowIoPriority ? IO_PRIORITY_VERY_LOW : IO_PRIORITY_NORMAL)) Failed.Add("disk priority");

            // Windows refuses this until the process has opened the graphics card, so PerformanceManager retries it for a while.
            if (!ApplyGpuPriority(Settings) && Settings.GpuPriority != GpuPriorityLevel.Normal) Failed.Add(GpuPriorityFailure);

            bool WantCap = Settings.CpuCapEnabled && Settings.CpuCapPercent < 100;

            if (WantCap || Settings.HardRamLimit || InJob)
            {
                if (!EnsureJob())
                {
                    if (WantCap) Failed.Add("CPU cap");
                    if (Settings.HardRamLimit) Failed.Add("RAM limit");
                }
                else
                {
                    if (!SetJobCpuCap(WantCap ? Settings.CpuCapPercent : 0) && WantCap) Failed.Add("CPU cap");
                    if (!SetJobMemoryLimit(Settings.HardRamLimit ? Settings.HardRamLimitMB : 0) && Settings.HardRamLimit) Failed.Add("RAM limit");
                }
            }

            return Failed;
        }

        /// <summary>The name <see cref="Apply"/> reports when Windows refuses the GPU priority.</summary>
        public const string GpuPriorityFailure = "GPU priority";

        public bool ApplyGpuPriority(PerformanceSettings Settings) => SetGpuPriority((int)Settings.GpuPriority);

        /// <summary>Puts every setting back to the Windows default.</summary>
        public void Revert()
        {
            SetPriorityClass(Handle, (uint)ProcessPriorityClass.Normal);
            SetCores(ulong.MaxValue);
            SetPowerMode(PowerMode.Automatic);
            SetMemoryPriority(MEMORY_PRIORITY_NORMAL);
            SetIoPriority(IO_PRIORITY_NORMAL);
            SetGpuPriority(GPU_PRIORITY_NORMAL);

            if (InJob)
            {
                // A process can never leave a job, so the job stays and its limits are switched off instead.
                SetJobCpuCap(0);
                SetJobMemoryLimit(0);
            }
        }

        /// <summary>Asks Windows to move the process's idle memory out of RAM. Pages come back as they are touched.</summary>
        public bool TrimWorkingSet() => K32EmptyWorkingSet(Handle);

        private bool SetCores(ulong Mask)
        {
            if (!GetProcessAffinityMask(Handle, out UIntPtr _, out UIntPtr SystemMask)) return false;

            ulong Wanted = Mask & SystemMask.ToUInt64();

            if (Wanted == 0) return false; // every chosen core is missing on this machine

            return SetProcessAffinityMask(Handle, new UIntPtr(Wanted));
        }

        private enum PowerMode
        {
            /// <summary>Windows decides, from whether the window is in front, visible or playing sound. The state a process starts in.</summary>
            Automatic,
            /// <summary>EcoQoS: lower clock speeds, efficiency cores, and its requests for a faster system timer ignored.</summary>
            Efficiency,
            /// <summary>HighQoS: never slowed down or moved to efficiency cores, even when minimized, and its timer requests always honoured.</summary>
            FullSpeed
        }

        private bool SetPowerMode(PowerMode Mode)
        {
            // A bit set in ControlMask takes that decision away from Windows; the same bit in StateMask turns the
            // throttling on, and leaving it clear turns it off. ControlMask 0 hands everything back to Windows.
            uint Control = Mode == PowerMode.Automatic ? 0 : PROCESS_POWER_THROTTLING_EXECUTION_SPEED | PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION;
            uint State = Mode != PowerMode.Efficiency ? 0 : InUse ? PROCESS_POWER_THROTTLING_EXECUTION_SPEED : Control;

            Power = Mode;

            if (SetPowerThrottling(Control, State)) return true;

            // Windows 10 before 21H2 has no timer setting and refuses the whole call when it is included.
            uint Timer = PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION;

            return Mode != PowerMode.Automatic && SetPowerThrottling(Control & ~Timer, State & ~Timer);
        }

        private bool SetPowerThrottling(uint Control, uint State)
        {
            PROCESS_POWER_THROTTLING_STATE Info = new PROCESS_POWER_THROTTLING_STATE { Version = 1, ControlMask = Control, StateMask = State };

            return SetProcessInformation(Handle, ProcessPowerThrottling, ref Info, Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
        }

        private bool SetMemoryPriority(uint Priority) => SetProcessInformation(Handle, ProcessMemoryPriority, ref Priority, sizeof(uint));

        private bool SetIoPriority(int Priority)
        {
            try { return NtSetInformationProcess(Handle, ProcessIoPriority, ref Priority, sizeof(int)) >= 0; }
            catch (EntryPointNotFoundException) { return false; }
        }

        private bool SetGpuPriority(int Priority)
        {
            try { return D3DKMTSetProcessSchedulingPriorityClass(Handle, Priority) >= 0; }
            catch (Exception x) when (x is EntryPointNotFoundException || x is DllNotFoundException) { return false; }
        }

        private bool EnsureJob()
        {
            if (InJob) return true;

            if (Job == IntPtr.Zero)
                Job = CreateJobObjectW(IntPtr.Zero, null);

            if (Job == IntPtr.Zero) return false;

            InJob = AssignProcessToJobObject(Job, Handle);

            if (!InJob)
                Program.Logger.Error($"Could not put process {Pid} in a job object: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");

            return InJob;
        }

        /// <param name="Percent">Share of the whole machine; 0 turns the cap off.</param>
        private bool SetJobCpuCap(int Percent)
        {
            JOBOBJECT_CPU_RATE_CONTROL_INFORMATION Info = new JOBOBJECT_CPU_RATE_CONTROL_INFORMATION();

            if (Percent > 0)
            {
                Info.ControlFlags = JOB_OBJECT_CPU_RATE_CONTROL_ENABLE | JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP;
                Info.CpuRate = (uint)(Math.Max(1, Math.Min(100, Percent)) * 100); // hundredths of a percent
            }

            return SetInformationJobObject(Job, JobObjectCpuRateControlInformation, ref Info, (uint)Marshal.SizeOf<JOBOBJECT_CPU_RATE_CONTROL_INFORMATION>());
        }

        /// <param name="LimitMB">Committed memory allowed; 0 removes the limit.</param>
        private bool SetJobMemoryLimit(int LimitMB)
        {
            JOBOBJECT_EXTENDED_LIMIT_INFORMATION Info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();

            if (LimitMB > 0)
            {
                Info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_PROCESS_MEMORY;
                Info.ProcessMemoryLimit = new UIntPtr((ulong)LimitMB * 1024UL * 1024UL);
            }

            return SetInformationJobObject(Job, JobObjectExtendedLimitInformation, ref Info, (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>());
        }

        public void Dispose()
        {
            LimitGuard.Drop(Pid);

            if (Handle != IntPtr.Zero) { Win32.Release(Handle); Handle = IntPtr.Zero; }
            if (Job != IntPtr.Zero) { Win32.Release(Job); Job = IntPtr.Zero; }
        }

        #region Window helpers

        public static bool IsMinimized(IntPtr Window) => Window != IntPtr.Zero && Win32.IsMinimized(Window);

        public static void MinimizeWindow(IntPtr Window)
        {
            if (Window == IntPtr.Zero || Win32.IsMinimized(Window)) return;

            // A focused window has to hand focus to the next one, otherwise it stays "in use" while minimized.
            ShowWindowAsync(Window, Window == Win32.WindowInFront() ? SW_MINIMIZE : SW_SHOWMINNOACTIVE);
        }

        /// <summary>
        /// Sizes the window without bringing it forward. A minimized window gets the size it opens at when restored,
        /// so it stays minimized. Windows and Roblox raise a size below their minimum to that minimum.
        /// </summary>
        public static void ResizeWindow(IntPtr Window, PerformanceWindowSize Size, int CustomWidth, int CustomHeight)
        {
            if (Window == IntPtr.Zero || Size == PerformanceWindowSize.Unchanged) return;

            Win32.Area Work = WorkArea(Window);
            int ScreenWidth = Work.Width, ScreenHeight = Work.Height;

            int Width, Height;

            switch (Size)
            {
                case PerformanceWindowSize.Full: Width = ScreenWidth; Height = ScreenHeight; break;
                case PerformanceWindowSize.Medium: Width = Math.Min(1280, ScreenWidth); Height = Math.Min(720, ScreenHeight); break;
                // The smallest size allowed (a minimized window's restore size is not raised by Windows, so it is asked for directly).
                case PerformanceWindowSize.Smallest: Width = Math.Max(1, GetSystemMetrics(SM_CXMINTRACK)); Height = Math.Max(1, GetSystemMetrics(SM_CYMINTRACK)); break;
                default: Width = CustomWidth; Height = CustomHeight; break;
            }

            // Full fills the screen the window is on; every other size keeps the window where it is.
            if (Size == PerformanceWindowSize.Full)
                WindowArranger.SetBounds(Window, Work.Left, Work.Top, Width, Height);
            else
                WindowArranger.SetBounds(Window, null, null, Width, Height);
        }

        private static Win32.Area WorkArea(IntPtr Window)
        {
            MONITORINFO Info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };

            if (GetMonitorInfo(MonitorFromWindow(Window, MONITOR_DEFAULTTONEAREST), ref Info)) return Info.rcWork;

            return new Win32.Area { Right = 1920, Bottom = 1080 };
        }

        #endregion

        #region Native

        private const uint PROCESS_TERMINATE = 0x0001;
        private const uint PROCESS_SET_QUOTA = 0x0100;
        private const uint PROCESS_SET_INFORMATION = 0x0200;
        private const uint PROCESS_QUERY_INFORMATION = 0x0400;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        private const int ProcessMemoryPriority = 0;      // PROCESS_INFORMATION_CLASS
        private const int ProcessPowerThrottling = 4;     // PROCESS_INFORMATION_CLASS
        private const int ProcessIoPriority = 33;         // PROCESSINFOCLASS (ntdll)

        private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;
        private const uint PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION = 0x4;

        private const uint MEMORY_PRIORITY_VERY_LOW = 1;
        private const uint MEMORY_PRIORITY_NORMAL = 5;

        private const int IO_PRIORITY_VERY_LOW = 0;
        private const int IO_PRIORITY_NORMAL = 2;

        private const int GPU_PRIORITY_NORMAL = 2;        // D3DKMT_SCHEDULINGPRIORITYCLASS

        private const int JobObjectExtendedLimitInformation = 9;
        private const int JobObjectCpuRateControlInformation = 15;

        private const uint JOB_OBJECT_LIMIT_PROCESS_MEMORY = 0x00000100;
        private const uint JOB_OBJECT_CPU_RATE_CONTROL_ENABLE = 0x1;
        private const uint JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP = 0x4;

        private const int SW_MINIMIZE = 6;
        private const int SW_SHOWMINNOACTIVE = 7;

        private const uint MONITOR_DEFAULTTONEAREST = 2;
        private const int SM_CXMINTRACK = 34;
        private const int SM_CYMINTRACK = 35;

        private struct MONITORINFO
        {
            public int cbSize;
            public Win32.Area rcMonitor;
            public Win32.Area rcWork;
            public uint dwFlags;
        }

        private struct PROCESS_POWER_THROTTLING_STATE
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        private struct JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
        {
            public uint ControlFlags;
            public uint CpuRate;
        }

        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        private const uint DUPLICATE_SAME_ACCESS = 2;

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DuplicateHandle(IntPtr From, IntPtr Source, SafeProcessHandle To, out IntPtr Copy, uint Access, bool Inherit, uint Options);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint Access, bool Inherit, int Pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetPriorityClass(IntPtr Process, uint PriorityClass);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessAffinityMask(IntPtr Process, out UIntPtr ProcessMask, out UIntPtr SystemMask);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessAffinityMask(IntPtr Process, UIntPtr Mask);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessInformation(IntPtr Process, int Class, ref PROCESS_POWER_THROTTLING_STATE Info, int Size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessInformation(IntPtr Process, int Class, ref uint Info, int Size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool K32EmptyWorkingSet(IntPtr Process);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObjectW(IntPtr Attributes, string Name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr Job, IntPtr Process);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr Job, int Class, ref JOBOBJECT_CPU_RATE_CONTROL_INFORMATION Info, uint Size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr Job, int Class, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION Info, uint Size);

        [DllImport("ntdll.dll")]
        private static extern int NtSetInformationProcess(IntPtr Process, int Class, ref int Info, int Size);

        [DllImport("gdi32.dll")]
        private static extern int D3DKMTSetProcessSchedulingPriorityClass(IntPtr Process, int Priority);

        [DllImport("user32.dll")]
        private static extern bool ShowWindowAsync(IntPtr Window, int Command);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr Window, uint Flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool GetMonitorInfo(IntPtr Monitor, ref MONITORINFO Info);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int Index);

        #endregion
    }
}
