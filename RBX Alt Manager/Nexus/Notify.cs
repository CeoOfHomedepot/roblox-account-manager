using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.UI;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Nexus
{
    // Nexus:Notify(): a script tells the user something, in their Discord channel and as a Windows notification. The script
    // never sees the webhook, and cannot choose where the message goes.
    public partial class ControlledAccount
    {
        private const int MaxNotifyText = 500;
        private const string PicturesWaiting = "Too many pictures are already waiting to be sent to Discord.";

        private bool HandleNotify(string Name, Func<string, string> Value, NexusConnection From, Action<bool, string, Dictionary<string, object>> Reply)
        {
            if (Name != "Notify") return false;

            string Text = NexusServer.CleanText(Value("Text"), MaxNotifyText);

            if (Text.Length == 0) { Reply(false, "There is no text to show.", null); return true; }
            if (!NexusServer.ScriptNotifications) { Reply(false, "Notifications from scripts are turned off in Account Control's settings.", null); return true; }

            int Wait = NexusServer.NotifyWait(this);

            if (Wait > 0) { Reply(false, $"Too many notifications. Try again in {Wait} s.", null); return true; }

            NexusServer.LogMessage($"{Username}: {Text}");

            if (Value("Screenshot") != "true") { TellUser(Text, null, null, Reply); return true; }
            if (LinkedAccount == null) { TellUser(Text, null, $"{Username} is not in the account list.", Reply); return true; }
            if (!ClientAlerts.Ready) { TellUser(Text, null, "A screenshot only goes to Discord, and Discord alerts are not set up.", Reply); return true; }

            // The same limit as Nexus:Screenshot: one at a time for each account
            if (Interlocked.Exchange(ref TakingPicture, 1) == 1) { TellUser(Text, null, "A screenshot of this account is already being taken.", Reply); return true; }

            Task.Factory.StartNew(() =>
            {
                byte[] Picture = null;
                string Problem;
                bool Full = false; // asked when it is this picture's turn: taking one that is then thrown away can mean opening a minimized window

                try { Picture = Capture(LinkedAccount, WindowCapture.DefaultMaxSize, false, WindowCapture.DefaultQuality, () => !(Full = ClientAlerts.PicturesFull) && From?.IsClosed != true, out Problem)?.Data; }
                catch (Exception x)
                {
                    Program.Logger.Error($"Account Control: the screenshot of {Username} for a notification failed: {x}");
                    Problem = "Account Control could not take the screenshot.";
                }

                if (Full) Problem = PicturesWaiting;

                Volatile.Write(ref TakingPicture, 0);

                TellUser(Text, Picture, Problem, Reply); // also without the picture: the text is what matters
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            return true;
        }

        private void TellUser(string Text, byte[] Picture, string NoPicture, Action<bool, string, Dictionary<string, object>> Reply)
        {
            Account Owner = LinkedAccount;
            string Unlisted = ShownName;
            bool Taken = Picture != null;

            // The text often holds the account's name: hidden there as well
            bool Discord = ClientAlerts.FromScript(Owner, Unlisted, HiddenNames.Hide(Text), ref Picture);
            bool Windows = Notifier.Show("Message from a script", () => $"{(Owner == null ? Unlisted : Notifier.NameOf(Owner))}: {TextFor(Owner, Text)}", "script");

            Dictionary<string, object> Sent = new Dictionary<string, object> { ["Discord"] = Discord, ["Windows"] = Windows, ["Screenshot"] = Discord && Picture != null };

            if (Taken && !(Discord && Picture != null)) NoPicture = "Too much is waiting to be sent to Discord.";
            if (NoPicture != null) Sent["ScreenshotError"] = NoPicture;

            Reply(Discord || Windows, Discord || Windows ? null : $"It is only in the Output tab: {(ClientAlerts.Ready ? "too much is waiting to be sent to Discord" : "Discord alerts are not set up")}, and Windows notifications are off or the account manager is in front.", Sent);
        }

        /// <summary>The text as a Windows notification may show it, which never names an account on the Hidden tab. Interface thread only.</summary>
        internal static string TextFor(Account Owner, string Text) =>
            HiddenNames.Hide(HiddenAccounts.IsHidden(Owner) && !string.IsNullOrEmpty(Owner.Username) ? Text.Replace(Owner.Username, "an account", StringComparison.OrdinalIgnoreCase) : Text);
    }

    public static partial class NexusServer
    {
        private const int NotifiesPerMinute = 10, NotifiesPerMinuteAll = 30;

        /// <summary>Whether scripts may show notifications. On until it is turned off.</summary>
        public static bool ScriptNotifications => !Settings.Exists("AllowScriptNotifications") || Settings.Get<bool>("AllowScriptNotifications");

        private static readonly Queue<(ControlledAccount By, long At)> NotifyTimes = new Queue<(ControlledAccount, long)>(); // of the last minute, so at most NotifiesPerMinuteAll

        /// <summary>Counts a notification and returns 0, or how many seconds the account has to wait before it may send one.</summary>
        internal static int NotifyWait(ControlledAccount By)
        {
            long Now = Environment.TickCount64, First = 0;
            int Mine = 0;

            lock (NotifyTimes)
            {
                while (NotifyTimes.Count > 0 && Now - NotifyTimes.Peek().At >= 60000) NotifyTimes.Dequeue();

                foreach ((ControlledAccount Who, long At) in NotifyTimes)
                    if (Who == By && Mine++ == 0) First = At;

                if (Mine < NotifiesPerMinute)
                {
                    if (NotifyTimes.Count < NotifiesPerMinuteAll) { NotifyTimes.Enqueue((By, Now)); return 0; }

                    First = NotifyTimes.Peek().At;
                }
            }

            return (int)Math.Max(1, (60000 - (Now - First) + 999) / 1000);
        }

        /// <summary>A script's text on one line, without line breaks, other control characters, half characters or what can't be drawn, and no longer than this.</summary>
        internal static string CleanText(string Text, int Longest)
        {
            StringBuilder Clean = new StringBuilder();

            foreach (Rune Each in (Text ?? "").Trim().EnumerateRunes())
            {
                if (Clean.Length >= Longest) { Clean.Append('…'); break; }

                Clean.Append(Rune.IsControl(Each) || Each.Value is 0x2028 or 0x2029 ? " " : Each.ToString()); // the last two are line breaks as well
            }

            return Drawable(Clean.ToString().TrimEnd());
        }
    }
}
