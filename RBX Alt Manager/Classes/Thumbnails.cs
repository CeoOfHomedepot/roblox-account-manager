using Newtonsoft.Json.Linq;
using RestSharp;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// thumbnails.roblox.com: the one client every picture lookup goes through, the list endpoints, and reading their
    /// standard answer ({"data":[{"targetId","state","imageUrl"}]}). The 50 ms batching of v1/batch stays in <see cref="GroupedLookups"/>.
    /// </summary>
    internal static class Thumbnails
    {
        public static readonly RestClient Client = CookieRotation.Client("https://thumbnails.roblox.com/");

        public const string GameIcons = "v1/games/icons?universeIds=";
        public const string PlaceIcons = "v1/places/gameicons?placeIds=";
        public const string Outfits = "v1/users/outfits?userOutfitIds=";
        public const string Headshots = "v1/users/avatar-headshot?userIds=";
        public const string Assets = "v1/assets?returnPolicy=PlaceHolder&assetIds=";

        /// <summary>
        /// A GET for the pictures of some ids. Endpoint ends with its id parameter (one of the constants above).
        /// Circular null leaves isCircular out (Roblox then draws it square, the same as false).
        /// </summary>
        public static RestRequest Request(string Endpoint, IEnumerable<long> Ids, string Size = "150x150", string Format = "Png", bool? Circular = false)
        {
            string Address = $"{Endpoint}{string.Join(",", Ids.Distinct())}&size={Size}&format={Format}";

            if (Circular.HasValue) Address += $"&isCircular={(Circular.Value ? "true" : "false")}";

            return new RestRequest(Address);
        }

        /// <summary>The "data" array of an answer, or null when it has none. Throws on a reply that is not JSON.</summary>
        public static JArray Data(string Content) => JObject.Parse(Content)?["data"] as JArray;

        /// <summary>Picture address by target id, for the entries that have one (a picture still being drawn has none yet).</summary>
        public static Dictionary<long, string> Urls(string Content)
        {
            Dictionary<long, string> Found = new Dictionary<long, string>();

            if (Data(Content) is JArray Entries)
                foreach (JToken Entry in Entries)
                {
                    string Url = Entry["imageUrl"]?.Value<string>();

                    if (!string.IsNullOrEmpty(Url)) Found[Entry["targetId"]?.Value<long>() ?? 0] = Url;
                }

            return Found;
        }

        /// <summary>
        /// Asks for the pictures of a list of ids in one request (the caller keeps it within the endpoint's limit).
        /// Urls is null and Error says why when Roblox could not be asked or did not answer; a reply that is not JSON throws.
        /// </summary>
        public static async Task<(Dictionary<long, string> Urls, string Error)> GetUrls(string Endpoint, IEnumerable<long> Ids, string Size = "150x150", string Format = "Png", CancellationToken Token = default)
        {
            RestResponse Response = await Client.ExecuteAsync(Request(Endpoint, Ids, Size, Format), Token).ConfigureAwait(false);

            Token.ThrowIfCancellationRequested();

            if (!Response.IsSuccessful) return (null, $"{(int)Response.StatusCode} {Response.ErrorMessage}");
            if (string.IsNullOrEmpty(Response.Content)) return (null, "empty reply");

            return (Urls(Response.Content), null);
        }

        /// <summary>Decodes a downloaded picture at the width it is drawn, and freezes it so any thread may draw it.</summary>
        public static BitmapImage Decode(byte[] Bytes, int Pixels)
        {
            BitmapImage Picture = new BitmapImage();

            using (MemoryStream Stream = new MemoryStream(Bytes))
            {
                Picture.BeginInit();
                Picture.CacheOption = BitmapCacheOption.OnLoad; // decode now, so neither the stream nor the downloaded bytes are kept
                Picture.DecodePixelWidth = Pixels;
                Picture.StreamSource = Stream;
                Picture.EndInit();
            }

            Picture.Freeze(); // made on a worker thread, drawn on the interface thread

            return Picture;
        }
    }
}
