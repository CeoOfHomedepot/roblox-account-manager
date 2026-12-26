using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// The avatar headshot and display name on an account card. Put AccountAvatars.Account="{Binding}" on the shape that shows the
    /// headshot: its Fill becomes the picture once it has been downloaded, and the account's display name is looked up alongside.
    ///
    /// Only cards that are on screen ask, and what they ask for within a moment goes to Roblox as one request per hundred accounts.
    /// Everything here runs on the interface thread except the downloads themselves.
    /// </summary>
    public static class AccountAvatars
    {
        private const int DrawnSize = 52;      // how large a card draws the headshot, in device-independent pixels
        private const int MostPictures = 600; // pictures kept for cards that have scrolled away: about ten screens' worth (one shows about 40-60)
        private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);

        public static readonly DependencyProperty AccountProperty = DependencyProperty.RegisterAttached("Account", typeof(Account), typeof(AccountAvatars), new PropertyMetadata(null, OnAccountChanged));

        public static Account GetAccount(DependencyObject Target) => (Account)Target.GetValue(AccountProperty);
        public static void SetAccount(DependencyObject Target, Account Value) => Target.SetValue(AccountProperty, Value);

        private static readonly Dictionary<long, Brush> Pictures = new Dictionary<long, Brush>();
        private static readonly Queue<long> PictureOrder = new Queue<long>(); // oldest first, so a full cache lets go of the oldest quarter only

        /// <summary>The headshot sizes Roblox makes, smallest first. A card asks for the smallest that is at least as big as it draws.</summary>
        private static readonly int[] HeadshotSizes = { 48, 60, 75, 100, 110, 150, 180 };
        private static readonly Dictionary<long, List<WeakReference<Shape>>> Waiting = new Dictionary<long, List<WeakReference<Shape>>>();
        private static readonly Dictionary<long, DateTime> Failed = new Dictionary<long, DateTime>();
        private static readonly HashSet<long> WantedPictures = new HashSet<long>(), WantedNames = new HashSet<long>(), NamesAsked = new HashSet<long>();
        private static readonly SemaphoreSlim Downloads = new SemaphoreSlim(6);

        private static DispatcherTimer Gather;
        private static bool Working;
        private static double Scale = 1;

        private static void OnAccountChanged(DependencyObject Target, DependencyPropertyChangedEventArgs e)
        {
            if (!(Target is Shape Face)) return;

            Account Shown = e.NewValue as Account;

            Face.Fill = null;

            if (Shown == null || Shown.RobloxId <= 0) return;

            long User = Shown.RobloxId;

            if (NamesAsked.Add(User)) WantedNames.Add(User); // once per run: a display name rarely changes, and the last one is saved with the account

            if (!AccountManager.General.Get<bool>("DisableImages"))
            {
                if (Pictures.TryGetValue(User, out Brush Known)) Face.Fill = Known;
                else if (!Failed.TryGetValue(User, out DateTime When) || DateTime.UtcNow - When > RetryAfter)
                {
                    if (!Waiting.TryGetValue(User, out List<WeakReference<Shape>> Faces)) Waiting[User] = Faces = new List<WeakReference<Shape>>();

                    Faces.Add(new WeakReference<Shape>(Face));
                    WantedPictures.Add(User);

                    Scale = Math.Max(Scale, VisualTreeHelper.GetDpi(Face).PixelsPerDip);
                }
            }

            if (WantedPictures.Count == 0 && WantedNames.Count == 0) return;

            // A screenful of cards appears at once; wait a moment so they share a request.
            if (Gather == null)
            {
                Gather = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
                Gather.Tick += (s, x) => { Gather.Stop(); if (!Working) _ = Work(); };
            }

            if (!Gather.IsEnabled && !Working) Gather.Start();
        }

        private static async Task Work()
        {
            Working = true;

            try
            {
                while (WantedPictures.Count > 0 || WantedNames.Count > 0)
                {
                    long[] Faces = WantedPictures.Take(100).ToArray(), Names = WantedNames.Take(50).ToArray();

                    WantedPictures.ExceptWith(Faces);
                    WantedNames.ExceptWith(Names);

                    await Task.WhenAll(LoadPictures(Faces), LoadNames(Names));
                }
            }
            catch (Exception x) { Program.Logger.Error($"Failed to load account cards: {x.Message}"); }
            finally { Working = false; }
        }

        private static async Task LoadPictures(long[] Users)
        {
            if (Users.Length == 0) return;

            Dictionary<long, string> Links = new Dictionary<long, string>();

            int Pixels = (int)Math.Ceiling(DrawnSize * Scale);
            int Asked = HeadshotSizes.FirstOrDefault(Size => Size >= Pixels);

            if (Asked == 0) Asked = HeadshotSizes[HeadshotSizes.Length - 1];

            // The copy kept on disk from an earlier run is shown first. Roblox is only asked again once that copy has not been
            // checked for a while, and the picture is only downloaded again when its address changed (the avatar was changed).
            await HeadshotCache.Ready;

            Dictionary<long, HeadshotCache.Entry> OnDisk = new Dictionary<long, HeadshotCache.Entry>();
            List<long> Ask = new List<long>();

            // A card that asked while an earlier batch was busy with the same account: that batch has the picture by now
            List<long> Left = new List<long>();

            foreach (long User in Users)
                if (Pictures.TryGetValue(User, out Brush Had)) Deliver(User, Had, Final: true);
                else Left.Add(User);

            // The saved ones are read together, off the interface thread
            List<(long User, HeadshotCache.Entry Kept)> Saved = Left.Select(User => (User, HeadshotCache.Find(User, Asked))).Where(Each => Each.Item2 != null).ToList();
            Brush[] Read = await Task.Run(() => Saved.AsParallel().AsOrdered().WithDegreeOfParallelism(4).Select(Each => HeadshotCache.Read(Each.Kept, Pixels)).ToArray());

            for (int i = 0; i < Saved.Count; i++)
            {
                if (Read[i] == null) { HeadshotCache.Forget(Saved[i].Kept); continue; } // could not be read: downloaded again below

                Deliver(Saved[i].User, Read[i], Final: false);

                OnDisk[Saved[i].User] = Saved[i].Kept;
            }

            foreach (long User in Left)
            {
                if (OnDisk.TryGetValue(User, out HeadshotCache.Entry Kept) && !Kept.Due) { Deliver(User, null, Final: true, Keep: true); continue; }

                Ask.Add(User);
            }

            if (Ask.Count == 0) return;

            try
            {
                // 150x150 used to be asked for every card, about four times the pixels a 52-pixel card needs at normal scaling.
                var Found = await Thumbnails.GetUrls(Thumbnails.Headshots, Ask, $"{Asked}x{Asked}");

                if (Found.Urls != null) Links = Found.Urls;
                else Program.Logger.Error($"Failed to look up avatar headshots: {Found.Error}");
            }
            catch (Exception x) when (x is HttpRequestException || x is TaskCanceledException || x is Newtonsoft.Json.JsonException)
            {
                Program.Logger.Error($"Failed to look up avatar headshots: {x.Message}");
            }

            await Task.WhenAll(Ask.Select(User => LoadPicture(User, Links.TryGetValue(User, out string Link) ? Link : null, Pixels, Asked, OnDisk.GetValueOrDefault(User))));
        }

        private static async Task LoadPicture(long User, string Link, int Pixels, int Asked, HeadshotCache.Entry Kept)
        {
            Brush Picture = null;

            if (Kept != null && (Link == null || Kept.Matches(Link))) // unchanged, or Roblox could not say: the saved one stays
            {
                if (Link != null) HeadshotCache.Checked(Kept);

                Deliver(User, null, Final: true, Keep: true);
                return;
            }

            if (Link != null) // no link: Roblox is still drawing the headshot, or the account is gone
            {
                await Downloads.WaitAsync();

                try
                {
                    byte[] Bytes = await Http.Client.GetByteArrayAsync(Link);

                    Picture = await Task.Run(() => Decode(Bytes, Pixels));

                    if (Picture != null) HeadshotCache.Save(User, Asked, Link, Bytes);
                }
                catch (Exception) { } // a card without a picture still works
                finally { Downloads.Release(); }
            }

            Deliver(User, Picture, Final: true, Keep: Kept != null); // a failed download leaves the saved picture showing
        }

        /// <summary>
        /// Shows a picture on the cards waiting for the account and keeps it for cards to come. Final: nothing more will come
        /// for it this time, so the waiting cards are let go of (and with no picture, it is asked for again after a pause).
        /// Keep: what was shown already stays.
        /// </summary>
        private static void Deliver(long User, Brush Picture, bool Final, bool Keep = false)
        {
            Waiting.TryGetValue(User, out List<WeakReference<Shape>> Faces);

            if (Final) Waiting.Remove(User);

            if (Picture == null)
            {
                if (!Keep) Failed[User] = DateTime.UtcNow; // asked again when a card for it next comes into view, after a pause

                return;
            }

            // Full: the oldest quarter goes (the cards on screen keep theirs). Clearing everything made scrolling back fetch it all again.
            if (Pictures.Count >= MostPictures)
                while (Pictures.Count > MostPictures * 3 / 4 && PictureOrder.Count > 0)
                    Pictures.Remove(PictureOrder.Dequeue());

            if (!Pictures.ContainsKey(User)) PictureOrder.Enqueue(User);

            Pictures[User] = Picture;
            Failed.Remove(User);

            if (Faces != null)
                foreach (WeakReference<Shape> Reference in Faces)
                    if (Reference.TryGetTarget(out Shape Face) && GetAccount(Face)?.RobloxId == User) // the cell may show another account by now
                        Face.Fill = Picture;
        }

        // Decoded at the size it is drawn and frozen, so one brush serves every card of the account from any thread.
        private static Brush Decode(byte[] Bytes, int Pixels)
        {
            ImageBrush Brush = new ImageBrush(Thumbnails.Decode(Bytes, Pixels)) { Stretch = Stretch.UniformToFill };

            Brush.Freeze();

            return Brush;
        }

        /// <summary>
        /// Headshots kept on disk between runs (a few KB each, in the app's folder under %LocalAppData%), so a large list does not
        /// download every picture again at each start or after scrolling back. A file is named after a keyed hash of the account
        /// (not its user id, so the folder does not list someone's accounts: the key is random, kept next to them and readable only
        /// by this Windows user), the size and a short hash of the address Roblox gave for the picture: a changed avatar gets a new
        /// address, and so a new file.
        /// The list of files is read once, in the background; after that everything here runs on the interface thread except
        /// reading and writing the files.
        /// </summary>
        private static class HeadshotCache
        {
            private static readonly TimeSpan CheckAfter = TimeSpan.FromHours(12); // how long a saved picture is trusted before Roblox is asked whether it changed
            private static readonly TimeSpan ForgetAfter = TimeSpan.FromDays(60); // not shown or checked in that long: deleted

            public sealed class Entry
            {
                public string Name; // the keyed hash of the account
                public int Size;
                public string Hash, File;
                public DateTime Checked;

                public bool Due => DateTime.UtcNow - Checked > CheckAfter;
                public bool Matches(string Link) => Hash == HashOf(Link);
            }

            private static readonly Dictionary<(string, int), Entry> Known = new Dictionary<(string, int), Entry>();
            private static string Folder;
            private static byte[] Key;
            private static Task Scanning;

            /// <summary>Done once the saved files are known. First asked for on the interface thread, where the list is then filled in.</summary>
            public static Task Ready => Scanning ??= Load();

            public static Entry Find(long User, int Size) => Key != null && Known.TryGetValue((NameOf(User), Size), out Entry Found) ? Found : null;

            /// <summary>The saved picture, decoded; null (and the file deleted) if it can no longer be read. Any thread.</summary>
            public static Brush Read(Entry Kept, int Pixels)
            {
                try { return Decode(System.IO.File.ReadAllBytes(Kept.File), Pixels); }
                catch (Exception) // a damaged picture can fail in many ways inside the decoder
                {
                    TryDelete(Kept.File);

                    return null;
                }
            }

            /// <summary>Stops offering a saved picture that could not be read.</summary>
            public static void Forget(Entry Kept)
            {
                if (Known.TryGetValue((Kept.Name, Kept.Size), out Entry Now) && ReferenceEquals(Now, Kept)) Known.Remove((Kept.Name, Kept.Size));
            }

            /// <summary>Roblox said the saved picture is still the current one.</summary>
            public static void Checked(Entry Kept)
            {
                Kept.Checked = DateTime.UtcNow;

                string File = Kept.File;

                _ = Task.Run(() => { try { System.IO.File.SetLastWriteTimeUtc(File, DateTime.UtcNow); } catch (Exception) { } });
            }

            public static void Save(long User, int Size, string Link, byte[] Bytes)
            {
                if (Folder == null) return;

                Entry Old = Find(User, Size);
                Entry New = new Entry { Name = NameOf(User), Size = Size, Hash = HashOf(Link), Checked = DateTime.UtcNow };

                New.File = System.IO.Path.Combine(Folder, $"{New.Name}_{Size}_{New.Hash}.png");
                Known[(New.Name, Size)] = New;

                _ = Task.Run(() =>
                {
                    try
                    {
                        string Part = New.File + ".part"; // written whole first, so a half-written file is never read as a picture

                        System.IO.File.WriteAllBytes(Part, Bytes);
                        System.IO.File.Move(Part, New.File, true);

                        if (Old != null && Old.File != New.File) TryDelete(Old.File);
                    }
                    catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { }
                });
            }

            private static async Task Load()
            {
                (string Here, byte[] Secret, List<Entry> Found) = await Task.Run(Scan); // back on the interface thread after this

                if (Here == null) return; // they are downloaded as before, and not saved

                // Of two files for the same picture, the newest is kept.
                foreach (Entry Each in Found.OrderBy(Each => Each.Checked))
                {
                    if (Known.TryGetValue((Each.Name, Each.Size), out Entry Older) && Older.File != Each.File) TryDelete(Older.File);

                    Known[(Each.Name, Each.Size)] = Each;
                }

                Key = Secret;
                Folder = Here;
            }

            private const string KeyFile = "key.dat";

            private static (string, byte[], List<Entry>) Scan()
            {
                try
                {
                    string Here = System.IO.Path.Combine(LocalFiles.AppDataFolder, "Headshots");

                    Directory.CreateDirectory(Here);

                    byte[] Secret = LoadKey(System.IO.Path.Combine(Here, KeyFile), out bool Made);
                    List<Entry> Found = new List<Entry>();

                    foreach (FileInfo Each in new DirectoryInfo(Here).EnumerateFiles())
                    {
                        if (Each.Name == KeyFile) continue;

                        string[] Parts = System.IO.Path.GetFileNameWithoutExtension(Each.Name).Split('_');

                        // Left over from an interrupted write, not ours, unused for long, or saved with a key that is gone: deleted
                        if (Made || Each.Extension != ".png" || Parts.Length != 3 || Parts[0].Length != 16 || !int.TryParse(Parts[1], out int Size)
                            || DateTime.UtcNow - Each.LastWriteTimeUtc > ForgetAfter)
                        {
                            TryDelete(Each.FullName);
                            continue;
                        }

                        Found.Add(new Entry { Name = Parts[0], Size = Size, Hash = Parts[2], File = Each.FullName, Checked = Each.LastWriteTimeUtc });
                    }

                    return (Here, Secret, Found);
                }
                catch (Exception x)
                {
                    Program.Logger.Error($"Saved headshots could not be read: {x.Message}");

                    return (null, null, null);
                }
            }

            /// <summary>The random key the file names are made with, kept encrypted for this Windows user (a new one if it is missing or unreadable).</summary>
            private static byte[] LoadKey(string File, out bool Made)
            {
                Made = false;

                try { return System.Security.Cryptography.ProtectedData.Unprotect(System.IO.File.ReadAllBytes(File), null, System.Security.Cryptography.DataProtectionScope.CurrentUser); }
                catch (Exception x) when (x is IOException || x is UnauthorizedAccessException || x is System.Security.Cryptography.CryptographicException) { }

                byte[] Secret = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

                System.IO.File.WriteAllBytes(File, System.Security.Cryptography.ProtectedData.Protect(Secret, null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
                Made = true;

                return Secret;
            }

            private static string NameOf(long User) => Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(Key, BitConverter.GetBytes(User)), 0, 8);

            private static string HashOf(string Link) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Link ?? string.Empty)), 0, 8);

            private static void TryDelete(string File)
            {
                try { System.IO.File.Delete(File); } catch (Exception) { }
            }
        }

        private static async Task LoadNames(long[] Users)
        {
            if (Users.Length == 0) return;

            Dictionary<long, string> Names = new Dictionary<long, string>();

            try
            {
                using (StringContent Body = new StringContent(new JObject { ["userIds"] = new JArray(Users), ["excludeBannedUsers"] = false }.ToString(Newtonsoft.Json.Formatting.None), Encoding.UTF8, "application/json"))
                using (HttpResponseMessage Response = await Http.Client.PostAsync("https://users.roblox.com/v1/users", Body))
                {
                    if (!Response.IsSuccessStatusCode) throw new HttpRequestException($"{(int)Response.StatusCode} {Response.ReasonPhrase}");

                    if (JObject.Parse(await Response.Content.ReadAsStringAsync())["data"] is JArray Data)
                        foreach (JToken Entry in Data)
                        {
                            string Name = Entry["displayName"]?.Value<string>();

                            if (!string.IsNullOrEmpty(Name)) Names[Entry["id"]?.Value<long>() ?? 0] = Name;
                        }
                }
            }
            catch (Exception x) when (x is HttpRequestException || x is TaskCanceledException || x is Newtonsoft.Json.JsonException)
            {
                Program.Logger.Error($"Failed to look up display names: {x.Message}");

                NamesAsked.ExceptWith(Users); // try again the next time their cards are shown

                return;
            }

            bool Changed = false;

            foreach (Account Named in AccountManager.ListedAccounts.ToArray())
                if (Named != null && Names.TryGetValue(Named.RobloxId, out string Name) && Named.DisplayName != Name)
                {
                    Named.DisplayName = Name;
                    Changed = true;
                }

            if (Changed) AccountManager.RequestSave();
        }
    }

    /// <summary>
    /// The text on an account card, from the account's display name, alias, username, the "Hide usernames" switch, description
    /// and last use, in that order. The parameter picks the line: Title, Subtitle or Tip.
    /// While usernames are hidden nothing that names the account is shown: the alias stands in, or a masked name.
    /// </summary>
    public sealed class AccountCardTextConverter : IMultiValueConverter
    {
        public static readonly AccountCardTextConverter Instance = new AccountCardTextConverter();

        public object Convert(object[] Values, Type TargetType, object Parameter, CultureInfo Culture)
        {
            string Text(int Index) => Values.Length > Index ? Values[Index] as string ?? string.Empty : string.Empty;

            string DisplayName = Text(0), Alias = Text(1), Username = Text(2), Description = Text(4);
            bool Hide = Values.Length > 3 && Values[3] is bool Flag && Flag;

            switch (Parameter as string)
            {
                case "Title":
                    if (!Hide) return DisplayName.Length > 0 ? DisplayName : Username;

                    return AccountManager.MaskedName(Username, Alias);

                case "Subtitle":
                    // With usernames hidden the alias is the title, so the line under it shows the description
                    // (on one line; the tooltip still has all of it).
                    if (Hide) return string.Join(" ", Description.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));

                    return Alias.Length > 0 ? Alias : "@" + Username;

                default:
                    List<string> Lines = new List<string>();

                    if (!Hide) Lines.Add("@" + Username);
                    if (Description.Trim().Length > 0) Lines.Add(Description.Trim().Length > 300 ? Description.Trim().Substring(0, 300) + "…" : Description.Trim());

                    if (Values.Length > 5 && RelativeTimeConverter.Instance.Convert(Values[5], typeof(string), null, Culture) is string Used && Used.Length > 0)
                        Lines.Add("Last used: " + Used.ToLower(Culture));

                    // What the yellow-to-red dot on the avatar means.
                    if (Values.Length > 5 && Values[5] is DateTime Last && !ReferenceEquals(AgingBrushConverter.Instance.Convert(Last, typeof(Brush), null, Culture), Brushes.Transparent))
                        Lines.Add("Not used for over 20 days. Its cookie expires if it is left unused.");

                    return Lines.Count > 0 ? string.Join("\n", Lines) : null;
            }
        }

        public object[] ConvertBack(object Value, Type[] TargetTypes, object Parameter, CultureInfo Culture) => throw new NotSupportedException();
    }

    /// <summary>Shows the presence dot on a card only while there is something to show, so its outline does not sit on the avatar of an offline account.</summary>
    public sealed class PresenceVisibilityConverter : IValueConverter
    {
        public static readonly PresenceVisibilityConverter Instance = new PresenceVisibilityConverter();

        public object Convert(object Value, Type TargetType, object Parameter, CultureInfo Culture) =>
            ReferenceEquals(PresenceBrushConverter.For(Value as UserWhereabouts), Brushes.Transparent) ? Visibility.Collapsed : Visibility.Visible;

        public object ConvertBack(object Value, Type TargetType, object Parameter, CultureInfo Culture) => throw new NotSupportedException();
    }
}
