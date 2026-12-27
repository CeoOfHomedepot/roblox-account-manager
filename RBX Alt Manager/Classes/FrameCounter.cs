using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// How many frames a Roblox has drawn, from the counters Windows' graphics system keeps for every program (Task Manager's GPU column reads
    /// the same system's). Only read, without administrator rights, and nothing inside Roblox is looked at.
    ///
    /// Windows has no counter of frames as such. But a game tells its graphics card once a frame that the frame is complete, and that is counted.
    /// Measured on real Roblox with an NVIDIA card, 4 to 129 FPS: mostly within 10% of the frames shown. Other cards were not measured, so
    /// <see cref="FrameThrottle"/> also bounds what a wrong count can do, and goes by time alone where nothing can be counted.
    /// </summary>
    internal sealed class FrameCounter : IDisposable
    {
        /// <summary>Not known: go by time.</summary>
        public const int Unknown = -1;

        private const int FirstLook = 10, LaterLooks = 50; // runs. It keeps looking: while a game loads, another engine can be the busiest
        private const int MostPerRun = 3; // more frames than this don't fit in a run, so it counts something else
        private const int QuietRuns = 40; // this long without a frame, it is minimized or loading rather than slow

        private readonly Func<ulong[]> Cards;
        private readonly Func<ulong, uint, uint[], bool> Read; // card, engine, room for the counters
        private readonly IDisposable Owned;
        private readonly uint[] Values = new uint[Counters.Length];

        private Dictionary<(ulong Card, uint Node), uint[]> Before; // at the start of this look
        private int Runs, Needed = FirstLook, Quiet;
        private (ulong Card, uint Node)? Chosen;
        private int Counter; // of the chosen engine
        private uint Last;

        public FrameCounter(Func<ulong[]> Cards, Func<ulong, uint, uint[], bool> Read, IDisposable Owned)
        {
            this.Cards = Cards;
            this.Read = Read;
            this.Owned = Owned;
        }

        /// <summary>The frames drawn since the last call, or <see cref="Unknown"/>. Call it once a run.</summary>
        /// <param name="Freed">It also ran at full speed since the last call, so this says nothing about a run.</param>
        public int Drawn(bool Freed)
        {
            int Frames = Unknown;

            if (Chosen is (ulong Card, uint Node))
            {
                if (Read(Card, Node, Values))
                {
                    Frames = (int)Math.Min(Values[Counter] - Last, MostPerRun); // it wraps around
                    Last = Values[Counter];
                    Quiet = Frames > 0 || Freed ? 0 : Quiet + 1;
                }
                else Chosen = null;
            }

            if (Freed) Before = null;
            else Look();

            return Freed || Quiet > QuietRuns ? Unknown : Frames;
        }

        /// <summary>Finds the engine it draws with, by what was counted over some runs.</summary>
        private void Look()
        {
            if (Before == null) { Before = ReadAll(); Runs = 0; return; }
            if (++Runs < Needed) return;

            Dictionary<(ulong, uint), uint[]> Now = ReadAll();
            (ulong, uint)? Best = null;
            uint[] Counted = null;

            foreach (((ulong, uint) Engine, uint[] After) in Now)
            {
                if (!Before.TryGetValue(Engine, out uint[] Then)) continue;

                uint[] Moved = After.Select((Each, i) => Each - Then[i]).ToArray();

                if (Counted == null || Moved.Max() > Counted.Max()) { Best = Engine; Counted = Moved; }
            }

            // Of that engine, the counter that moved least: some drivers may use the others more than once a frame
            uint Most = Counted?.Max() ?? 0;
            uint Least = Most == 0 ? 0 : Counted.Where(Each => Each >= Most / 3).Min();

            if (Least < Math.Max(3, Runs / 20) || Least > Runs * MostPerRun) Chosen = null;
            else if (Chosen != Best || Counted[Counter] != Least)
            {
                Chosen = Best;
                Counter = Array.IndexOf(Counted, Least);
                Last = Now[Best.Value][Counter];
                Quiet = 0;
            }

            Before = Now;
            Runs = 0;
            Needed = LaterLooks;
        }

        private Dictionary<(ulong, uint), uint[]> ReadAll()
        {
            Dictionary<(ulong, uint), uint[]> Found = new Dictionary<(ulong, uint), uint[]>();

            foreach (ulong Card in Cards())
                for (uint Node = 0; Node < 32; Node++)
                {
                    uint[] Now = new uint[Counters.Length];

                    if (!Read(Card, Node, Now)) break;

                    Found[(Card, Node)] = Now;
                }

            return Found;
        }

        public void Dispose() => Owned?.Dispose();

        #region Windows

        public static FrameCounter Of(int Pid)
        {
            SafeProcessHandle Handle = OpenProcess(PROCESS_QUERY_INFORMATION, false, Pid);
            byte[] Buffer = new byte[Size];

            return new FrameCounter(() => Handle.IsInvalid ? Array.Empty<ulong>() : AllCards, (Card, Node, Into) => Query(Handle, Buffer, Card, Node, Into), Handle);
        }

        private static volatile ulong[] AllCards = Array.Empty<ulong>();
        private static long ListedAt = long.MinValue;

        /// <summary>Lists the graphics cards, at most once a minute. Apart from the rest, as it can take a while: never call it holding a lock.</summary>
        public static void ListCards()
        {
            long Now = Environment.TickCount64, Before = System.Threading.Interlocked.Read(ref ListedAt);

            if (Before != long.MinValue && Now - Before < 60_000 || System.Threading.Interlocked.CompareExchange(ref ListedAt, Now, Before) != Before) return;

            Adapter[] Cards = new Adapter[16];
            GCHandle Pinned = GCHandle.Alloc(Cards, GCHandleType.Pinned);

            try
            {
                AdapterList List = new AdapterList { Count = (uint)Cards.Length, Adapters = Pinned.AddrOfPinnedObject() };

                if (D3DKMTEnumAdapters2(ref List) < 0) return;

                for (int i = 0; i < List.Count; i++) { uint Card = Cards[i].Handle; D3DKMTCloseAdapter(ref Card); }

                AllCards = Cards.Take((int)List.Count).Select(Each => Each.Id).ToArray();
            }
            catch (EntryPointNotFoundException) { } // the limit goes by time
            finally { Pinned.Free(); }
        }

        // D3DKMT_QUERYSTATISTICS (d3dkmthk.h): what is asked for, the graphics card, the process, room for the answer, then which engine
        private const int Size = 808, CardAt = 4, ProcessAt = 16, AnswerAt = 24, EngineAt = 800;
        private const int OfProcessOnEngine = 6; // D3DKMT_QUERYSTATISTICS_PROCESS_NODE

        // In the answer (D3DKMT_QUERYSTATISTICS_PROCESS_NODE_INFORMATION): packets handed over of the kinds wait, signal and software
        private static readonly int[] Counters = { 27 * 4, 29 * 4, 33 * 4 };

        private static bool Query(SafeProcessHandle Handle, byte[] Buffer, ulong Card, uint Node, uint[] Into)
        {
            Array.Clear(Buffer);
            BitConverter.TryWriteBytes(Buffer.AsSpan(0), OfProcessOnEngine);
            BitConverter.TryWriteBytes(Buffer.AsSpan(CardAt), Card);
            BitConverter.TryWriteBytes(Buffer.AsSpan(ProcessAt), Handle.DangerousGetHandle().ToInt64());
            BitConverter.TryWriteBytes(Buffer.AsSpan(EngineAt), Node);

            if (D3DKMTQueryStatistics(Buffer) < 0) return false;

            for (int i = 0; i < Counters.Length; i++) Into[i] = BitConverter.ToUInt32(Buffer, AnswerAt + Counters[i]);

            return true;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)] private struct Adapter { public uint Handle; public ulong Id; public uint Sources; public int Precise; } // 20 bytes
        [StructLayout(LayoutKind.Sequential)] private struct AdapterList { public uint Count; public IntPtr Adapters; }

        private const uint PROCESS_QUERY_INFORMATION = 0x0400;

        [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint Access, bool Inherit, int ProcessId);
        [DllImport("gdi32.dll")] private static extern int D3DKMTEnumAdapters2(ref AdapterList List);
        [DllImport("gdi32.dll")] private static extern int D3DKMTCloseAdapter(ref uint Adapter);
        [DllImport("gdi32.dll")] private static extern int D3DKMTQueryStatistics([In, Out] byte[] Query);

        #endregion
    }
}
