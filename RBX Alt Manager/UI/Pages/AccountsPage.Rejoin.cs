using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace RBX_Alt_Manager.UI
{
    /// <summary>The right-click menu's "Join the Game Of" and "Rejoin if Roblox Crashes" (Classes.AutoRejoin).</summary>
    public partial class AccountsPage
    {
        private const int MostGames = 20;

        private void FillRejoinItems()
        {
            int Ticked = Selected.Count(Row => Row.AutoRejoin);

            AutoRejoinItem.IsEnabled = Selected.Count > 0;
            AutoRejoinItem.IsChecked = Ticked > 0 && Ticked == Selected.Count;
            AutoRejoinItem.Header = Ticked > 0 && Ticked < Selected.Count ? $"Rejoin if Roblox Crashes (on for {Ticked} of {Selected.Count})" : "Rejoin if Roblox Crashes";

            JoinGameOfItem.IsEnabled = Selected.Count > 0;
            JoinGameOfItem.Items.Clear();

            if (Selected.Count == 0) return;

            HashSet<string> Open = new HashSet<string>();

            foreach (Process Each in RobloxClients.OpenShared())
                if (RobloxBackground.TrackerOf(Each.Id, Utilities.ReadCommandLine(Each.Id)) is string Tracker) Open.Add(Tracker);

            long? Main = PerformanceManager.Store?.MainUserID; // usually the one that is followed

            // Only this tab's accounts: one on the Hidden tab is not named anywhere else
            foreach (Account Target in AccountManager.AccountsSnapshot()
                .Where(Row => OnThisTab(Row) && (Row.Presence?.userPresenceType == UserPresenceType.InGame || (Row.BrowserTrackerID != null && Open.Contains(Row.BrowserTrackerID))) && !Selected.Contains(Row))
                .OrderByDescending(Row => Row.UserID == Main).ThenBy(DisplayName, StringComparer.CurrentCultureIgnoreCase).Take(MostGames))
            {
                MenuItem Item = new MenuItem { Header = DisplayName(Target).Replace("_", "__") };

                Item.Click += (s, e) => AccountManager.Instance.LaunchFollow(Selected.Where(Row => Row != Target), Target.UserID, DisplayName(Target));
                JoinGameOfItem.Items.Add(Item);
            }

            if (JoinGameOfItem.Items.Count == 0) JoinGameOfItem.Items.Add(new MenuItem { Header = "None of your other accounts is in a game", IsEnabled = false });
        }

        private void AutoRejoin_Click(object sender, RoutedEventArgs e)
        {
            bool On = !Selected.All(Row => Row.AutoRejoin);

            foreach (Account Row in Selected) Row.AutoRejoin = On;

            AccountManager.SaveAccounts();
            ClientMonitor.LoadSetting(); // it looks for crashes, only while an account has this on
        }
    }
}
