using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// One-click install. The downloaded exe, opened from Downloads, the Desktop or a zip, copies itself into its own folder
    /// (%LOCALAPPDATA%\Programs\Roblox Account Manager, no administrator rights needed), adds Start Menu and Desktop
    /// shortcuts and an entry in Windows' list of installed apps, and opens from there. Nothing is asked.
    /// A copy that already has accounts or settings next to it is in use where it is, and stays there.
    /// </summary>
    public static class SelfInstall
    {
        /// <summary>What Windows' "Uninstall" button starts the installed exe with.</summary>
        public const string UninstallFlag = "-uninstall";

        private const string AppName = "Roblox Account Manager"; // file and folder names: kept so updates and old installs keep working
        private const string DisplayName = "Flam's Account Manager"; // what shortcuts and Windows' installed apps list show
        private const string ExeName = AppName + ".exe";
        private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\RobloxAccountManager";

        private static readonly string[] DataFiles = { "AccountData.json", "RAMSettings.ini" };

        public static string InstallFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", AppName);

        private static string StartMenuShortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), DisplayName + ".lnk");

        private static string DesktopShortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), DisplayName + ".lnk");

        // Shortcuts made before the rename.
        private static string OldStartMenuShortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName + ".lnk");

        private static string OldDesktopShortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppName + ".lnk");

        /// <summary>
        /// Installs this copy and starts the installed one, if this copy is a fresh download. Runs first thing in Main.
        /// Returns true when this process should exit at once. Anything going wrong means the app just runs where it is.
        /// </summary>
        public static bool InstallAndStart(string[] Arguments)
        {
            try
            {
                string Exe = Environment.ProcessPath;

                // Builds made on a PC (and the updater's own copies, handled before this) never move themselves.
                if (!Updater.IsReleaseBuild || string.IsNullOrEmpty(Exe) || Array.IndexOf(Arguments, UninstallFlag) >= 0) return false;

                string Folder = Path.GetDirectoryName(Exe);

                if (SamePath(Folder, InstallFolder))
                {
                    UpdateVersionEntry(); // after an update, the installed apps list shows the new version
                    return false;
                }

                // Already in use where it is: accounts and settings live next to the exe, so moving it would lose them.
                if (HasData(Folder) || HasData(Environment.CurrentDirectory)) return false;

                // A folder made just for it (nothing else in it) is kept as the user chose, as before.
                if (!IsTemp(Folder) && FolderIsOwn(Folder, Exe)) return false;

                Directory.CreateDirectory(InstallFolder);

                string Target = Path.Combine(InstallFolder, ExeName);

                // Never go back to an older version: downloading an old copy again opens the newer installed one.
                if (!File.Exists(Target) || Updater.VersionOf(Target) <= Updater.CurrentVersion)
                {
                    try { File.Copy(Exe, Target, true); }
                    catch (IOException) when (File.Exists(Target)) { } // the installed copy is open right now: it is started as it is
                }

                // The user already chose to run the download; the installed copy should not ask "are you sure?" every time it opens.
                try { File.Delete(Target + ":Zone.Identifier"); } catch { }

                CreateShortcut(StartMenuShortcut, Target);
                CreateShortcut(DesktopShortcut, Target);
                WriteUninstallEntry(Target);

                ProcessStartInfo Info = new ProcessStartInfo(Target) { UseShellExecute = false, WorkingDirectory = InstallFolder };

                foreach (string Argument in Arguments) Info.ArgumentList.Add(Argument);

                using (Process Started = Process.Start(Info))
                    return Started != null;
            }
            catch (Exception x)
            {
                try { Program.Logger.Error($"Could not install to {InstallFolder}: {x}"); } catch { }

                return false;
            }
        }

        /// <summary>
        /// "-uninstall", from Windows' installed apps list: removes the app, its shortcuts and its entry, and keeps the
        /// accounts and settings in case it is installed again. Needs the app's theme for its dialogs, so Main calls this
        /// once the theme is in. Returns true when this process was started to uninstall, and so should do nothing else.
        /// </summary>
        public static bool Uninstall(string[] Arguments)
        {
            if (Array.IndexOf(Arguments, UninstallFlag) < 0) return false;

            string Exe = Environment.ProcessPath;
            string Folder = Path.GetDirectoryName(Exe);

            if (!MessageBox.Ask($"Your accounts and settings are kept in {Folder}, so they are back if you install it again.", MessageBox.DefaultCaption, $"Remove {DisplayName} from this PC?", "Remove", "Cancel"))
                return true;

            if (IsRunning())
            {
                MessageBox.Show($"{DisplayName} is open. Close it, then try again. If you see no window, right-click its icon next to the clock and choose Exit.", MessageBox.DefaultCaption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return true;
            }

            try { File.Delete(StartMenuShortcut); } catch { }
            try { File.Delete(DesktopShortcut); } catch { }
            try { File.Delete(OldStartMenuShortcut); } catch { }
            try { File.Delete(OldDesktopShortcut); } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
            RemoveStartupEntry(Exe);

            // This exe cannot delete itself while it runs: a hidden command does it a moment after this process ends.
            // The folder only goes if nothing is left in it (rmdir without /s), so accounts and settings are never removed.
            string Files = string.Join(" ", new[] { Exe, Sibling(Exe, ".update.exe"), Sibling(Exe, ".update.exe.part"), Sibling(Exe, ".backup.exe") }.Select(File => $"\"{File}\""));

            try
            {
                Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c ping -n 3 127.0.0.1 >nul & del /f /q {Files} & rmdir \"{Folder}\"")
                    { CreateNoWindow = true, WorkingDirectory = Path.GetTempPath() })?.Dispose();
            }
            catch { }

            return true;
        }

        /// <summary>Stops Windows from starting this exe with every sign-in. An entry of another copy of the app stays.</summary>
        private static void RemoveStartupEntry(string Exe)
        {
            try
            {
                using (RegistryKey Run = Registry.CurrentUser.OpenSubKey(UI.SettingsPage.RunKeyPath, true))
                    if (Run?.GetValue(UI.SettingsPage.RunValueName) is string Entry && string.Equals(UI.SettingsPage.ExeOf(Entry), Exe, StringComparison.OrdinalIgnoreCase))
                        Run.DeleteValue(UI.SettingsPage.RunValueName, false);
            }
            catch (Exception x) { Program.Logger.Error($"Could not remove the start-up entry: {x.Message}"); }
        }

        private static bool IsRunning() => LocalFiles.Succeeds(() =>
        {
            try
            {
                using Mutex Instance = new Mutex(false, Program.InstanceMutexName);

                try { if (!Instance.WaitOne(TimeSpan.Zero, false)) return true; }
                catch (AbandonedMutexException) { } // it was closed by force: nobody has it now

                Instance.ReleaseMutex();

                return false;
            }
            catch (UnauthorizedAccessException) { return true; } // it runs as administrator
        });

        private static bool HasData(string Folder) => DataFiles.Any(Name => File.Exists(Path.Combine(Folder, Name)));

        private static bool IsTemp(string Folder) =>
            LocalFiles.Succeeds(() => Folder.StartsWith(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase));

        /// <summary>True when the folder holds nothing but this exe (and files named after it, such as a downloaded update).</summary>
        private static bool FolderIsOwn(string Folder, string Exe)
        {
            string Own = Path.GetFileNameWithoutExtension(Exe);

            return Directory.EnumerateFileSystemEntries(Folder).All(Entry => Path.GetFileName(Entry).StartsWith(Own, StringComparison.OrdinalIgnoreCase));
        }

        private static bool SamePath(string A, string B) =>
            string.Equals(Path.GetFullPath(A).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(B).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

        private static string Sibling(string Exe, string Ending) => Path.Combine(Path.GetDirectoryName(Exe), Path.GetFileNameWithoutExtension(Exe) + Ending);

        private static string DisplayVersion => Updater.Display(Updater.CurrentVersion);

        private static void WriteUninstallEntry(string Target)
        {
            try
            {
                using (RegistryKey Key = Registry.CurrentUser.CreateSubKey(UninstallKey))
                {
                    Key.SetValue("DisplayName", DisplayName);
                    Key.SetValue("DisplayVersion", DisplayVersion);
                    Key.SetValue("DisplayIcon", Target);
                    Key.SetValue("Publisher", DisplayName);
                    Key.SetValue("InstallLocation", InstallFolder);
                    Key.SetValue("UninstallString", $"\"{Target}\" {UninstallFlag}");
                    Key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    Key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                }
            }
            catch (Exception x) { Program.Logger.Error($"Could not add the installed apps entry: {x.Message}"); }
        }

        private static void UpdateVersionEntry()
        {
            try
            {
                using (RegistryKey Key = Registry.CurrentUser.OpenSubKey(UninstallKey, true))
                    if (Key != null)
                    {
                        if (!string.Equals(Key.GetValue("DisplayVersion") as string, DisplayVersion)) Key.SetValue("DisplayVersion", DisplayVersion);
                        if (!string.Equals(Key.GetValue("DisplayName") as string, DisplayName)) Key.SetValue("DisplayName", DisplayName);
                        if (!string.Equals(Key.GetValue("Publisher") as string, DisplayName)) Key.SetValue("Publisher", DisplayName);
                    }
            }
            catch { }

            // Installs from before the rename: their shortcuts get the new name.
            RenameShortcut(OldStartMenuShortcut, StartMenuShortcut);
            RenameShortcut(OldDesktopShortcut, DesktopShortcut);
        }

        private static void RenameShortcut(string Old, string New)
        {
            try { if (File.Exists(Old) && !File.Exists(New)) File.Move(Old, New); }
            catch { }
        }

        private static void CreateShortcut(string Path, string Target)
        {
            try
            {
                IShellLinkW Link = (IShellLinkW)new ShellLink();

                Link.SetPath(Target);
                Link.SetWorkingDirectory(InstallFolder); // the data files live in the working directory
                Link.SetIconLocation(Target, 0);
                Link.SetDescription(DisplayName);

                ((IPersistFile)Link).Save(Path, true);

                Marshal.ReleaseComObject(Link);
            }
            catch (Exception x) { try { Program.Logger.Error($"Could not create the shortcut {Path}: {x.Message}"); } catch { } }
        }

        [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
        private class ShellLink { }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
        private interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder File, int MaxPath, IntPtr FindData, int Flags);
            void GetIDList(out IntPtr IdList);
            void SetIDList(IntPtr IdList);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder Name, int MaxName);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string Name);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder Dir, int MaxPath);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string Dir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder Args, int MaxPath);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string Args);
            void GetHotkey(out short Hotkey);
            void SetHotkey(short Hotkey);
            void GetShowCmd(out int ShowCmd);
            void SetShowCmd(int ShowCmd);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder IconPath, int MaxIconPath, out int Icon);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string IconPath, int Icon);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string PathRel, int Reserved);
            void Resolve(IntPtr Window, int Flags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string File);
        }
    }
}
