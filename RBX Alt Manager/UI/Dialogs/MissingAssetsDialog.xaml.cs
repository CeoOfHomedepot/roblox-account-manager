using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Classes;
using RestSharp;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RBX_Alt_Manager.UI
{
    /// <summary>Lists the catalog items an outfit needs that the account does not own, with the option to buy each one.</summary>
    public partial class MissingAssetsDialog : Window
    {
        private sealed class AssetRow : INotifyPropertyChanged
        {
            public event PropertyChangedEventHandler PropertyChanged;

            private void Changed(string Property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(Property));

            private string _Name = "Loading...", _PriceText = string.Empty;
            private bool _CanBuy;
            private ImageSource _Image;

            public long Asset;
            public JObject Details;

            public string Name { get => _Name; set { _Name = value; Changed(nameof(Name)); } }
            public string PriceText { get => _PriceText; set { _PriceText = value; Changed(nameof(PriceText)); } }
            public bool CanBuy { get => _CanBuy; set { _CanBuy = value; Changed(nameof(CanBuy)); } }
            public ImageSource Image { get => _Image; set { _Image = value; Changed(nameof(Image)); } }
        }

        private readonly Account Buyer;
        private readonly List<AssetRow> Rows = new List<AssetRow>();
        private readonly CancellationTokenSource Cancel = new CancellationTokenSource();

        public MissingAssetsDialog(Account Buyer, params long[] Assets)
        {
            this.Buyer = Buyer;

            InitializeComponent();

            Icon = Ui.AppIcon;
            Heading.Text = "Missing assets for " + AccountManager.DisplayName(Buyer);

            foreach (long Id in Assets) Rows.Add(new AssetRow { Asset = Id });

            AssetList.ItemsSource = Rows;

            Loaded += async (s, e) =>
            {
                foreach (AssetRow Row in Rows.ToArray()) // closing the window empties the list
                    try { if (Cancel.IsCancellationRequested) return; await Load(Row); }
                    catch (OperationCanceledException) { return; }
                    catch (Exception x) { Row.Name = "Unknown"; Program.Logger.Error($"Could not load asset {Row.Asset}: {x.Message}"); }
            };
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);

            Cancel.Cancel(); // stop loading details and pictures nobody will see
            Cancel.Dispose();

            AssetList.ItemsSource = null;
            Rows.Clear();
        }

        /// <summary>Fills in one item. Throws when its details can't be asked for, or when the window closes.</summary>
        private async Task Load(AssetRow Row)
        {
            CancellationToken Token = Cancel.Token;

            for (int Try = 1; Row.Details == null && Try <= 8; Try++) // Roblox soon limits these requests
            {
                if (Try > 1) await Task.Delay(350 * (Try - 1), Token);

                Account Asking = Buyer.NeedsLogin && AccountManager.AnySignedIn is Account Other ? Other : Buyer; // it can be removed while this loads
                RestRequest Request = Asking.MakeRequest($"v2/assets/{Row.Asset}/details"); // its error about a damaged cookie doesn't quote the cookie, unlike .NET's own
                RestResponse Answer = await AccountManager.EconClient.ExecuteAsync(Request, Token);

                Token.ThrowIfCancellationRequested();

                if (Answer.IsSuccessful && Answer.Content.TryParseJson(out JObject Found)) Row.Details = Found;
            }

            long? Price = PriceOf(Row.Details);

            Row.Name = TextOf(Row.Details?["Name"]) ?? "Unknown";
            Row.PriceText = Price == null ? "Price: N/A" : Price == 0 ? "Price: Free" : $"Price: {Price}";
            Row.CanBuy = Price != null;

            if (Row.Details == null) return;

            try
            {
                string Address = await GroupedLookups.PictureLink(Row.Asset, "Asset").WaitAsync(Token); // empty while pictures are turned off

                if (!Uri.TryCreate(Address, UriKind.Absolute, out Uri Picture)) return;

                byte[] Bytes = await Http.Client.GetByteArrayAsync(Picture, Token);

                Row.Image = await Task.Run(() => Thumbnails.Decode(Bytes, 112), Token); // shown at 56, sharp up to twice that
            }
            catch (Exception x) when (!Token.IsCancellationRequested) { Program.Logger.Error($"Could not load the picture of asset {Row.Asset}: {x.Message}"); } // it can be bought without
        }

        private static string TextOf(JToken Value) => Value?.Type == JTokenType.String && ((string)Value).Length > 0 ? (string)Value : null;

        /// <summary>A whole number, or null for anything else Roblox may send in its place.</summary>
        private static long? NumberOf(JToken Value) => Value is JValue { Value: long Number } ? Number : null;

        /// <summary>What an item costs, or null when it is not for sale.</summary>
        private static long? PriceOf(JObject Details) =>
            Details?["IsForSale"] is JValue { Value: true } && NumberOf(Details["PriceInRobux"]) is long Price && Price >= 0 ? Price : null;

        private void Asset_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkContentElement)?.DataContext is AssetRow Row) Tools.OpenUrl($"https://www.roblox.com/catalog/{Row.Asset}/-");
        }

        /// <summary>Buys an item with the account's Robux, after asking. The request says what was shown, so Roblox refuses when the price or the seller changed since.</summary>
        private async void Buy_Click(object sender, RoutedEventArgs e)
        {
            const string Caption = "Purchase Asset";

            if (!((sender as FrameworkElement)?.DataContext is AssetRow Row) || !Row.CanBuy) return;

            void Failed(string Why, string Title = null) => MessageBox.Show($"Failed to purchase {Row.Name}{Why}", Title ?? Caption, MessageBoxButtons.OK, MessageBoxIcon.Error);

            const string Unsure = "\n\nThe purchase may still have gone through. Look at the account's inventory or transactions before trying again.";

            bool Bought = false;

            Row.CanBuy = false; // at once, so a second click can't buy it twice

            try
            {
                if (!(NumberOf(Row.Details?["ProductId"]) is long Product && Product > 0) || !(PriceOf(Row.Details) is long Price) || !(NumberOf((Row.Details["Creator"] as JObject)?["Id"]) is long Seller && Seller > 0))
                {
                    Failed(": Roblox did not say enough about it to buy it here");
                    return;
                }

                string For = Price == 0 ? "for free" : $"for {Price} Robux";

                if (!Questions.Ask($"Purchase {Row.Name}", $"Are you sure you want to purchase {Row.Name} {For}?", "This action is irreversible.", false)) return;

                string Token = null;

                if (!await Task.Run(() => Buyer.TryFetchToken(out Token))) { Failed($"\n\n{Token}"); return; }

                RestRequest Request = Buyer.MakeRequest($"v1/purchases/products/{Product}", Method.Post).AddHeader("X-CSRF-Token", Token).AddJsonBody(new { expectedCurrency = 1, expectedPrice = Price, expectedSellerId = Seller });
                RestResponse Answer = await AccountManager.EconClient.ExecuteAsync(Request); // once, and not stopped by closing the window: whether it was bought would not be known

                Program.Logger.Info($"Purchase of asset {Row.Asset} (product {Product}): {(int)Answer.StatusCode} {Answer.Content}");

                if (Answer.StatusCode == 0)
                    Failed($": Roblox did not answer ({Answer.ErrorMessage}).{Unsure}");
                else if (!Answer.IsSuccessful)
                    Failed($" [{Answer.StatusCode}]\n\n{Answer.Content}{((int)Answer.StatusCode >= 500 ? Unsure : null)}"); // a server in between can give up on a purchase that is still being made
                else
                {
                    if (!Answer.Content.TryParseJson(out JObject Reply) || Reply == null)
                    {
                        Failed($": Roblox's answer could not be read.{Unsure}");
                        return;
                    }

                    Bought = Reply["purchased"] is JValue { Value: true };

                    if (Bought) MessageBox.Show($"Successfully purchased {Row.Name} {For}", Caption, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    else Failed($": {TextOf(Reply["errorMsg"]) ?? "Roblox gave no reason"}", TextOf(Reply["title"]));
                }
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Purchase of asset {Row.Asset} failed: {x.Message}");
                Failed($": {x.Message}");
            }
            finally { Row.CanBuy = !Bought; }
        }
    }
}
