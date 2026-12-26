using RBX_Alt_Manager;
using RBX_Alt_Manager.UI;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

/// <summary>Account files that older versions wrote: locked with a password, or without encryption.</summary>
internal static partial class Runner
{
    private const string Locked_ = "AccountData.json.password-locked", Old_ = "AccountData.json.old", Bak_ = "AccountData.json.bak", Marker_ = "NoEncryption.IUnderstandTheRisks.iautamor";

    /// <summary>A file as versions with a password wrote it.</summary>
    private static byte[] Lock(string Json, string Password)
    {
        Assembly Sodium = Assembly.Load("Sodium.Core");
        byte[] Header = (byte[])App("Classes.Cryptography").GetField("RAMHeader", Any).GetValue(null), Salt = RandomNumberGenerator.GetBytes(16), Nonce = RandomNumberGenerator.GetBytes(24);
        byte[] Hashed = SHA512.HashData(Encoding.UTF8.GetBytes(Password));
        Type Argon = Sodium.GetType("Sodium.PasswordHash").GetNestedType("StrengthArgon");
        MethodInfo Hash = Sodium.GetType("Sodium.PasswordHash").GetMethods().First(Each => Each.Name == "ArgonHashBinary" && Each.GetParameters() is { Length: >= 4 } With && With[0].ParameterType == typeof(byte[]) && With[2].ParameterType == Argon);
        object[] Given = new object[] { Hashed, Salt, Enum.Parse(Argon, "Moderate"), 32L }.Concat(Hash.GetParameters().Skip(4).Select(Each => Each.DefaultValue)).ToArray();
        byte[] Key = (byte[])Hash.Invoke(null, Given);
        byte[] Closed = (byte[])Sodium.GetType("Sodium.SecretBox").GetMethod("Create", new[] { typeof(byte[]), typeof(byte[]), typeof(byte[]) }).Invoke(null, new object[] { Encoding.UTF8.GetBytes(Json), Nonce, Key });

        return Header.Concat(Salt).Concat(Nonce).Concat(Closed).ToArray();
    }

    private static void OldFiles()
    {
        Queue<string> Typed = new Queue<string>();
        int Asked_ = 0;

        Pump(300, () => false); // boxes that still wait to be shown would open on top of the password question

        // Types the next password; null presses nothing and closes the question
        DispatcherTimer Typing = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(30) };
        Typing.Tick += (s, e) =>
        {
            foreach (InputDialog Box in Application.Current.Windows.OfType<InputDialog>().Where(Each => Each.IsVisible).ToList())
            {
                Asked_++;
                if (Typed.Count == 0 || Typed.Dequeue() is not string Password) { Box.Close(); continue; }
                Part<PasswordBox>(Box, "Secret").Password = Password;
                Click(Part<Button>(Box, "Accept"));
            }
        };
        Typing.Start();

        void Files(byte[] Main, byte[] Backup)
        {
            AccountManager.FlushAccounts();
            foreach (string Each in Directory.GetFiles(".", "AccountData*")) File.Delete(Each);
            if (Main != null) File.WriteAllBytes(Main_, Main);
            if (Backup != null) File.WriteAllBytes(Backup_, Backup);
            Asked.Clear(); Asked_ = 0; Typed.Clear();
        }
        bool Is(string Path, byte[] Data) => File.Exists(Path) && File.ReadAllBytes(Path).SequenceEqual(Data);
        bool Blocked() => (bool)typeof(AccountManager).GetField("SavingBlocked", Any).GetValue(null);

        try
        {
            Clean("ABC");
            string Json = Decoded(Main_);
            byte[] Closed = Lock(Json, "correct horse"), Good = File.ReadAllBytes(Main_), Noise = RandomNumberGenerator.GetBytes(500);

            Files(Closed, null); Typed.Enqueue("wrong one"); Typed.Enqueue("abc"); Typed.Enqueue("correct horse");
            Check($"locked: opened with the third password ({Asked_} asked)", Restart() && Order == "ABC" && Asked_ == 3 && Asked.Count(Each => Each.StartsWith("Incorrect Password!")) == 2);
            Check("locked: saved without a password at once, the original kept", Holds(Main_, "ABC") && Is(Locked_, Closed));
            Check("and it opens by itself from now on", Restart() && Order == "ABC" && Asked_ == 3);

            Files(Closed, Good); Typed.Enqueue(null);
            Check("locked, cancelled: the app closes and nothing changed", !Restart() && Is(Main_, Closed) && Is(Backup_, Good) && Directory.GetFiles(".", "AccountData*").Length == 2);

            // The backup is the locked one
            Files(Noise, Closed); Typed.Enqueue("correct horse");
            Check("unreadable, with a locked backup: loaded", Restart() && Order == "ABC" && !Blocked());
            Check("each file is kept", Is(Bak_, Noise) && Is(Old_, Noise) && Is(Locked_, Closed) && Holds(Main_, "ABC"));
            Listed.Add(Make("N", 9)); SaveNow();
            Check("and what is added after that is saved", Holds(Main_, "ABCN") && Restart() && Order == "ABCN");

            Files(null, Closed); Typed.Enqueue("correct horse");
            Check("no file, with a locked backup", Restart() && Order == "ABC" && Holds(Main_, "ABC") && !File.Exists(Old_));

            Files(Noise, Closed); Typed.Enqueue(null);
            Check("unreadable, with a locked backup, cancelled: both stay as they are", !Restart() && Is(Main_, Noise) && Is(Backup_, Closed) && !File.Exists(Old_));
            SetStatic("SavingBlocked", false);

            // Opens with its password, but what is in it is damaged: that is not a wrong password
            byte[] Broken = Lock("[{\"UserID\":\"COOKIE-QUOTED\"}]", "correct horse");
            Files(Broken, Good); Typed.Enqueue("correct horse");
            Check("locked and damaged: the backup is loaded, the file kept", Restart() && Order == "ABC" && Asked_ == 1 && Is(Bak_, Broken) && !Asked.Exists(Each => Each.Contains("QUOTED") || Each.StartsWith("Incorrect")));
            Files(null, Broken); Typed.Enqueue("correct horse");
            Check("a locked and damaged backup: goes on without", Restart() && Listed.Count == 0 && Is(Backup_, Broken) && !Asked.Exists(Each => Each.Contains("QUOTED")));

            // Without encryption
            byte[] Plain = Encoding.UTF8.GetBytes(Json);
            Files(Plain, Plain);
            Check("plain: loaded and told", Restart() && Order == "ABC" && Asked.Count == 1 && Asked[0].Contains("was not encrypted"));
            Check("plain: encrypted from then on, the backup too", File.ReadAllBytes(Main_)[0] != '[' && File.ReadAllBytes(Backup_)[0] != '[' && Holds(Main_, "ABC") && Holds(Backup_, "ABC"));

            File.WriteAllText(Marker_, "");
            Files(Plain, null);
            Check("plain because the user wants it: a warning at every start", Restart() && Order == "ABC" && Asked.Count == 1 && Asked[0].Contains("WITHOUT encryption"));
            Listed[0].Alias = "x"; SaveNow();
            Check("and it stays plain", File.ReadAllBytes(Main_)[0] == '[' && File.ReadAllBytes(Backup_)[0] == '[');
            File.Delete(Marker_);
        }
        finally
        {
            Typing.Stop();
            File.Delete(Marker_);
            Clean("A");
            Restart();
            Asked.Clear();
        }
    }
}
