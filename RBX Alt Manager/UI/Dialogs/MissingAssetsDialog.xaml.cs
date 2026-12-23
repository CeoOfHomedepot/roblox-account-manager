using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Classes;
using RestSharp;
using System;
using System.Collections.Generic;
using System.ComponentModel;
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

            public long Id;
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

            foreach (long Id in Assets) Rows.Add(new AssetRow { Id = Id });

            AssetList.ItemsSource = Rows;

            Loaded += async (s, e) =>
            {
                foreach (AssetRow Row in Rows)
                    try { await Load(Row); }
                    catch (OperationCanceledException) { return; }
                    catch (Exception x) { Row.Name = "Unknown"; Program.Logger.Error($"Could not load asset {Row.Id}: {x.Message}"); }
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

        private async Task Load(AssetRow Row)
        {
            CancellationToken Token = Cancel.Token;

            for (int Attempt = 1; Attempt <= 8 && Row.Details == null; Attempt++) // the catalog rate-limits; back off a little more each time
            {
                RestRequest Request = new RestRequest($"v2/assets/{Row.Id}/details");

                Request.AddCookie(".ROBLOSECURITY", Buyer.SecurityToken ?? AccountManager.LastValidAccount?.SecurityToken ?? string.Empty, "/", ".roblox.com");

                RestResponse Response = await AccountManager.EconClient.ExecuteAsync(Request, Token);

                if (Response.IsSuccessful && Response.Content.TryParseJson(out JObject Parsed)) Row.Details = Parsed;
                else await Task.Delay(350 * Attempt, Token);
            }

            if (Row.Details == null)
            {
                Row.Name = "Unknown";
                Row.PriceText = "Price: N/A";

                return;
            }

            long Cost = Row.Details["IsForSale"]?.Value<bool>() == true ? Row.Details["PriceInRobux"]?.Value<long?>() ?? -1 : -1;

            Row.Name = Row.Details["Name"]?.Value<string>() ?? "Unknown";
            Row.PriceText = Cost == 0 ? "Price: Free" : Cost > 0 ? $"Price: {Cost}" : "Price: N/A";
            Row.CanBuy = Cost >= 0;

            string Picture = await Batch.GetImage(Row.Id, "Asset"); // empty when images are switched off

            Token.ThrowIfCancellationRequested();

            if (!string.IsNullOrEmpty(Picture) && Uri.TryCreate(Picture, UriKind.Absolute, out Uri Address))
            {
                BitmapImage Thumbnail = new BitmapImage();

                Thumbnail.BeginInit();
                Thumbnail.DecodePixelWidth = 112; // twice the 56px it is shown at, for high-DPI screens; never the full 150px+ original
                Thumbnail.UriSource = Address;
                Thumbnail.EndInit();

                Row.Image = Thumbnail;
            }
        }

        private void Asset_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkContentElement)?.DataContext is AssetRow Row) Utilities.OpenUrl($"https://www.roblox.com/catalog/{Row.Id}/-");
        }

        private async void Buy_Click(object sender, RoutedEventArgs e)
        {
            if (!((sender as FrameworkElement)?.DataContext is AssetRow Row) || Row.Details == null) return;

            JObject Asset = Row.Details;

            if (!Asset.ContainsKey("ProductId") || !Asset.ContainsKey("PriceInRobux") || !Asset.ContainsKey("Creator")) return;

            if (!Buyer.GetCSRFToken(out string CSRF) || !Utilities.YesNoPrompt($"Purchase {Row.Name}", $"Are you sure you want to purchase {Row.Name} for {Row.PriceText}?", "This action is irreversable.", false)) return;

            Row.CanBuy = false;

            RestRequest Request = new RestRequest($"v1/purchases/products/{Asset["ProductId"].Value<long>()}", Method.Post);

            Request.AddJsonBody(new { expectedCurrency = 1, expectedPrice = Asset["PriceInRobux"].Value<long?>() ?? 0, expectedSellerId = Asset["Creator"]["Id"].Value<long>() });
            Request.AddHeader("X-CSRF-Token", CSRF);
            Request.AddCookie(".ROBLOSECURITY", Buyer.SecurityToken, "/", ".roblox.com");

            RestResponse Response = await AccountManager.EconClient.ExecuteAsync(Request);

            Program.Logger.Info($"Attempting to purchase {Row.Id} (Product: {Asset["ProductId"]}): [{Response.StatusCode}] {Response.Content}");

            if (Response.IsSuccessful && Response.Content.TryParseJson(out JObject Result))
            {
                if (Result["purchased"]?.Value<bool>() == true)
                    MessageBox.Show($"Successfully purchased {Row.Name} for {Row.PriceText}", "Purchase Asset", MessageBoxButtons.OK, MessageBoxIcon.Information);
                else
                {
                    MessageBox.Show($"Failed to purchase {Row.Name}: {Result["errorMsg"]?.Value<string>()}", Result["title"]?.Value<string>() ?? "Purchase Asset", MessageBoxButtons.OK, MessageBoxIcon.Error);

                    Row.CanBuy = true;
                }
            }
            else
            {
                MessageBox.Show($"Failed to purchase {Row.Name} [{Response.StatusCode}]\n\n{Response.Content}", "Purchase Asset", MessageBoxButtons.OK, MessageBoxIcon.Error);

                Row.CanBuy = true;
            }
        }
    }
}
