using RBX_Alt_Manager;
using RBX_Alt_Manager.UI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

/// <summary>The app password as a user meets it: the real Settings page, its buttons and the real questions. And the app killed at any moment while passwords change.</summary>
internal static partial class Runner
{
    private const string OnePassword = "first password é", OtherPassword = "second password";

    private static void PasswordScreens(Application Ours, string Pictures)
    {
        Queue<string> Typed = new Queue<string>(); // null presses Cancel
        List<string> Questions = new List<string>();

        DispatcherTimer Typing = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(30) };
        Typing.Tick += (s, e) =>
        {
            foreach (InputDialog Box in Ours.Windows.OfType<InputDialog>().Where(Each => Each.IsVisible).ToList())
            {
                Questions.Add(Part<TextBlock>(Box, "Prompt").Text);
                if (Pictures != null) { Box.UpdateLayout(); Save(Box, Path.Combine(Pictures, $"question-{Questions.Count}.png")); }

                if (Typed.Count == 0 || Typed.Dequeue() is not string Text) { typeof(Button).GetMethod("OnClick", Any).Invoke(Ui.Descendants<Button>(Box).Single(Each => Each.IsCancel), null); continue; }

                Part<PasswordBox>(Box, "Secret").Password = Text;
                Click(Part<Button>(Box, "Accept"));
            }
        };

        AccountManager.AppSettings.Group("Backup").Remove("Key");
        Clean("ABC");

