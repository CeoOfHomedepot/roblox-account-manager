using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;

namespace RBX_Alt_Manager.Classes
{
    public sealed class PcMemory
    {
        /// <summary>All in MB. The limit is RAM plus the page file as it is now; "used" is what every program has reserved.</summary>
        public long TotalRam, FreeRam, CommitLimit, CommitUsed;
    }

    public sealed class PcGraphics
    {
        public string Name = string.Empty, Id = string.Empty;
        public DateTime? DriverDate;

        /// <summary>A graphics card of its own, rather than one built into the processor.</summary>
        public bool Separate =>
            Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || Name.Contains("GeForce", StringComparison.OrdinalIgnoreCase)
            || Name.Contains("Radeon RX", StringComparison.OrdinalIgnoreCase) || Name.Contains("Radeon Pro", StringComparison.OrdinalIgnoreCase) || Name.Contains("Radeon(TM) RX", StringComparison.OrdinalIgnoreCase)
            || System.Text.RegularExpressions.Regex.IsMatch(Name, @"Arc(\(TM\))? [AB]\d{3}", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    public sealed class PcScreen
    {
        /// <summary>The adapter output it is on now ("\\.\DISPLAY1"), and the screen's own id, which stays the same when that changes.</summary>
        public string Output, Id, Name;
        public int Width, Height, Hz, BestHz;
        public bool Main;
    }

    public sealed class PcMemoryStick
    {
        public long Megabytes;
        /// <summary>In MT/s as Windows gives them. Some boards give the real clock instead, which is half of that.</summary>
        public int Rated, Running;
        public int Type; // SMBIOS: 24 DDR3, 26 DDR4, 34 DDR5
    }

    /// <summary>
    /// Everything the PC check reads from Windows and changes in it, in one place, so the tests can put a made-up PC in its place.
    /// Only the page file needs an administrator; for that Windows' own reg.exe is started, never the app itself.
    /// </summary>
    public class PcSystem
    {
        private const string MemoryKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";

        #region Memory and page file

        public virtual PcMemory Memory()
        {
            PERFORMANCE_INFORMATION Info = new PERFORMANCE_INFORMATION { Size = Marshal.SizeOf<PERFORMANCE_INFORMATION>() };

            if (!K32GetPerformanceInfo(out Info, Info.Size)) throw new Win32Exception();

            long Page = (long)Info.PageSize.ToUInt64();
            long MB(UIntPtr Pages) => (long)Pages.ToUInt64() * Page / 1024 / 1024;

            return new PcMemory { TotalRam = MB(Info.PhysicalTotal), FreeRam = MB(Info.PhysicalAvailable), CommitLimit = MB(Info.CommitLimit), CommitUsed = MB(Info.CommitTotal) };
        }

        /// <summary>Windows' own list of page files: "?:\pagefile.sys" when it manages them by itself, otherwise "C:\pagefile.sys smallest largest" for each. Null when it can't be read.</summary>
        public virtual string[] PageFiles()
        {
            using RegistryKey Key = Registry.LocalMachine.OpenSubKey(MemoryKey);

            return Key?.GetValue("PagingFiles") is string[] Files ? Files.Where(Each => !string.IsNullOrWhiteSpace(Each)).ToArray() : null;
        }

        /// <summary>Windows asks for an administrator first. False when that was refused or nothing was changed.</summary>
        public virtual bool SetPageFiles(string[] Files)
        {
            string Data = string.Join(@"\0", Files); // how reg.exe takes several lines; PcCheck lets only page file lines through, so there is nothing in it that could end the quotes

            try
            {
                using Process Writing = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "reg.exe"), $"add \"HKLM\\{MemoryKey}\" /v PagingFiles /t REG_MULTI_SZ /d \"{Data}\" /f")
                { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Environment.SystemDirectory });

                if (Writing == null || !Writing.WaitForExit(60000)) return false;
            }
            catch (Exception x) when (x is Win32Exception || x is InvalidOperationException) { return false; } // the administrator prompt was refused

            return (PageFiles() ?? Array.Empty<string>()).SequenceEqual(Files);
        }

        public virtual string SystemDrive => Path.GetPathRoot(Environment.SystemDirectory);

