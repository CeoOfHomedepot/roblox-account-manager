using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using RestSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public static class Utilities
{
    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hWnd, UInt32 Msg, int wParam, int lParam);

    [DllImport("wininet.dll")]
    private extern static bool InternetGetConnectedState(out int Description, int ReservedValue);

    public static bool TryParseJson<T>(this string @this, out T result) // https://stackoverflow.com/a/51428508
    {
        bool success = true;
        var settings = new JsonSerializerSettings
        {
            Error = (sender, args) => { success = false; args.ErrorContext.Handled = true; },
            MissingMemberHandling = MissingMemberHandling.Error,
            CheckAdditionalContent = true // as JsonConvert.DeserializeObject did
        };

        // Read with pooled buffers: every Account Control message passes through here, and each used to get new ones
        using var reader = new JsonTextReader(new System.IO.StringReader(@this)) { ArrayPool = JsonCharPool.Instance };
        result = JsonSerializer.CreateDefault(settings).Deserialize<T>(reader);
        return success;
    }

    /// <summary>Lends Newtonsoft's readers their character buffers from the shared pool instead of new arrays each time.</summary>
    private sealed class JsonCharPool : IArrayPool<char>
    {
        public static readonly JsonCharPool Instance = new JsonCharPool();

        public char[] Rent(int MinimumLength) => System.Buffers.ArrayPool<char>.Shared.Rent(MinimumLength);

        public void Return(char[] Array) => System.Buffers.ArrayPool<char>.Shared.Return(Array);
    }

    public static string MD5(string input)
    {
        MD5 md5 = System.Security.Cryptography.MD5.Create();
        byte[] inputBytes = Encoding.ASCII.GetBytes(input);
        byte[] hashBytes = md5.ComputeHash(inputBytes);

        StringBuilder sb = new StringBuilder();

        for (int i = 0; i < hashBytes.Length; i++)
            sb.Append(hashBytes[i].ToString("X2"));

        return sb.ToString();
    }

    public static double ToRobloxTick(this DateTime Date) => ((Date - Epoch).Ticks / TimeSpan.TicksPerSecond) + ((double)Date.Millisecond / 1000);

    /// <summary>
    /// The command line a process was started with. Read straight from Windows, which takes about a millisecond;
    /// the WMI query this used to be took about 400 ms per process, and a launch asked it once for every open Roblox.
    /// WMI is still used if Windows will not answer directly.
    /// </summary>
    public static string GetCommandLine(this Process process) => ReadCommandLine(process.Id) ?? GetCommandLineWmi(process);

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessCommandLineInformation = 60;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr Handle, int InformationClass, IntPtr Information, int Length, out int ReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint Access, bool InheritHandle, int ProcessId);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr Handle);

    /// <summary>The command line straight from Windows, or null when Windows will not give it (no WMI fallback).</summary>
    internal static string ReadCommandLine(int ProcessId)
    {
        IntPtr Handle = OpenProcess(ProcessQueryLimitedInformation, false, ProcessId);

        if (Handle == IntPtr.Zero) return null;

        try
        {
            int Length = 8192;

            for (int Attempt = 0; Attempt < 3; Attempt++)
            {
                IntPtr Buffer = Marshal.AllocHGlobal(Length);

                try
                {
                    int Status = NtQueryInformationProcess(Handle, ProcessCommandLineInformation, Buffer, Length, out int Needed);

                    if (Status == 0)
                    {
                        // A UNICODE_STRING: its length in bytes, then (after padding) a pointer to the text, which lies inside Buffer.
                        int Bytes = (ushort)Marshal.ReadInt16(Buffer);
                        IntPtr Text = Marshal.ReadIntPtr(Buffer, IntPtr.Size);

                        return Text == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUni(Text, Bytes / 2);
                    }

                    if (Status == StatusInfoLengthMismatch && Needed > Length) { Length = Needed; continue; }

                    return null;
                }
                finally { Marshal.FreeHGlobal(Buffer); }
            }

            return null;
        }
        catch (Exception x) when (x is EntryPointNotFoundException || x is DllNotFoundException) { return null; }
        finally { CloseHandle(Handle); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx
    {
        public uint cb, PageFaultCount;
        public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
    }

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetProcessMemoryInfo(IntPtr Process, out ProcessMemoryCountersEx Counters, uint Size);

    /// <summary>
    /// A process's working set and private (committed) bytes, straight from Windows: the same numbers as
    /// Process.WorkingSet64 and PrivateMemorySize64. Those two, read from a Process that was refreshed, make .NET list
    /// every process on the PC again (about 12 ms each time); this asks about the one process (well under 0.1 ms).
    /// False when Windows will not say.
    /// </summary>
    internal static bool ReadMemory(int ProcessId, out long WorkingSet, out long Private)
    {
        WorkingSet = Private = 0;

        IntPtr Handle = OpenProcess(ProcessQueryLimitedInformation, false, ProcessId);

        if (Handle == IntPtr.Zero) return false;

        try
        {
            if (!GetProcessMemoryInfo(Handle, out ProcessMemoryCountersEx Counters, (uint)Marshal.SizeOf<ProcessMemoryCountersEx>())) return false;

            WorkingSet = (long)Counters.WorkingSetSize.ToUInt64();
            Private = (long)Counters.PrivateUsage.ToUInt64();

            return true;
        }
        catch (Exception x) when (x is EntryPointNotFoundException || x is DllNotFoundException) { return false; }
        finally { CloseHandle(Handle); }
    }

    private const int ProcessBasicInformation = 0;

    /// <summary>
    /// The id of the process that started this one, straight from Windows (about the cost of reading a command line,
    /// where the WMI query used for it took about 350 ms), or null when Windows will not say.
    /// </summary>
    internal static int? ReadParentProcessId(int ProcessId)
    {
        IntPtr Handle = OpenProcess(ProcessQueryLimitedInformation, false, ProcessId);

        if (Handle == IntPtr.Zero) return null;

        try
        {
            // PROCESS_BASIC_INFORMATION is six pointer-sized fields; the parent's id is the last one.
            IntPtr[] Info = new IntPtr[6];
            GCHandle Pinned = GCHandle.Alloc(Info, GCHandleType.Pinned);

            try
            {
                int Size = IntPtr.Size * Info.Length;

                if (NtQueryInformationProcess(Handle, ProcessBasicInformation, Pinned.AddrOfPinnedObject(), Size, out _) != 0) return null;

                return (int)Info[5].ToInt64();
            }
            finally { Pinned.Free(); }
        }
        catch (Exception x) when (x is EntryPointNotFoundException || x is DllNotFoundException) { return null; }
        finally { CloseHandle(Handle); }
    }

    private static string GetCommandLineWmi(Process process)
    {
        using ManagementObjectSearcher searcher = new ManagementObjectSearcher("SELECT CommandLine FROM Win32_Process WHERE ProcessId = " + process.Id);
        using ManagementObjectCollection objects = searcher.Get();
        return objects.Cast<ManagementBaseObject>().SingleOrDefault()?["CommandLine"]?.ToString();
    }

    /// <summary>One shuffle lookup's servers, kept for a minute so a multi-account launch reads the list once instead of once per account.</summary>
    private sealed class ShuffleList
    {
        public DateTime Fetched;
        public List<ServerData> Servers;
        public readonly Dictionary<string, int> Sent = new Dictionary<string, int>(); // accounts this list has already sent to each server
    }

    private static readonly Dictionary<(long, bool, int), ShuffleList> ShuffleLists = new Dictionary<(long, bool, int), ShuffleList>();
    private static readonly TimeSpan ShuffleListAge = TimeSpan.FromSeconds(60);
    private static readonly Random ShuffleRNG = new Random();

    /// <summary>Gives back the place a shuffle counted an account into, when that account's launch stopped before Roblox started.</summary>
    public static void ReturnShuffledServer(long PlaceId, string ServerId)
    {
        if (string.IsNullOrEmpty(ServerId)) return;

        lock (ShuffleLists)
            foreach (KeyValuePair<(long, bool, int), ShuffleList> Entry in ShuffleLists)
                if (Entry.Key.Item1 == PlaceId && Entry.Value.Sent.TryGetValue(ServerId, out int Count))
                {
                    if (Count <= 1) Entry.Value.Sent.Remove(ServerId);
                    else Entry.Value.Sent[ServerId] = Count - 1;
                    return;
                }
    }

    public static async Task<string> GetRandomJobId(long PlaceId, bool ChooseLowestServer = false)
    {
        // Choosing the lowest server only needs the first page, which is sorted emptiest first.
        int StopAt = ChooseLowestServer ? 1 : Math.Max(AccountManager.General.Get<int>("ShufflePageCount"), 1);
        var Key = (PlaceId, ChooseLowestServer, StopAt);
        ShuffleList List;

        lock (ShuffleLists)
            List = ShuffleLists.TryGetValue(Key, out ShuffleList Known) && DateTime.UtcNow - Known.Fetched < ShuffleListAge ? Known : null;

        if (List == null)
        {
            List<ServerData> Found = new List<ServerData>();

            await PublicServers.ForEachPage(new ServerQuery { PlaceId = PlaceId, SortOrder = "Asc", MaxPages = StopAt }, Page =>
            {
                foreach (ServerData Server in Page.data)
                    if (Server.playing != Server.maxPlayers && Server.playing > 0 && Server.maxPlayers > 1)
                        Found.Add(Server);

                return true;
            });

            foreach (ServerData Server in Found) { Server.playerTokens = null; Server.players = null; } // only the id and the counts are used

            List = new ShuffleList { Fetched = DateTime.UtcNow, Servers = Found };

            if (Found.Count > 0)
                lock (ShuffleLists)
                {
                    // Lists past their age are never used again: drop them, so every place ever shuffled is not kept.
                    foreach (var Old in ShuffleLists.Where(Entry => DateTime.UtcNow - Entry.Value.Fetched >= ShuffleListAge).Select(Entry => Entry.Key).ToList()) ShuffleLists.Remove(Old);

                    // Two launches that both missed the cache: the first list stored wins, so neither loses the other's counts.
                    if (ShuffleLists.TryGetValue(Key, out ShuffleList Stored) && DateTime.UtcNow - Stored.Fetched < ShuffleListAge) List = Stored;
                    else ShuffleLists[Key] = List;
                }
        }

        lock (ShuffleLists)
        {
            // Servers counted as full with the accounts this list already sent there are skipped, so a cached list never overfills one.
            List<ServerData> Open = List.Servers.Where(Server => Server.playing + List.Sent.GetValueOrDefault(Server.id) < Server.maxPlayers).ToList();

            if (Open.Count == 0) return string.Empty;

            // As before: the emptiest server Roblox listed (the first), or a random one; the first is only passed over once it is full.
            ServerData Chosen = ChooseLowestServer ? Open[0] : Open[ShuffleRNG.Next(Open.Count)];

            List.Sent[Chosen.id] = List.Sent.GetValueOrDefault(Chosen.id) + 1;

            return Chosen.id;
        }
    }

    public static bool YesNoPrompt(string Caption, string Instruction, string Text, bool CanSave = true, bool SaveIfNo = true)
    {
        string Hash = MD5($"{Caption}.{Instruction}.{Text}");

        if (CanSave && AccountManager.Prompts.Exists(Hash))
            return AccountManager.Prompts.Get<bool>(Hash);

        bool Yes = MessageBox.Show(Text, Caption, Instruction, MessageBoxButtons.YesNo, MessageBoxIcon.Question, CanSave, out bool Remember) == DialogResult.Yes;

        if (CanSave && Remember && (SaveIfNo || Yes))
        {
            AccountManager.Prompts.Set(Hash, Yes ? "true" : "false");
            AccountManager.IniSettings.Save("RAMSettings.ini");
        }

        return Yes;
    }

    /// <summary>
    /// Forgets every "Don't show this again" answer given to <see cref="YesNoPrompt"/> (Settings), so each of those
    /// questions is asked again next time. Returns how many answers were forgotten.
    /// </summary>
    public static int ResetPrompts()
    {
        IniProperty[] Saved = AccountManager.Prompts.Properties;

        foreach (IniProperty Answer in Saved)
            AccountManager.Prompts.RemoveProperty(Answer.Name);

        if (Saved.Length > 0) AccountManager.SaveSettings();

        return Saved.Length;
    }

    /// <summary>
    /// Opens a link, file or folder with whatever Windows has registered for it.
    /// (Modern .NET no longer goes through the shell by default, so a bare Process.Start on a URL throws.)
    /// </summary>
    public static void OpenUrl(string Target)
    {
        try { Process.Start(new ProcessStartInfo(Target) { UseShellExecute = true })?.Dispose(); }
        catch (Exception x) { Program.Logger.Error($"Failed to open {Target}: {x.Message}"); }
    }

    private static readonly DateTime Epoch = new DateTime(1970, 1, 1);

    public static bool IsConnectedToInternet() => InternetGetConnectedState(out int _, 0);

}
