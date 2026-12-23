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
