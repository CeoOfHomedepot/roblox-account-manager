using log4net.Appender;
using log4net.Core;
using log4net.Layout;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// "Hide usernames" for text that may name an account anywhere in it: messages, log lines, script output. What names one account and nothing else
    /// uses <see cref="AccountManager.DisplayName"/>.
    /// </summary>
    internal static class HiddenNames
    {
        private static volatile bool On;
        private static volatile Account[] Known = Array.Empty<Account>(); // replaced as a whole and read without a lock: the log is written under all kinds of locks
        private static volatile Account[] Elsewhere = Array.Empty<Account>();
        private static readonly ConcurrentDictionary<string, bool> Gone = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase); // removed or renamed since the start: older log lines still name them. Memory only

        private const int MostGone = 2000; // another PC can call its accounts something else all the time

        /// <summary>The accounts of other PCs in the team.</summary>
        public static Account[] Others
        {
            set
            {
                HashSet<string> Still = value.Select(Each => Each.Username).ToHashSet();

                foreach (Account Each in Elsewhere) if (!Still.Contains(Each.Username) && Gone.Count < MostGone) Gone[Each.Username] = true;

                Elsewhere = value;
            }
        }

        private static HashSet<string> Names = new HashSet<string>(); // as Known was called

        /// <summary>Reads the setting. Called at start-up and when it changes.</summary>
        public static void LoadSetting() => On = AccountManager.General?.Get<bool>("HideUsernames") == true;

        /// <summary>The account list changed.</summary>
        public static void ListChanged()
        {
            Account[] Now = AccountManager.AccountsSnapshot();
            HashSet<string> Listed = Now.Select(Each => Each?.Username).Where(Each => !string.IsNullOrEmpty(Each)).ToHashSet(StringComparer.OrdinalIgnoreCase);

            Known = Now;

            foreach (string Each in Interlocked.Exchange(ref Names, Listed)) // by name: one that was renamed on Roblox is still the same account
                if (!Listed.Contains(Each)) Gone[Each] = true;
        }

        /// <summary>The text with every username in it replaced by what the account is called on screen. The same text while usernames are shown,
        /// but never with what the window can't draw (see NexusServer.Drawable). Any thread.</summary>
        public static string Hide(string Text)
        {
            Text = Nexus.NexusServer.Drawable(Text);

            if (!On || string.IsNullOrEmpty(Text)) return Text;

            List<(string Name, string Shown)> Found = null;

            void Look(string Name, string Alias)
            {
                if (Name != null && Name.Length > 2 && Text.Contains(Name, StringComparison.OrdinalIgnoreCase))
                    (Found ??= new List<(string, string)>()).Add((Name, AccountManager.MaskedName(Name, Alias)));
            }

            foreach (Account Each in Known) if (Each != null) Look(Each.Username, Each.Alias);
            foreach (Account Each in Elsewhere) Look(Each.Username, Each.Alias);
            foreach (KeyValuePair<string, bool> Each in Gone) Look(Each.Key, null);

            if (Found == null) return Text;

            foreach ((string Name, string Shown) in Found.OrderByDescending(Each => Each.Name.Length)) // a name inside a longer one must not be replaced first
                Text = Text.Replace(Name, Shown, StringComparison.OrdinalIgnoreCase);

            return Text;
        }

        /// <summary>Makes log.txt follow the setting as well: people send it along when they ask for help.</summary>
        public static void CoverLogFile(IEnumerable<IAppender> Appenders)
        {
            foreach (AppenderSkeleton Each in Appenders.OfType<AppenderSkeleton>())
                if (Each.Layout != null && Each.Layout is not HidingLayout) Each.Layout = new HidingLayout(Each.Layout);
        }

        private sealed class HidingLayout : LayoutSkeleton
        {
            private readonly ILayout Inner;

            public HidingLayout(ILayout Inner)
            {
                this.Inner = Inner;
                IgnoresException = false; // written here, or it would be added afterwards as it is
            }

            public override void ActivateOptions() { }

            public override void Format(TextWriter Writer, LoggingEvent Event)
            {
                using StringWriter Line = new StringWriter();

                Inner.Format(Line, Event);

                if (Inner.IgnoresException && Event.GetExceptionString() is { Length: > 0 } Problem) Line.WriteLine(Problem);

                Writer.Write(Hide(Line.ToString()));
            }
        }
    }
}
