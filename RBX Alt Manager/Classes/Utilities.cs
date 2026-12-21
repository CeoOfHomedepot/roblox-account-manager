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
            MissingMemberHandling = MissingMemberHandling.Error
        };
        result = JsonConvert.DeserializeObject<T>(@this, settings);
        return success;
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

    private static string ReadCommandLine(int ProcessId)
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

    private static string GetCommandLineWmi(Process process)
    {
        using ManagementObjectSearcher searcher = new ManagementObjectSearcher("SELECT CommandLine FROM Win32_Process WHERE ProcessId = " + process.Id);
        using ManagementObjectCollection objects = searcher.Get();
        return objects.Cast<ManagementBaseObject>().SingleOrDefault()?["CommandLine"]?.ToString();
    }

    public static async Task<string> GetRandomJobId(long PlaceId, bool ChooseLowestServer = false)
    {
        Random RNG = new Random();
        List<string> ValidServers = new List<string>();
        int StopAt = Math.Max(AccountManager.General.Get<int>("ShufflePageCount"), 1);
        int PageCount = 0;

        async Task GetServers(string Cursor = "")
        {
            if (PageCount >= StopAt) return;

            PageCount++;

            RestRequest request = new RestRequest("v1/games/" + PlaceId + "/servers/public?sortOrder=Asc&limit=100" + (string.IsNullOrEmpty(Cursor) ? "" : "&cursor=" + Cursor), Method.Get);
            var response = await ServerList.GamesClient?.ExecuteAsync(request);

            if (response == null || !response.IsSuccessful) return;

            JObject Servers = JObject.Parse(response.Content);

            if (!Servers.ContainsKey("data")) return;

            Cursor = Servers["nextPageCursor"]?.Value<string>() ?? string.Empty;

            foreach (JToken a in Servers["data"])
                if (a["playing"]?.Value<int>() != a["maxPlayers"]?.Value<int>() && a["playing"]?.Value<int>() > 0 && a["maxPlayers"]?.Value<int>() > 1)
                    ValidServers.Add(a["id"].Value<string>());

            if (!string.IsNullOrEmpty(Cursor) && !ChooseLowestServer)
                await GetServers(Cursor);
        }

        await GetServers();

        if (ValidServers.Count == 0) return string.Empty;

        return ValidServers[ChooseLowestServer ? 0 : RNG.Next(ValidServers.Count)];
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