        /// <summary>Free and total space in MB, or null for a drive that isn't there.</summary>
        public virtual (long Free, long Total)? Space(string Drive)
        {
            try { DriveInfo Info = new DriveInfo(Drive); return (Info.TotalFreeSpace / 1024 / 1024, Info.TotalSize / 1024 / 1024); }
            catch (Exception x) when (x is IOException || x is ArgumentException || x is UnauthorizedAccessException) { return null; }
        }

        public virtual DateTime StartedAt => DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

        #endregion

        #region Power

        public virtual Guid? PowerPlan()
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr Found) != 0) return null;

            try { return Marshal.PtrToStructure<Guid>(Found); } finally { LocalFree(Found); }
        }

        public virtual bool SetPowerPlan(Guid Plan) => PowerSetActiveScheme(IntPtr.Zero, ref Plan) == 0;

        /// <summary>The "Power mode" of Windows 10 and 11's settings, which sits on top of the plan. Null where Windows has none.</summary>
        public virtual Guid? PowerMode()
        {
            try { return PowerGetActualOverlayScheme(out Guid Mode) == 0 ? Mode : null; }
            catch (EntryPointNotFoundException) { return null; }
        }

        public virtual bool SetPowerMode(Guid Mode)
        {
            try { return PowerSetActiveOverlayScheme(Mode) == 0; }
            catch (EntryPointNotFoundException) { return false; }
        }

        public virtual bool OnBattery => GetSystemPowerStatus(out SYSTEM_POWER_STATUS Status) && Status.ACLineStatus == 0;

        public virtual bool HasBattery => GetSystemPowerStatus(out SYSTEM_POWER_STATUS Status) && (Status.BatteryFlag & 128) == 0 && Status.BatteryFlag != 255;

        #endregion

        #region This user's registry

        /// <summary>A number or a text of this user's settings, or null when it isn't there.</summary>
        public virtual object UserValue(string Key, string Name)
        {
            using RegistryKey Opened = Registry.CurrentUser.OpenSubKey(Key);

            return Opened?.GetValue(Name);
        }

        /// <summary>Null takes the value away.</summary>
        public virtual bool SetUserValue(string Key, string Name, object Value)
        {
            try
            {
                using RegistryKey Opened = Registry.CurrentUser.CreateSubKey(Key);

                if (Value == null) Opened.DeleteValue(Name, false);
                else Opened.SetValue(Name, Value, Value is int ? RegistryValueKind.DWord : RegistryValueKind.String);

                return true;
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException || x is System.Security.SecurityException) { return false; }
        }

        #endregion

        #region Graphics, memory sticks and the board

        public virtual List<PcGraphics> Graphics()
        {
            List<PcGraphics> Found = new List<PcGraphics>();

            foreach (ManagementObject Each in Ask("SELECT Name, PNPDeviceID, DriverDate FROM Win32_VideoController"))
                using (Each)
                {
                    PcGraphics Card = new PcGraphics { Name = Each["Name"] as string ?? string.Empty, Id = Each["PNPDeviceID"] as string ?? string.Empty };

                    try { if (Each["DriverDate"] is string Date) Card.DriverDate = ManagementDateTimeConverter.ToDateTime(Date); } catch (ArgumentOutOfRangeException) { }

                    if (Card.Id.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase)) Found.Add(Card); // not the made-up ones of remote desktop programs
                }

            return Found;
        }

        /// <summary>The biggest graphics card's own memory in MB. 0 when Windows doesn't say, or when the graphics are part of the processor and use the RAM.</summary>
        public virtual long GraphicsMemory()
        {
            long Most = 0;
            HashSet<string> Here = Graphics().Where(Each => Each.Separate).Select(Each => Each.Name).ToHashSet(); // cards that were taken out stay in the registry

            using RegistryKey Cards = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");

            foreach (string Name in Cards?.GetSubKeyNames() ?? Array.Empty<string>())
                if (Name.Length == 4 && Name.All(char.IsDigit)) // the others are closed to anyone but an administrator
                    using (RegistryKey Card = Cards.OpenSubKey(Name))
                        if (Here.Contains(Card?.GetValue("DriverDesc") as string ?? string.Empty) && Card.GetValue("HardwareInformation.qwMemorySize") is long Size) Most = Math.Max(Most, Size / 1024 / 1024);

            return Most;
        }

        public virtual List<PcMemoryStick> Sticks()
        {
            List<PcMemoryStick> Found = new List<PcMemoryStick>();

            foreach (ManagementObject Each in Ask("SELECT Capacity, Speed, ConfiguredClockSpeed, SMBIOSMemoryType FROM Win32_PhysicalMemory"))
                using (Each)
                    Found.Add(new PcMemoryStick
                    {
                        Megabytes = (long)(Convert.ToUInt64(Each["Capacity"] ?? 0UL) / 1024 / 1024),
                        Rated = Convert.ToInt32(Each["Speed"] ?? 0),
                        Running = Convert.ToInt32(Each["ConfiguredClockSpeed"] ?? 0),
                        Type = Convert.ToInt32(Each["SMBIOSMemoryType"] ?? 0)
                    });

            return Found;
        }

        /// <summary>The motherboard's maker and name, such as "ASUSTeK COMPUTER INC. ROG STRIX B550-F".</summary>
        public virtual string Board()
        {
            foreach (ManagementObject Each in Ask("SELECT Manufacturer, Product FROM Win32_BaseBoard"))
                using (Each) return $"{Each["Manufacturer"]} {Each["Product"]}".Trim();

            return string.Empty;
        }

        private static IEnumerable<ManagementObject> Ask(string Query, string Where = null)
        {
            using ManagementObjectSearcher Searcher = new ManagementObjectSearcher(Where == null ? null : new ManagementScope(Where), new ObjectQuery(Query), new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(10), ReturnImmediately = false });
            using ManagementObjectCollection All = Searcher.Get();

            foreach (ManagementObject Each in All) yield return Each;
        }

        /// <summary>Every installed Roblox player. Each Roblox update makes a new folder.</summary>
        public virtual List<string> RobloxPrograms()
        {
            try
            {
                return !Directory.Exists(RobloxVersions.Root) ? new List<string>()
                    : Directory.GetDirectories(RobloxVersions.Root).Select(Each => Path.Combine(Each, "RobloxPlayerBeta.exe")).Where(File.Exists).ToList();
            }
            catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { return new List<string>(); }
        }

        #endregion

        #region Screens

        public virtual List<PcScreen> Screens()
        {
            List<PcScreen> Found = new List<PcScreen>();
            DISPLAY_DEVICE Output = DISPLAY_DEVICE.New();

            for (uint At = 0; EnumDisplayDevicesW(null, At, ref Output, 0); At++, Output = DISPLAY_DEVICE.New())
            {
                if ((Output.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) == 0 || (Output.StateFlags & DISPLAY_DEVICE_MIRRORING_DRIVER) != 0) continue;

                DEVMODE Now = DEVMODE.New();
                DISPLAY_DEVICE Monitor = DISPLAY_DEVICE.New();

                if (!EnumDisplaySettingsW(Output.DeviceName, ENUM_CURRENT_SETTINGS, ref Now) || !EnumDisplayDevicesW(Output.DeviceName, 0, ref Monitor, 0) || Now.dmDisplayFrequency <= 1) continue; // 1 and below: "the hardware's own"

                PcScreen Screen = new PcScreen { Output = Output.DeviceName, Id = Monitor.DeviceID, Name = string.IsNullOrWhiteSpace(Monitor.DeviceString) ? "Screen" : Monitor.DeviceString, Width = Now.dmPelsWidth, Height = Now.dmPelsHeight, Hz = Now.dmDisplayFrequency, BestHz = Now.dmDisplayFrequency, Main = (Output.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0 };
                DEVMODE Mode = DEVMODE.New();

                // Without the "raw" flag Windows lists only what the screen itself says it can show
                for (int Index = 0; EnumDisplaySettingsW(Output.DeviceName, Index, ref Mode); Index++, Mode = DEVMODE.New())
                    if (Mode.dmPelsWidth == Now.dmPelsWidth && Mode.dmPelsHeight == Now.dmPelsHeight && Mode.dmBitsPerPel == Now.dmBitsPerPel && (Mode.dmDisplayFlags & DM_INTERLACED) == 0)
                        Screen.BestHz = Math.Max(Screen.BestHz, Mode.dmDisplayFrequency);

                Found.Add(Screen);
            }

            return Found;
        }

        /// <summary>What a screen calls itself ("VG32AQL1A"), or null when it doesn't say. Windows' usual name is "Generic PnP Monitor" for nearly all.</summary>
        public virtual string ScreenName(string Id)
        {
            string Model = Id?.Split('\\').ElementAtOrDefault(1); // MONITOR\AUS3202\{...}\0002, and in the other list DISPLAY\AUS3202\5&...

            if (string.IsNullOrEmpty(Model)) return null;

            foreach (ManagementObject Each in Ask("SELECT InstanceName, UserFriendlyName FROM WmiMonitorID", @"root\wmi"))
                using (Each)
                    if ((Each["InstanceName"] as string)?.Split('\\').ElementAtOrDefault(1) == Model && Each["UserFriendlyName"] is ushort[] Letters)
                        return new string(Letters.TakeWhile(Letter => Letter != 0).Select(Letter => (char)Letter).ToArray()).Trim() is string Name && Name.Length > 0 ? Name : null;

            return null;
        }

        /// <summary>Changes only how often the screen is drawn. Keep: false for a try, which Windows forgets when the user signs out.</summary>
        public virtual bool SetScreen(string Id, int Hz, bool Keep)
        {
            PcScreen Screen = Screens().FirstOrDefault(Each => Each.Id == Id);
            DEVMODE Mode = DEVMODE.New();

            if (Screen == null || !EnumDisplaySettingsW(Screen.Output, ENUM_CURRENT_SETTINGS, ref Mode)) return false;

            Mode.dmDisplayFrequency = Hz;
            Mode.dmFields = DM_BITSPERPEL | DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY;

            if (ChangeDisplaySettingsExW(Screen.Output, ref Mode, IntPtr.Zero, CDS_TEST, IntPtr.Zero) != 0) return false;

            return ChangeDisplaySettingsExW(Screen.Output, ref Mode, IntPtr.Zero, Keep ? CDS_UPDATEREGISTRY : 0, IntPtr.Zero) == 0;
        }

        #endregion

        #region Native

        [StructLayout(LayoutKind.Sequential)]
        private struct PERFORMANCE_INFORMATION
        {
            public int Size;
            public UIntPtr CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache, KernelTotal, KernelPaged, KernelNonpaged, PageSize;
            public int HandleCount, ProcessCount, ThreadCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DISPLAY_DEVICE
        {
            public int cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
            public int StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;

            public static DISPLAY_DEVICE New() => new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
            public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
            public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency, dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;

            public static DEVMODE New() => new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
        }

        private const int DISPLAY_DEVICE_ATTACHED_TO_DESKTOP = 1, DISPLAY_DEVICE_PRIMARY_DEVICE = 4, DISPLAY_DEVICE_MIRRORING_DRIVER = 8, ENUM_CURRENT_SETTINGS = -1, DM_INTERLACED = 2;
        private const int DM_BITSPERPEL = 0x40000, DM_PELSWIDTH = 0x80000, DM_PELSHEIGHT = 0x100000, DM_DISPLAYFREQUENCY = 0x400000, CDS_UPDATEREGISTRY = 1, CDS_TEST = 2;

        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool K32GetPerformanceInfo(out PERFORMANCE_INFORMATION Info, int Size);
        [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS Status);
        [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr Memory);
        [DllImport("powrprof.dll")] private static extern uint PowerGetActiveScheme(IntPtr Root, out IntPtr Scheme);
        [DllImport("powrprof.dll")] private static extern uint PowerSetActiveScheme(IntPtr Root, ref Guid Scheme);
        [DllImport("powrprof.dll")] private static extern uint PowerGetActualOverlayScheme(out Guid Scheme);
        [DllImport("powrprof.dll")] private static extern uint PowerSetActiveOverlayScheme(Guid Scheme);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplayDevicesW(string Device, uint Index, ref DISPLAY_DEVICE Found, uint Flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettingsW(string Device, int Index, ref DEVMODE Mode);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int ChangeDisplaySettingsExW(string Device, ref DEVMODE Mode, IntPtr Window, int Flags, IntPtr Parameter);

        #endregion
    }
}
