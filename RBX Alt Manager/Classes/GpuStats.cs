using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// How busy the graphics card is and how much of its memory each program holds: the same Windows counters Task Manager shows.
    /// Opened only while something needs it. One user at a time, not for several threads.
    /// </summary>
    internal sealed class GpuStats : IDisposable
    {
        private IntPtr Query, Engines, Memory;

        /// <summary>Percent the busiest card's 3D engine was in use since the last look.</summary>
        public double Busy { get; private set; }
        /// <summary>The same, by process.</summary>
        public Dictionary<int, double> BusyBy { get; } = new Dictionary<int, double>();
        /// <summary>The card's own memory in MB, by process.</summary>
        public Dictionary<int, double> MemoryBy { get; } = new Dictionary<int, double>();
        public double MemoryUsed { get; private set; }

        public static GpuStats Open()
        {
            GpuStats New = new GpuStats();

            try
            {
                if (PdhOpenQueryW(null, IntPtr.Zero, out New.Query) == 0
                    && PdhAddEnglishCounterW(New.Query, @"\GPU Engine(*engtype_3D)\Utilization Percentage", IntPtr.Zero, out New.Engines) == 0
                    && PdhAddEnglishCounterW(New.Query, @"\GPU Process Memory(*)\Dedicated Usage", IntPtr.Zero, out New.Memory) == 0)
                {
                    PdhCollectQueryData(New.Query); // use over time needs two looks

                    return New;
                }
            }
            catch (Exception x) when (x is DllNotFoundException || x is EntryPointNotFoundException) { }

            New.Dispose();

            return null; // an old Windows, or a driver without these counters
        }

        /// <summary>Looks again. False when Windows had nothing to say this time.</summary>
        public bool Look()
        {
            if (Query == IntPtr.Zero || PdhCollectQueryData(Query) != 0) return false;

            BusyBy.Clear();
            MemoryBy.Clear();

            Dictionary<string, double> Cards = new Dictionary<string, double>();

            // pid_1234_luid_0x00000000_0x0000C85A_phys_0_eng_0_engtype_3D
            foreach ((string Name, double Value) in Read(Engines))
            {
                int Pid = PidOf(Name), Card = Name.IndexOf("luid_", StringComparison.Ordinal);

                BusyBy[Pid] = BusyBy.GetValueOrDefault(Pid) + Value;
                if (Card >= 0) { string Key = Name.Substring(Card); Cards[Key] = Cards.GetValueOrDefault(Key) + Value; }
            }

            foreach ((string Name, double Value) in Read(Memory))
                MemoryBy[PidOf(Name)] = MemoryBy.GetValueOrDefault(PidOf(Name)) + Value / 1024 / 1024;

            Busy = Cards.Count == 0 ? 0 : Math.Min(100, Cards.Values.Max());
            MemoryUsed = MemoryBy.Values.Sum();

            return true;
        }

        private static int PidOf(string Name)
        {
            string[] Parts = Name.Split('_', 3);

            return Parts.Length > 1 && int.TryParse(Parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int Pid) ? Pid : 0;
        }

        private static List<(string, double)> Read(IntPtr Counter)
        {
            List<(string, double)> Found = new List<(string, double)>();
            int Size = 0;

            if (PdhGetFormattedCounterArrayW(Counter, PDH_FMT_DOUBLE_NOCAP, ref Size, out _, IntPtr.Zero) != PDH_MORE_DATA || Size <= 0) return Found;

            IntPtr Buffer = Marshal.AllocHGlobal(Size);

            try
            {
                if (PdhGetFormattedCounterArrayW(Counter, PDH_FMT_DOUBLE_NOCAP, ref Size, out int Count, Buffer) != 0) return Found;

                for (int At = 0; At < Count; At++)
                {
                    ITEM Item = Marshal.PtrToStructure<ITEM>(Buffer + At * Marshal.SizeOf<ITEM>());

                    if (Item.Status <= 1 && Item.Value > 0) Found.Add((Marshal.PtrToStringUni(Item.Name) ?? string.Empty, Item.Value)); // 0 and 1: valid
                }
            }
            finally { Marshal.FreeHGlobal(Buffer); }

            return Found;
        }

        public void Dispose()
        {
            if (Query != IntPtr.Zero) PdhCloseQuery(Query);

            Query = IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct ITEM { [FieldOffset(0)] public IntPtr Name; [FieldOffset(8)] public uint Status; [FieldOffset(16)] public double Value; }

        private const uint PDH_FMT_DOUBLE_NOCAP = 0x200 | 0x8000, PDH_MORE_DATA = 0x800007D2;

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQueryW(string Source, IntPtr User, out IntPtr Query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounterW(IntPtr Query, string Path, IntPtr User, out IntPtr Counter);
        [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr Query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhGetFormattedCounterArrayW(IntPtr Counter, uint Format, ref int Size, out int Count, IntPtr Buffer);
        [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr Query);
    }

    /// <summary>How busy the whole processor was between two looks.</summary>
    internal sealed class CpuLoad
    {
        private long Idle, Total;

        public CpuLoad() => Look();

        public double Look()
        {
            if (!GetSystemTimes(out long NowIdle, out long Kernel, out long User)) return 0;

            long NowTotal = Kernel + User; // the kernel's time has the idle time in it
            double Busy = NowTotal > Total ? 100.0 * (1 - (double)(NowIdle - Idle) / (NowTotal - Total)) : 0;

            Idle = NowIdle;
            Total = NowTotal;

            return Math.Clamp(Busy, 0, 100);
        }

        [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out long Idle, out long Kernel, out long User);
    }
}
