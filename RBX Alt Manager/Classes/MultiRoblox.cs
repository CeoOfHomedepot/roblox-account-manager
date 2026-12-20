using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Lets more than one Roblox client run at once. Every Roblox client checks a named kernel object to see whether
    /// another client is already open, and closes itself if one is. Clients have used "ROBLOX_singletonMutex" and
    /// "ROBLOX_singletonEvent" (an event). The account manager takes both names first, as mutexes, so a
    /// new client cannot create its own object and carries on.
    ///
    /// If a client is already open when this runs, that client owns the name. Its handle to the object is closed
    /// (the client does not use it again after start-up) so the account manager can take the name.
    ///
    /// Mutexes belong to the thread that took them, so all the work runs on one thread of its own that lives as
    /// long as the app. Launches call <see cref="Ensure"/>, so a failed attempt is tried again at the next launch.
    /// </summary>
    public static class MultiRoblox
    {
        private const string EventName = "ROBLOX_singletonEvent";   // checked by some Roblox versions
        private const string MutexName = "ROBLOX_singletonMutex";   // checked by the client open on the dev PC in Dec 2026

        private static readonly BlockingCollection<Action> Work = new BlockingCollection<Action>();
        private static readonly Dictionary<string, Mutex> Held = new Dictionary<string, Mutex>(); // only touched on the worker thread
        private static readonly object StartLock = new object();
        private static Thread Worker;

        internal static string ClientProcessName = "RobloxPlayerBeta"; // the tests point this at a stand-in process

        /// <summary>True while the account manager holds both names.</summary>
        public static bool Active { get; private set; }

        /// <summary>Takes the names if Multi Roblox is on, or lets them go if it is off. Returns false if it is on but did not work.</summary>
        public static bool Update(bool Enabled) => Run(() => Enabled ? Take(true) : Release());

        /// <summary>
        /// Called before each launch (off the UI thread): takes the names again if an earlier attempt failed. Quick when
        /// they are already held. The setting is read on the worker thread, so a launch cannot take the names back just
        /// after Multi Roblox was turned off.
        /// </summary>
        public static bool Ensure()
        {
            if (Active || !AccountManager.General.Get<bool>("EnableMultiRbx")) return true;

            return Run(() => !AccountManager.General.Get<bool>("EnableMultiRbx") || Active || Take(false));
        }

        private static bool Run(Func<bool> Job)
        {
            lock (StartLock)
                if (Worker == null)
                {
                    Worker = new Thread(() => { foreach (Action Item in Work.GetConsumingEnumerable()) Item(); }) { IsBackground = true, Name = "Multi Roblox" };
                    Worker.Start();
                }

            if (Thread.CurrentThread == Worker) return Job();

            TaskCompletionSource<bool> Done = new TaskCompletionSource<bool>();

            Work.Add(() =>
            {
                try { Done.SetResult(Job()); }
                catch (Exception Ex) { Program.Logger.Error($"Multi Roblox failed: {Ex}"); Done.SetResult(false); }
            });

            if (Done.Task.Wait(TimeSpan.FromSeconds(15))) return Done.Task.Result;

            Program.Logger.Warn("Multi Roblox: still working after 15 seconds.");

            return Active; // the job goes on: report how things stand now
        }

        /// <summary>Roblox process ids seen at the last failed attempt: the handle scan is not repeated until they change.</summary>
        private static string FailedWith;

        private static bool Take(bool Always)
        {
            string Clients = ClientIds();

            if (!Always && Clients == FailedWith) return false; // same clients as last time, so the same result


            // Which name a client checks has changed between Roblox versions, so both are needed.
            bool Ok = true;

            foreach (string Name in new[] { MutexName, EventName })
                if (!TakeName(Name))
                {
                    Program.Logger.Warn($"Multi Roblox: could not take {Name}; it is held by an open Roblox client.");
                    Ok = false;
                }

            Active = Ok;
            FailedWith = Ok ? null : Clients;

            return Ok;
        }

        private static string ClientIds()
        {
            Process[] Clients = Process.GetProcessesByName(ClientProcessName);

            try { return string.Join(",", Clients.Select(P => P.Id).OrderBy(Id => Id)); }
            finally { foreach (Process P in Clients) P.Dispose(); }
        }

        private static bool Release()
        {
            foreach (Mutex M in Held.Values)
            {
                try { M.ReleaseMutex(); } catch { }
                M.Dispose();
            }

            Held.Clear();
            Active = false;

            return true;
        }

        private static bool TakeName(string Name)
        {
            if (Held.ContainsKey(Name)) return true;

            if (TryOpen(Name, out Mutex M)) { Held[Name] = M; return true; }

            // A Roblox client that is already open owns the name: close its handle and try again. (If another
            // program, such as a second multi-instance tool, also holds it open, this cannot help.)
            int Closed = CloseRobloxHandles(Name);

            if (Closed > 0)
                Program.Logger.Info($"Multi Roblox: closed {Closed} handle(s) to {Name} in open Roblox clients.");

            if (TryOpen(Name, out M)) { Held[Name] = M; return true; }

            return false;
        }

        /// <summary>Creates or opens the mutex and owns it. Fails if the name is another kind of object (a Roblox event) or someone else owns it.</summary>
        private static bool TryOpen(string Name, out Mutex Result)
        {
            Result = null;
            Mutex M;

            try { M = new Mutex(true, Name, out bool CreatedNew); if (CreatedNew) { Result = M; return true; } }
            catch (WaitHandleCannotBeOpenedException) { return false; } // the name is an event, held by an open Roblox client
            catch (UnauthorizedAccessException) { return false; }
            catch (Exception Ex) { Program.Logger.Error($"Multi Roblox: could not create {Name}: {Ex.Message}"); return false; }

            // The mutex already existed, for example still held open by Roblox clients after the account manager restarted.
            bool Owned;

            try { Owned = M.WaitOne(TimeSpan.Zero); }
            catch (AbandonedMutexException) { Owned = true; } // the last owner (an older account manager) quit without letting go: it is ours now

            if (!Owned) { M.Dispose(); return false; }

            Result = M;

            return true;
        }

        #region Closing Roblox's handle

        private const int SystemExtendedHandleInformation = 64;
        private const int ObjectNameInformation = 1;
        private const int ObjectTypeInformation = 2;
        private const uint STATUS_INFO_LENGTH_MISMATCH = 0xC0000004;
        private const uint PROCESS_DUP_HANDLE = 0x0040;
        private const uint DUPLICATE_CLOSE_SOURCE = 0x1;
        private const uint DUPLICATE_SAME_ACCESS = 0x2;

        [StructLayout(LayoutKind.Sequential)]
        private struct HandleEntry // SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX
        {
            public IntPtr Object;
            public IntPtr UniqueProcessId;
            public IntPtr HandleValue;
            public uint GrantedAccess;
            public ushort CreatorBackTraceIndex;
            public ushort ObjectTypeIndex;
            public uint HandleAttributes;
            public uint Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct UnicodeString
        {
            public ushort Length;
            public ushort MaximumLength;
            public IntPtr Buffer;
        }

        [DllImport("ntdll.dll")]
        private static extern uint NtQuerySystemInformation(int InfoClass, IntPtr Info, int Size, out int ReturnLength);

        [DllImport("ntdll.dll")]
        private static extern uint NtQueryObject(IntPtr Handle, int InfoClass, IntPtr Info, int Size, out int ReturnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint Access, bool Inherit, int ProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DuplicateHandle(IntPtr SourceProcess, IntPtr SourceHandle, IntPtr TargetProcess, out IntPtr TargetHandle, uint Access, bool Inherit, uint Options);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr Handle);

        /// <summary>Closes every handle to the named Event or Mutant that open RobloxPlayerBeta processes hold. Returns how many were closed.</summary>
        private static int CloseRobloxHandles(string Name)
        {
            Process[] Clients = Process.GetProcessesByName(ClientProcessName);

            try
            {
                if (Clients.Length == 0) return 0;

                HashSet<long> Ids = new HashSet<long>(Clients.Select(P => (long)P.Id));
                int Closed = 0;
                Dictionary<long, IntPtr> Opened = new Dictionary<long, IntPtr>();

                try
                {
                    foreach (HandleEntry Entry in GetHandles())
                    {
                        long Pid = Entry.UniqueProcessId.ToInt64();

                        if (!Ids.Contains(Pid)) continue;

                        if (!Opened.TryGetValue(Pid, out IntPtr Owner))
                        {
                            Owner = OpenProcess(PROCESS_DUP_HANDLE, false, (int)Pid);
                            Opened[Pid] = Owner; // IntPtr.Zero is remembered too, so a refused process is not asked again for every handle

                            if (Owner == IntPtr.Zero) Program.Logger.Warn($"Multi Roblox: could not open Roblox process {Pid} (error {Marshal.GetLastWin32Error()}).");
                        }

                        if (Owner == IntPtr.Zero) continue;

                        if (!DuplicateHandle(Owner, Entry.HandleValue, GetCurrentProcess(), out IntPtr Copy, 0, false, DUPLICATE_SAME_ACCESS)) continue;

                        bool Match;

                        try
                        {
                            // Only events and mutexes are named: asking for the name of some other handles (pipes) can hang.
                            string Type = QueryString(Copy, ObjectTypeInformation);
                            Match = (Type == "Event" || Type == "Mutant") && (QueryString(Copy, ObjectNameInformation)?.EndsWith("\\" + Name, StringComparison.Ordinal) ?? false);
                        }
                        finally { CloseHandle(Copy); }

                        if (Match && DuplicateHandle(Owner, Entry.HandleValue, IntPtr.Zero, out _, 0, false, DUPLICATE_CLOSE_SOURCE))
                            Closed++;
                    }
                }
                finally
                {
                    foreach (IntPtr Owner in Opened.Values)
                        if (Owner != IntPtr.Zero) CloseHandle(Owner);
                }

                return Closed;
            }
            catch (Exception Ex)
            {
                Program.Logger.Error($"Multi Roblox: could not close Roblox's handle to {Name}: {Ex}");
                return 0;
            }
            finally
            {
                foreach (Process P in Clients) P.Dispose();
            }
        }

        private static List<HandleEntry> GetHandles()
        {
            int Size = 1 << 20;

            for (int Attempt = 0; Attempt < 8; Attempt++)
            {
                IntPtr Buffer = Marshal.AllocHGlobal(Size);

                try
                {
                    uint Status = NtQuerySystemInformation(SystemExtendedHandleInformation, Buffer, Size, out int Needed);

                    if (Status == STATUS_INFO_LENGTH_MISMATCH)
                    {
                        Size = Math.Max(Size * 2, Needed + (1 << 16));
                        continue;
                    }

                    if (Status != 0) throw new InvalidOperationException($"NtQuerySystemInformation failed: 0x{Status:X8}");

                    long Count = Marshal.ReadIntPtr(Buffer).ToInt64();
                    int EntrySize = Marshal.SizeOf<HandleEntry>();
                    int Offset = IntPtr.Size * 2; // NumberOfHandles, Reserved
                    List<HandleEntry> Result = new List<HandleEntry>((int)Math.Min(Count, 1 << 20));

                    for (long i = 0; i < Count && Offset + (i + 1) * EntrySize <= Size; i++)
                        Result.Add(Marshal.PtrToStructure<HandleEntry>(Buffer + (int)(Offset + i * EntrySize)));

                    return Result;
                }
                finally { Marshal.FreeHGlobal(Buffer); }
            }

            throw new InvalidOperationException("The handle list kept growing.");
        }

        /// <summary>Reads the UNICODE_STRING at the start of an object's name or type information.</summary>
        private static string QueryString(IntPtr Handle, int InfoClass)
        {
            int Size = 1024;

            for (int Attempt = 0; Attempt < 3; Attempt++)
            {
                IntPtr Buffer = Marshal.AllocHGlobal(Size);

                try
                {
                    uint Status = NtQueryObject(Handle, InfoClass, Buffer, Size, out int Needed);

                    if (Status == STATUS_INFO_LENGTH_MISMATCH || Status == 0x80000005 /* BUFFER_OVERFLOW */ || Status == 0xC0000023 /* BUFFER_TOO_SMALL */)
                    {
                        if (Needed <= Size) return null;
                        Size = Needed;
                        continue;
                    }

                    if (Status != 0) return null;

                    UnicodeString Text = Marshal.PtrToStructure<UnicodeString>(Buffer);

                    return Text.Buffer == IntPtr.Zero || Text.Length == 0 ? string.Empty : Marshal.PtrToStringUni(Text.Buffer, Text.Length / 2);
                }
                finally { Marshal.FreeHGlobal(Buffer); }
            }

            return null;
        }

        #endregion
    }
}
