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

            if (Shown == null || Shown.UserID <= 0) return;

            long User = Shown.UserID;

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

            try
            {
                // 150x150 used to be asked for every card, about four times the pixels a 52-pixel card needs at normal scaling.
                var Found = await Thumbnails.GetUrls(Thumbnails.Headshots, Users, $"{Asked}x{Asked}");

                if (Found.Urls != null) Links = Found.Urls;
                else Program.Logger.Error($"Failed to look up avatar headshots: {Found.Error}");
            }
            catch (Exception x) when (x is HttpRequestException || x is TaskCanceledException || x is Newtonsoft.Json.JsonException)
            {
                Program.Logger.Error($"Failed to look up avatar headshots: {x.Message}");
            }

            await Task.WhenAll(Users.Select(User => LoadPicture(User, Links.TryGetValue(User, out string Link) ? Link : null, Pixels)));
        }

        private static async Task LoadPicture(long User, string Link, int Pixels)
        {
            Brush Picture = null;

            if (Link != null) // no link: Roblox is still drawing the headshot, or the account is gone
            {
                await Downloads.WaitAsync();

                try
                {
                    byte[] Bytes = await Http.Client.GetByteArrayAsync(Link);

                    Picture = await Task.Run(() => Decode(Bytes, Pixels));
                }
                catch (Exception) { } // a card without a picture still works
                finally { Downloads.Release(); }
            }

            Waiting.TryGetValue(User, out List<WeakReference<Shape>> Faces);
            Waiting.Remove(User);

            if (Picture == null) { Failed[User] = DateTime.UtcNow; return; } // asked again when a card for it next comes into view, after a pause

            // Full: the oldest quarter goes (the cards on screen keep theirs). Clearing everything made scrolling back fetch it all again.
            if (Pictures.Count >= MostPictures)
                while (Pictures.Count > MostPictures * 3 / 4 && PictureOrder.Count > 0)
                    Pictures.Remove(PictureOrder.Dequeue());

            if (!Pictures.ContainsKey(User)) PictureOrder.Enqueue(User);

            Pictures[User] = Picture;
            Failed.Remove(User);

            if (Faces != null)
                foreach (WeakReference<Shape> Reference in Faces)
                    if (Reference.TryGetTarget(out Shape Face) && GetAccount(Face)?.UserID == User) // the cell may show another account by now
                        Face.Fill = Picture;
        }

        // Decoded at the size it is drawn and frozen, so one brush serves every card of the account from any thread.
        private static Brush Decode(byte[] Bytes, int Pixels)
        {
            ImageBrush Brush = new ImageBrush(Thumbnails.Decode(Bytes, Pixels)) { Stretch = Stretch.UniformToFill };

            Brush.Freeze();

            return Brush;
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

            foreach (Account Named in AccountManager.AccountsList.ToArray())
                if (Named != null && Names.TryGetValue(Named.UserID, out string Name) && Named.DisplayName != Name)
                {
                    Named.DisplayName = Name;
                    Changed = true;
                }

            if (Changed) AccountManager.SaveAccounts();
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
            ReferenceEquals(PresenceBrushConverter.For(Value as UserPresence), Brushes.Transparent) ? Visibility.Collapsed : Visibility.Visible;

        public object ConvertBack(object Value, Type TargetType, object Parameter, CultureInfo Culture) => throw new NotSupportedException();
    }
}
