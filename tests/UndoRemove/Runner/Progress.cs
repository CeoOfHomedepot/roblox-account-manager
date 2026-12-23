using RBX_Alt_Manager;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Nexus;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

// What scripts saved with Nexus:SaveState: whose it is, and when it goes.
internal static partial class Runner
{
    private static void Progress()
    {
        Type Server = App("Nexus.NexusServer");
        object States = Static<object>(Server, "States");
        string Saved(string Key) => States.GetType().GetMethod("Get").Invoke(States, new object[] { Key }) is object Found ? Part<string>(Found, "Json") : null;
        int Count() => ((System.Collections.ICollection)States.GetType().GetMethod("List").Invoke(States, new object[] { null })).Count;
        void Save(ControlledAccount By, string Value, string Name = "") => By.HandleMessage(Newtonsoft.Json.JsonConvert.SerializeObject(new { Name = "State.Save", Payload = new { Name, Value } }));

        // A client can be back before everything from the last run was read
        File.WriteAllText("AccountControlState.json", "[{\"Key\":\"2/\",\"Json\":\"1\"},{\"Key\":\"1/\",\"Json\":\"7\"}]");
        States.GetType().GetField("Loaded", Any).SetValue(States, false); // the removals before this read it, as it was: not there
        Listed = Letters("AB");
        Save(new ControlledAccount(Listed[0]), "8", "new");
        Check("saving before the file was read keeps what is in it", Saved("1/") == "7" && Saved("2/") == "1" && Saved("1/new") == "8");

        // Accounts from a file can be without a user id
        Account One = Make("NoId", 0), Two = Make("12345", 0), Known = Make("Known", 12345);
        int Before = Count();
        foreach (Account Each in new[] { One, Two, Known }) Save(new ControlledAccount(Each), "\"" + Each.Username + "\"");
        Check("accounts without a user id do not share their progress, nor with one whose id is their name", Count() == Before + 3 && Saved("12345/") == "\"Known\"");

        // Removed from the app, and so from Account Control
        Listed = Letters("ABC");
        Save(new ControlledAccount(Listed[1]), "2"); Save(new ControlledAccount(Listed[2]), "3");
        Remove("B");
        Check("kept while the removal can be undone", Saved("2/") == "2");
        AccountManager.UndoRemove();
        Check("still there after an undo", Saved("2/") == "2");
        Remove("B"); Listed.Add(Make("B", 2)); Call(typeof(AccountManager), "ForgetRemoved");
        Check("kept when it was signed in to again", Saved("2/") == "2");
        Remove("B"); Call(typeof(AccountManager), "ForgetRemoved");
        Check("gone with the account, the others' stays", Saved("2/") == null && Saved("3/") == "3" && Saved("1/") == "7");

        Figures();
    }

    // The last week of what scripts showed with Nexus:SetStat goes with the account as well, also in the files
    private static void Figures()
    {
        Type Days = App("Nexus.StatDays");
        System.Collections.IDictionary All = Static<System.Collections.IDictionary>(Days, "All");

        bool Until(Func<bool> True)
        {
            for (int i = 0; i < 200 && !True(); i++) System.Threading.Thread.Sleep(20);

            return True();
        }

        void Restart()
        {
            All.Clear();
            Days.GetField("Count", Any).SetValue(null, 0);
            Days.GetField("Loading", Any).SetValue(null, null);
            Until(() => (bool)Call(Days, "Ready"));
        }

        string InFiles()
        {
            lock (Static<object>(Days, "FileSync")) return Directory.Exists("Stat History") ? string.Concat(Directory.GetFiles("Stat History").Select(File.ReadAllText)) : "";
        }

        bool Only(params string[] Keys) => All.Count == Keys.Length && Keys.All(All.Contains) && Static<int>(Days, "Count") == Keys.Length;

        Restart();
        Listed = Letters("ABC");
        Call(Days, "Add", new List<(string, string, double)> { ("1/", "Gold", 1), ("2/", "Gold", 2), ("3/", "Gold", 3), ("999/", "Gold", 4) });
        Check("figures are written down", Until(() => InFiles().EndsWith("=4 .\n")));

        Remove("B"); Call(typeof(AccountManager), "ForgetRemoved");
        Check("an account's figures go when it is removed", Until(() => Only("1/", "3/", "999/") && InFiles().Contains("- \"2/\"")));
        Restart();
        Check("and stay gone after a restart", Only("1/", "3/", "999/"));

        Call(App("Nexus.NexusServer"), "ForgetStatesOfRemoved");
        Check("those of an account that went from the list some other way go too", Until(() => Only("1/", "3/") && InFiles().Contains("- \"999/\"")));

        Call(App("Nexus.NexusServer"), "RemoveAccounts", new List<ControlledAccount> { new ControlledAccount(Listed[0]) });
        Check("and those of one removed from Account Control", Until(() => Only("3/") && InFiles().Contains("- \"1/\"")));

        // Signed in to again: from there on it has figures as any other
        Call(Days, "Add", new List<(string, string, double)> { ("1/", "Gold", 5) });
        Check("one that is back is written down again", Until(() => InFiles().EndsWith("=5 .\n")));
        Restart();
        Check("and read again", Only("1/", "3/"));

        // Nobody showed this one for over a week, while the app stayed open
        System.Collections.IDictionary Mine = (System.Collections.IDictionary)All["3/"];
        System.Collections.IList Points = (System.Collections.IList)Mine["Gold"].GetType().GetField("Points", Any).GetValue(Mine["Gold"]);
        Points[0] = ((long, double))(((ValueTuple<long, double>)Points[0]).Item1 - 7 * 24 * 6, 3);
        Days.GetField("LastStep", Any).SetValue(null, 0L); // the next ten minutes
        Points = null;
        Call(Days, "Add", new List<(string, string, double)> { ("1/", "Silver", 6) });
        Check("a figure of more than a week ago makes room", Until(() => Mine.Count == 0 && Static<int>(Days, "Count") == 2));
    }

    // Windows notifications of a script's text (Nexus:Notify)
    private static void ScriptTexts()
    {
        string TextFor(Account Owner, string Text) => (string)Call(typeof(ControlledAccount), "TextFor", Owner, Text);
        Account Seen = Make("SeenName", 1), Hushed = Make("HushedName", 2);

        Hushed.Hidden = true;
        Check("a script's text does not name an account on the Hidden tab", TextFor(Hushed, "hushedname found an egg") == "an account found an egg" && TextFor(Seen, "SeenName found an egg") == "SeenName found an egg");
    }
}
