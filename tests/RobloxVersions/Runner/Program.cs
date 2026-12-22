using log4net;
using log4net.Appender;
using log4net.Config;
using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using Microsoft.Win32;

/// <summary>Checks for RobloxVersions. See run-tests.ps1.</summary>
internal static class Runner
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    private static int Passed, Failed;
    private static Assembly App;

    private static int Main(string[] Args)
    {
        string AppDir = Path.GetFullPath(Args[0]);

        HttpClient.DefaultProxy = new WebProxy("http://127.0.0.1:9") { BypassProxyOnLocal = false };

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string File = Path.Combine(AppDir, new AssemblyName(e.Name).Name + ".dll");
            return System.IO.File.Exists(File) ? Assembly.LoadFrom(File) : null;
        };

        return Run();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int Run()
    {
        string Work = Path.Combine(Path.GetTempPath(), "RAMVersionTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Work);
        Environment.CurrentDirectory = Work;

        App = typeof(AccountManager).Assembly;
        BasicConfigurator.Configure(LogManager.GetRepository(App), new MemoryAppender());

        try
        {
            string Classes = @"Software\FAMTest-" + Guid.NewGuid().ToString("N");

            Set("Root", Path.Combine(Work, "Versions"));
            Set("Classes", Classes);

            try { All(Path.Combine(Work, "Versions"), Classes); }
            finally { Registry.CurrentUser.DeleteSubKeyTree(Classes, false); }
        }
        finally { Environment.CurrentDirectory = Path.GetTempPath(); Directory.Delete(Work, true); }

        Console.WriteLine($"{Passed} passed, {Failed} failed");

        return Failed == 0 ? 0 : 1;
    }

    private static void Check(string What, bool Ok)
    {
        if (Ok) Passed++;
        else { Failed++; Console.WriteLine("FAILED: " + What); }
    }

    private static Type V => App.GetType("RBX_Alt_Manager.Classes.RobloxVersions", true);
    private static void Set(string Field, object Value) => V.GetField(Field, Any).SetValue(null, Value);
    private static object Call(string Method, params object[] Args) => V.GetMethod(Method, Any).Invoke(null, Args);
    private static T Of<T>(object From, string Field) => (T)From.GetType().GetField(Field, Any).GetValue(From);
    private static List<object> Listed() => Of<IEnumerable>(Call("Look"), "Versions").Cast<object>().ToList();
    private static string Refused(Action Work) { try { Work(); return null; } catch (TargetInvocationException x) when (x.InnerException is InvalidOperationException) { return x.InnerException.Message; } }

    private const string Old = "version-00000000000000aa", New = "version-00000000000000bb", Studio = "version-00000000000000cc", Linked = "version-00000000000000dd";

    private static void All(string Root, string Classes)
    {
        Check("no Roblox at all", Listed().Count == 0);

        string Make(string Name, string Program) { string Folder = Path.Combine(Root, Name); Directory.CreateDirectory(Path.Combine(Folder, "content")); File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), Path.Combine(Folder, Program)); File.WriteAllBytes(Path.Combine(Folder, "content", "x.bin"), new byte[100000]); return Folder; }
        string Command(string Link) { using RegistryKey Key = Registry.CurrentUser.OpenSubKey($@"{Classes}\{Link}\shell\open\command"); return Key?.GetValue("") as string; }
        void SetCommand(string Link, string Text) { using RegistryKey Key = Registry.CurrentUser.CreateSubKey($@"{Classes}\{Link}\shell\open\command"); Key.SetValue("", Text); }

        string OldFolder = Make(Old, "RobloxPlayerBeta.exe"), NewFolder = Make(New, "RobloxPlayerBeta.exe"), StudioFolder = Make(Studio, "RobloxStudioBeta.exe");
        string Outside = Path.Combine(Path.GetDirectoryName(Root), "outside");
        Directory.CreateDirectory(Outside); File.WriteAllText(Path.Combine(Outside, "keep.txt"), "keep"); File.WriteAllText(Path.Combine(Outside, "RobloxPlayerBeta.exe"), "x");
        void Junction(string At) { using Process Made = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{At}\" \"{Outside}\"") { CreateNoWindow = true, RedirectStandardOutput = true }); Made.WaitForExit(); }
        Junction(Path.Combine(Root, Linked)); Junction(Path.Combine(OldFolder, "inside"));
        Check("the junctions are there", File.Exists(Path.Combine(Root, Linked, "keep.txt")) && File.Exists(Path.Combine(OldFolder, "inside", "keep.txt")));
        SetCommand("roblox-player", $"\"{Path.Combine(NewFolder, "RobloxPlayerBeta.exe")}\" %1");
        SetCommand("roblox", $"\"{Path.Combine(Root, "version-00000000000000ff", "RobloxPlayerBeta.exe")}\" %1");

        List<object> Found = Listed();
        Check("only the player's own folders: " + string.Join(",", Found.Select(Each => Of<string>(Each, "Name"))), Found.Count == 2);
        Check("which one is used", Of<bool>(Found.Single(Each => Of<string>(Each, "Name") == New), "Used") && !Of<bool>(Found.Single(Each => Of<string>(Each, "Name") == Old), "Used"));
        Check("size and version", Found.All(Each => Of<long>(Each, "Size") > 100000 && Of<long>(Each, "Size") < 1000000));

        foreach (string Bad in new[] { null, "", "..", "version-00000000000000aa\\..\\..\\outside", "version-00000000000000ee", Studio, Linked, New })
            Check("does not delete " + (Bad ?? "nothing"), Refused(() => Call("Delete", Bad)) != null);
        Check("all still there", Directory.Exists(NewFolder) && Directory.Exists(StudioFolder) && File.Exists(Path.Combine(Outside, "keep.txt")));

        using (File.Open(Path.Combine(OldFolder, "content", "x.bin"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Check("a version with an open file stays whole", Refused(() => Call("Delete", Old))?.Contains("open") == true && Listed().Count == 2);
        using (Process Open = Process.Start(new ProcessStartInfo(Path.Combine(OldFolder, "RobloxPlayerBeta.exe"), "-n 30 127.0.0.1") { CreateNoWindow = true, RedirectStandardOutput = true, WorkingDirectory = Path.GetTempPath() }))
            try { Check("a version that is running stays whole", Refused(() => Call("Delete", Old))?.Contains("open") == true && Listed().Count == 2); }
            finally { Open.Kill(); Open.WaitForExit(); }

        Call("Use", Old);
        Check("another version is used, by both links", Command("roblox-player") == $"\"{Path.Combine(OldFolder, "RobloxPlayerBeta.exe")}\" %1" && Command("roblox") == Command("roblox-player"));
        Check("the used one can't be deleted now", Refused(() => Call("Delete", Old)) != null);
        Check("nor can a missing one be used", Refused(() => Call("Use", Studio)) != null && Refused(() => Call("Use", Linked)) != null);
        Call("Use", New);

        SetCommand("roblox-player", "\"C:\\x\\Bloxstrap.exe\" -player \"%1\"");
        Check("another launcher keeps its link", Refused(() => Call("Use", Old))?.StartsWith("Bloxstrap") == true && Command("roblox-player").Contains("Bloxstrap") && Of<string>(Call("Look"), "OtherLauncher") == "Bloxstrap");
        SetCommand("roblox-player", $"\"{Path.Combine(NewFolder, "RobloxPlayerBeta.exe")}\" %1");

        // The older kind of link still opens it
        SetCommand("roblox", $"\"{Path.Combine(OldFolder, "RobloxPlayerBeta.exe")}\" %1");
        SetCommand("roblox-player", "\"C:\\x\\Bloxstrap.exe\" -player \"%1\"");
        Check("kept while a link opens it and there is no other version to point it at", Refused(() => Call("Delete", Old)) != null && Directory.Exists(OldFolder));
        SetCommand("roblox-player", $"\"{Path.Combine(OldFolder, "RobloxPlayerLauncher.exe")}\" %1");
        Check("used through Roblox's older launcher counts as used", Refused(() => Call("Delete", Old)) != null && Of<string>(Call("Look"), "OtherLauncher") == null && Of<bool>(Listed().Single(Each => Of<string>(Each, "Name") == Old), "Used"));
        SetCommand("roblox-player", $"\"{Path.Combine(NewFolder, "RobloxPlayerBeta.exe")}\" %1");

        Directory.CreateDirectory(Path.Combine(Root, ".deleting-" + Old)); // a deletion that was cut off before
        new FileInfo(Path.Combine(OldFolder, "content", "x.bin")).IsReadOnly = true;
        Call("Delete", Old);
        Check("deleted, also with a read-only file", !Directory.Exists(OldFolder) && Listed().Count == 1 && Directory.GetDirectories(Root).Length == 4);
        Check("the older link moved to the version in use", Command("roblox") == Command("roblox-player"));
        Check("a link inside it is not followed", File.ReadAllText(Path.Combine(Outside, "keep.txt")) == "keep");

        string Unfinished = Path.Combine(Root, ".install-version-c5aecda2245e4fae-cdf4700a-e575-4c90-82f3-fe474cc587c2"), Cut = Path.Combine(Root, ".deleting-" + Old), Busy = Path.Combine(Root, ".install-version-c5aecda2245e4fae-cdf4700a-e575-4c90-82f3-fe474cc587c3");
        foreach (string Each in new[] { Unfinished, Cut, Busy }) { Directory.CreateDirectory(Each); File.WriteAllText(Path.Combine(Each, "a"), "a"); }
        Directory.SetLastWriteTimeUtc(Unfinished, DateTime.UtcNow.AddDays(-1));
        Check("leftovers, not the one being installed", Of<int>(Call("Look"), "Leftovers") == 2);
        Call("DeleteLeftovers");
        Check("only those are deleted", !Directory.Exists(Unfinished) && !Directory.Exists(Cut) && Directory.Exists(Busy) && Directory.Exists(NewFolder) && Directory.Exists(StudioFolder));

        Check("the newest version is read", (Version)Call("ReadLatest", "{\"version\":\"0.751.0.7511602\",\"clientVersionUpload\":\"version-c1f9d027352b4852\"}") == new Version(0, 751, 0, 7511602));
        Check("a test channel's own number is left out", (Version)Call("ReadLatest", "{\"version\":\"0.751.234.7511602\"}") == new Version(0, 751, 0, 7511602));
        foreach (string Bad in new[] { "", "[]", "{}", "<html>", "{\"version\":{}}", "{\"version\":\"x\"}" }) Check("a strange answer: " + Bad, Call("ReadLatest", Bad) == null);

        // What launches do is only read here
        Directory.Delete(Path.Combine(Root, Linked)); // the junction itself
    }
}
