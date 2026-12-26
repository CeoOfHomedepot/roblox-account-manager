using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Threading;

namespace RBX_Alt_Manager
{
    // Removing accounts, and undoing that for a few seconds (UI.UndoBar).
    public sealed partial class AccountManager
    {
        /// <summary>
        /// The accounts removed last, and the whole list as it was before. Only ever in memory: the account file and its backup
        /// are rewritten without them as they are removed. Dropped after <see cref="UndoTime"/>, by the next removal and on exit (see <see cref="DropRemoved"/>).
        /// </summary>
        private sealed record Removal(HashSet<Account> Gone, Account[] Before);

        private static Removal LastRemoval; // set under ListLock
        private static DispatcherTimer UndoTimer; // only running while there is something to undo
        private static readonly TimeSpan UndoTime = TimeSpan.FromSeconds(10);

        /// <summary>There is something to undo, or not any more. Interface thread.</summary>
        public static event Action UndoChanged;

        /// <summary>The accounts <see cref="UndoRemove"/> would put back.</summary>
        public static IReadOnlyCollection<Account> Undoable => (IReadOnlyCollection<Account>)LastRemoval?.Gone ?? Array.Empty<Account>();

        /// <summary>
        /// The account list and the accounts an undo may still put back: for what would otherwise forget something about them
        /// meanwhile (their group is hidden, one is the main account, Roblox renews a cookie). Any thread.
        /// </summary>
        internal static Account[] AccountsAndRemoved()
        {
            lock (ListLock) return LastRemoval == null ? AccountsSnapshot() : ListedAccounts.Concat(LastRemoval.Gone).ToArray();
        }

        /// <summary>Removes accounts from the list and from disk. They can be put back for a few seconds. Interface thread.</summary>
        public static void RemoveAccounts(IEnumerable<Account> Removed)
        {
            HashSet<Account> Gone = new HashSet<Account>(Removed);

            lock (ListLock)
            {
                Gone.IntersectWith(ListedAccounts);

                if (Gone.Count == 0) return;

                DropRemoved();
                LastRemoval = new Removal(Gone, ListedAccounts.ToArray());
                ListedAccounts.RemoveAll(Gone.Contains);
            }

            UndoTimer ??= new DispatcherTimer(UndoTime, DispatcherPriority.Normal, (s, e) => ForgetRemoved(), Dispatcher.CurrentDispatcher);
            UndoTimer.Stop();
            UndoTimer.Start(); // before anything that could go wrong: they are never kept longer

            ListEdited();

            UndoChanged?.Invoke();
        }

        /// <summary>
        /// Puts the accounts removed last back where they were: each after the account it came after. One that was added again
        /// meanwhile takes over that newer sign-in instead of being listed twice. Returns them. Interface thread.
        /// </summary>
        public static List<Account> UndoRemove()
        {
            List<Account> Back = new List<Account>();

            lock (ListLock)
            {
                if (LastRemoval == null) return Back;

                (HashSet<Account> Gone, Account[] Before) = LastRemoval;
                HashSet<Account> Old = new HashSet<Account>(Before);
                List<Account> Added = ListedAccounts.Where(Each => !Old.Contains(Each)).ToList();
                int At = 0;

                foreach (Account Row in Before)
                {
                    if (!Gone.Contains(Row))
                    {
                        int Now = ListedAccounts.IndexOf(Row, At);

                        if (Now < 0) Now = ListedAccounts.IndexOf(Row); // moved or sorted since
                        if (Now >= 0) At = Now + 1;

                        continue;
                    }

                    if (Added.Find(Each => IsSame(Each, Row)) is Account Again)
                    {
                        Added.Remove(Again);

                        int Now = ListedAccounts.IndexOf(Again);

                        ListedAccounts.RemoveAt(Now);
                        if (Now < At) At--;

                        // Not a copy from a file or backup, unless there is nothing better: its cookie is older
                        if (!Again.NeedsLogin && (Row.NeedsLogin || Again.LastUse > Row.LastUse)) TakeSignIn(Row, Again);
                    }

                    ListedAccounts.Insert(At++, Row);
                    Back.Add(Row);
                }

                LastRemoval = null;
            }

            ListEdited();

            if (Back.Exists(Each => Each.AutoRejoin)) ClientMonitor.LoadSetting(); // it stops looking when no account wants it

            ForgetRemoved();

            return Back;
        }

        /// <summary>The removed accounts can't be put back any more.</summary>
        private static void ForgetRemoved()
        {
            lock (ListLock) DropRemoved();

            UndoTimer?.Stop();
            UndoChanged?.Invoke();
        }

        /// <summary>Lets go of the accounts removed last. What still holds one (an open window, its running Roblox, a launch) has no cookie or password of it any more.</summary>
        private static void DropRemoved() // under ListLock
        {
            if (LastRemoval == null) return;

            LastRemoval.Gone.ExceptWith(ListedAccounts);

            foreach (Account Each in LastRemoval.Gone) Each.ForgetSignIn();

            Playtime.ForgetRemoved();
            Hive.HiveServer.ForgetStates(LastRemoval.Gone);

            LastRemoval = null;
        }

        /// <summary>The account was just used, so requests that need any account go through it. Not one that was removed while its request ran.</summary>
        internal static void Used(Account By)
        {
            lock (ListLock)
                if (ListedAccounts.Contains(By)) AnySignedIn = By;
        }

        internal static bool IsSame(Account One, Account Other) => One.RobloxId > 0 && Other.RobloxId > 0
            ? One.RobloxId == Other.RobloxId
            : !string.IsNullOrEmpty(One.Username) && string.Equals(One.Username, Other.Username, StringComparison.OrdinalIgnoreCase);

        private static void ListEdited()
        {
            // Nothing goes on using what is no longer listed (removed, or a newer copy that an undo replaced): the page that keeps
            // the selection may not be on screen, and the last account used makes requests for others
            HashSet<Account> Listed = AccountsSnapshot().ToHashSet();

            PickedAccounts = PickedAccounts.Where(Listed.Contains).ToList();
            if (!Listed.Contains(PickedAccount)) PickedAccount = null;
            if (!Listed.Contains(AnySignedIn)) AnySignedIn = null;

            PickValidAccount();
            SaveWithBackup(); // first: what is removed leaves the disk whatever happens on screen
            RaiseAccountsChanged();
        }

        /// <summary>
        /// Saves now, even when no accounts are left (a normal save skips an empty list), and rewrites the backup too, so
        /// what was just removed doesn't stay on disk.
        /// </summary>
        private static void SaveWithBackup()
        {
            RefreshBackup = true;
            RequestSave(true, true);
            FlushAccounts();
        }
    }
}