        Shell = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = 0, Width = 1160, Height = 900, ShowInTaskbar = false, ShowActivated = false };
        typeof(MainWindow).GetField("StartedUp", Any).SetValue(Shell, true); // none of the app's start-up work
        Ours.MainWindow = Shell;
        Shell.Show();
        Shell.Navigate(AppPage.Settings);
        Pump(500);

        object Page = typeof(MainWindow).GetProperty("OpenPage", Any).GetValue(Shell);
        Page.GetType().GetMethod("Open", Any).Invoke(Page, new object[] { "General", null });
        Pump(300);

        DockPanel Row() => Ui.Descendants<DockPanel>((DependencyObject)Page).First(Each => Ui.Descendants<TextBlock>(Each).Any(Text => Text.Text == "App password") && Ui.Descendants<Button>(Each).Count() == 2);
        Button Set() => Ui.Descendants<Button>(Row()).First();
        Button Remove() => Ui.Descendants<Button>(Row()).Last();

        void Press(Button Which, params string[] Texts)
        {
            Typed.Clear(); Questions.Clear(); Asked.Clear();
            foreach (string Each in Texts) Typed.Enqueue(Each);
            Click(Which);
            Pump(15000, () => Set().IsEnabled && Typed.Count == 0 && !Ours.Windows.OfType<InputDialog>().Any());
            Pump(150);
        }
        bool Said(string Text) => Asked.Any(Each => Each.Contains(Text));

        Typing.Start();

        try
        {
            Check("to begin with: Set, and no Remove", (string)Set().Content == "Set..." && Remove().Visibility != Visibility.Visible);

            Press(Set(), new string[] { null });
            Check("cancelled at the first question: nothing is set", LockNow == null && !IsLocked(Main_) && Asked.Count == 0);
            Press(Set(), OnePassword, null);
            Check("cancelled at the second: nothing is set", LockNow == null && !IsLocked(Main_));
            Press(Set(), "short", null);
            Check("too short: it is told, and nothing is set", Said("at least 8") && LockNow == null);
            Press(Set(), OnePassword, "another one", null);
            Check("not the same twice: it is told, and nothing is set", Said("not the same") && LockNow == null);

            Press(Set(), OnePassword, OnePassword);
            Check("set: " + string.Join(" | ", Asked), Said("app password is set") && IsLocked(Main_) && IsLocked(Backup_));
            Check("set: the buttons are Change and Remove", (string)Set().Content == "Change..." && Remove().Visibility == Visibility.Visible);

            byte[] Before = File.ReadAllBytes(Main_);
            Press(Set(), "not this one", null);
            Check("change with a wrong password: asked again, nothing changed", Questions.Count == 2 && Questions[1].Contains("not right") && File.ReadAllBytes(Main_).SequenceEqual(Before));
            Press(Remove(), "not this one", "nor this", null);
            Check("remove with wrong passwords: still locked", Questions.Count == 3 && IsLocked(Main_));

            // The question of the next start, as the app shows it
            Typed.Clear(); Questions.Clear(); Asked.Clear();
            foreach (string Each in new[] { "wrong wrong", OnePassword }) Typed.Enqueue(Each);
            Check("the next start asks, says when it is wrong, and opens", Restart() && Order == "ABC" && Questions.Count == 2 && Questions[1].StartsWith("That password is not right"));
            Typed.Clear(); Questions.Clear();
            Check("the next start, cancelled: the app would close, the file is as it was", !Restart() && IsLocked(Main_) && Questions.Count == 1);
            Typed.Enqueue(OnePassword); Restart();

            Press(Set(), OnePassword, OtherPassword, OtherPassword);
            Check("changed: " + string.Join(" | ", Asked), Said("app password is changed") && IsLocked(Main_));
            Typed.Clear(); Typed.Enqueue(OnePassword); Typed.Enqueue(OtherPassword); Questions.Clear();
            Check("changed: only the new one opens it", Restart() && Order == "ABC" && Questions.Count == 2);

            Press(Remove(), OtherPassword);
            Check("removed: " + string.Join(" | ", Asked), Said("is removed") && !IsLocked(Main_) && !IsLocked(Backup_));
            Check("removed: Set again, and no Remove", (string)Set().Content == "Set..." && Remove().Visibility != Visibility.Visible);
            Questions.Clear();
            Check("removed: the next start asks nothing", Restart() && Order == "ABC" && Questions.Count == 0);

            foreach (string Odd in new[] { "  blanks around  ", "пароль и ключ", "密码很长不好猜吧", "🔑🎮🚀🌙🔥🍕", string.Concat(Enumerable.Range(0, 1500).Select(i => (char)('a' + i * 7 % 26))), "\ud83d alone half", "tab\tand\"quotes\\" })
            {
                Press(Set(), Odd, Odd);
                Typed.Clear(); Typed.Enqueue(Odd); Questions.Clear();
                bool Opens = LockNow != null && Restart() && Order == "ABC" && Questions.Count == 1;
                Check($"an unusual password works or is refused before anything is locked: {Uri.EscapeDataString(Odd.Length > 20 ? "long" : Odd.Replace('\ud83d', '?'))} ({(Opens ? "works" : string.Join(" | ", Asked))})", Opens || LockNow == null && !IsLocked(Main_));
                if (LockNow != null) Press(Remove(), Odd);
            }
        }
        finally { Typing.Stop(); LockNow = null; }
    }

    /// <summary>The program that is killed: it sets, changes and removes the app password without end, with saves in between.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int PasswordSaver(string Folder)
    {
        Environment.CurrentDirectory = Folder;
        AccountManager.LoadSettings();
        Listed = Enumerable.Range(1, 200).Select(i => Make("P" + i, i)).ToList();
        AccountManager.AppSettings.Group("Backup").Set("Key", Convert.ToHexString(RandomNumberGenerator.GetBytes(60)));
        SaveNow();

        object[] Secrets = { Call(LockType, "Make", OnePassword), Call(LockType, "Make", OtherPassword), null };

        for (int i = 0; ; i++)
        {
            Call(typeof(AccountManager), "ChangeLock", Secrets[i % 3], null);
            Listed[^1].Alias = "round " + i;
            SaveNow();
            if (i == 3) File.WriteAllText("started", "");
        }
    }

    private static void PasswordKills(string Self, string AppDir, int Rounds)
    {
        Random Dice = new Random();
        int Lost = 0, Open = 0, WasLocked = 0, Short = 0, Odd = 0;
        Queue<string> Typed = new Queue<string>();
        object Before = LockType.GetField("Prompt", Any).GetValue(null);

        LockType.GetField("Prompt", Any).SetValue(null, (Func<string, string>)(_ => Typed.Count > 0 ? Typed.Dequeue() : null));

        try
        {
            for (int i = 0; i < Rounds; i++)
            {
                foreach (string Each in Directory.GetFiles(".", "AccountData*")) File.Delete(Each);
                File.Delete("started");

                ProcessStartInfo Info = new ProcessStartInfo(Self) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                foreach (string Each in new[] { AppDir, "-password-saver", Environment.CurrentDirectory }) Info.ArgumentList.Add(Each);

                using Process Child = Process.Start(Info);
                bool Started = SpinWait.SpinUntil(() => File.Exists("started") || Child.HasExited, 20000) && !Child.HasExited;

                Thread.Sleep(Dice.Next(80));
                SpinWait.SpinUntil(() => false, TimeSpan.FromMicroseconds(Dice.Next(1000)));
                Child.Kill();
                Child.WaitForExit();

                if (!Started) { Lost++; Console.WriteLine("The saver did not start: " + Child.StandardOutput.ReadToEnd()); continue; }

                AccountManager.LoadSettings();
                Typed.Clear(); Typed.Enqueue(OnePassword); Typed.Enqueue(OtherPassword);
                bool Locked = IsLocked(Main_);
                if (Locked) WasLocked++;

                // A removal that was cut short asks which file to use: both answers must have every account
                bool CutShort = !Locked && IsLocked(Backup_);
                Asked.Clear(); SayNo = CutShort && Dice.Next(2) == 0;
                bool Kept = SayNo, Up = File.Exists(Main_) && Restart();
                SayNo = false;

                if (CutShort) Short++;
                if (!Up || Listed.Count != 200 || !Listed.All(Each => Each.SignInCookie == "COOKIE-" + Each.Username)) { Lost++; Console.WriteLine($"Lost: locked {Locked}, cut short {CutShort}, up {Up}, {Listed.Count} accounts: {string.Join(" | ", Asked)}"); }
                if (Asked.Count != (CutShort ? 1 : 0) + (Asked.Any(Each => Each.Contains("Automatic backups are turned off")) ? 1 : 0) || (LockNow != null) != (Locked || CutShort && !Kept)) { Odd++; Console.WriteLine($"Odd: locked {Locked}, cut short {CutShort}, kept {Kept}, lock now {LockNow != null}: {string.Join(" | ", Asked)}"); }

                SaveNow();
                if (LockNow != null && (Directory.GetFiles(".", "AccountData*").Any(Each => !IsLocked(Each) && !Each.EndsWith(Old_)) || AccountManager.AppSettings.Group("Backup").Get("Key") is string Key && !(bool)Call(LockType, "IsLocked", Convert.FromHexString(Key)))) Open++;
            }
        }
        finally { LockType.GetField("Prompt", Any).SetValue(null, Before); LockNow = null; AccountManager.AppSettings.Group("Backup").Remove("Key"); }

        Console.WriteLine($"Killed {Rounds} times while the password changed: {WasLocked} times it was locked at that moment, {Short} a removal was cut short");
        Check($"killed {Rounds} times while the password changed: every account opens ({Lost} not)", Lost == 0);
        Check($"and only a removal that was cut short asks something ({Odd} odd)", Odd == 0);
        Check($"and after the next start nothing opens without it ({Open} did)", Open == 0);
    }
}
