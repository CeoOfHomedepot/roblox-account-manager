using RBX_Alt_Manager.UI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>What could not be saved and still isn't. The main window shows a bar for as long as there is something (UI\Controls\SaveBar).</summary>
    internal static class SaveProblems
    {
        public const string Accounts = "your accounts";

        private static readonly Dictionary<string, (string Reason, Action Retry)> Failing = new Dictionary<string, (string, Action)>(); // under itself

        /// <summary>Raised on the interface thread. True when something new could not be saved.</summary>
        public static event Action<bool> Changed;

        /// <summary>Saving this failed ("your settings"). Retry saves it again, on another thread. Any thread.</summary>
        public static void Failed(string What, string Reason, Action Retry = null)
        {
            bool New;

            lock (Failing)
            {
                New = !Failing.TryGetValue(What, out (string Reason, Action Retry) Before);

                if (!New && Before.Reason == Reason) return; // tried again, and still the same

                Failing[What] = (Reason, Retry);
            }

            Ui.Post(() => Changed?.Invoke(New));

            if (New) Notifier.Show("Not saved", () => $"Saving {What} failed. Open the app to see why.");
        }

        /// <summary>This is saved. Any thread; costs nothing while all is well.</summary>
        public static void Saved(string What)
        {
            lock (Failing)
                if (!Failing.Remove(What)) return;

            Ui.Post(() => Changed?.Invoke(false));
        }

        public static bool Has(string What) { lock (Failing) return Failing.ContainsKey(What); }

        /// <summary>What is not saved, the accounts first, with why.</summary>
        public static List<(string What, string Reason, bool CanRetry)> Now()
        {
            lock (Failing) return Failing.OrderBy(Each => Each.Key == Accounts ? 0 : 1).Select(Each => (Each.Key, Each.Value.Reason, Each.Value.Retry != null)).ToList();
        }

        public static Task TryAgain() => Task.Run(() =>
        {
            Action[] All;

            lock (Failing) All = Failing.Values.Select(Each => Each.Retry).Where(Each => Each != null).ToArray();

            foreach (Action Each in All)
                try { Each(); }
                catch (Exception x) { Program.Logger.Error($"Saving again failed: {x.Message}"); }
        });
    }
}
