using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// One picture-and-name entry: a game, a favourite, a place of a universe or an outfit on the Servers page,
    /// a favourite or a preset in the launch panel, or a friend in the Join friend window.
    /// </summary>
    public sealed class ThumbTile : INotifyPropertyChanged
    {
        private string _Name, _Detail;
        private ImageSource _Image;

        public event PropertyChangedEventHandler PropertyChanged;

        /// <summary>The place id (games, favourites, places) or the outfit id.</summary>
        public long Id { get; set; }

        /// <summary>What the thumbnail is requested for: a universe, place or outfit id, depending on the list.</summary>
        public long ImageId { get; set; }

        public string Name { get => _Name; set { _Name = value; Changed(nameof(Name)); } }

        /// <summary>The small grey line under the name.</summary>
        public string Detail { get => _Detail; set { _Detail = value; Changed(nameof(Detail)); } }

        public long Playing { get; set; }
        public int LikeRatio { get; set; }

        public string PlayingText => Playing > 0 ? Playing.ToString("N0") : string.Empty;
        public string LikesText => LikeRatio > 0 ? $"{LikeRatio}%" : string.Empty;

        /// <summary>The tooltip of the row's button, where the row has one.</summary>
        public string Tip { get; set; }

        /// <summary>Set for favourites only.</summary>
        public FavoriteGame Favorite { get; set; }

        /// <summary>Set for launch presets only.</summary>
        public Classes.LaunchPreset Preset { get; set; }

        /// <summary>Set for friends only.</summary>
        public Classes.OnlineFriend Friend { get; set; }

        /// <summary>Filled in from another thread once the thumbnail has been downloaded.</summary>
        public ImageSource Image { get => _Image; set { _Image = value; Changed(nameof(Image)); } }

        private void Changed(string Property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(Property));
    }

    /// <summary>
    /// Downloads thumbnails for tiles. One request finds the picture addresses for up to 50 tiles, then the pictures are fetched
    /// a few at a time and decoded at the size they are drawn, so a page of results costs a few megabytes at most.
    /// The pictures belong to their tiles: when a list is cleared its pictures go with it.
    /// </summary>
    internal static class TileImages
    {
        public const string GameIcons = Thumbnails.GameIcons;
        public const string PlaceIcons = Thumbnails.PlaceIcons;
        public const string Outfits = Thumbnails.Outfits;
        public const string Headshots = Thumbnails.Headshots;

        private static readonly SemaphoreSlim Downloads = new SemaphoreSlim(6);

        public static async Task Load(IReadOnlyList<ThumbTile> Tiles, string Endpoint, int Pixels, CancellationToken Token)
        {
            if (Tiles.Count == 0 || AccountManager.General.Get<bool>("DisableImages")) return;

            try
            {
                for (int Start = 0; Start < Tiles.Count; Start += 50)
                {
                    List<ThumbTile> Chunk = Tiles.Skip(Start).Take(50).Where(Tile => Tile.Image == null && Tile.ImageId > 0).ToList();

                    if (Chunk.Count == 0) continue;

                    Dictionary<long, string> Urls = (await Thumbnails.GetUrls(Endpoint, Chunk.Select(Tile => Tile.ImageId), Token: Token).ConfigureAwait(false)).Urls;

                    if (Urls == null) continue;

                    await Task.WhenAll(Chunk.Select(Tile => Urls.TryGetValue(Tile.ImageId, out string Url) ? Fetch(Tile, Url, Pixels, Token) : Task.CompletedTask)).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception x) { Program.Logger.Error($"Failed to load thumbnails: {x.Message}"); }
        }

        private static async Task Fetch(ThumbTile Tile, string Url, int Pixels, CancellationToken Token)
        {
            await Downloads.WaitAsync(Token).ConfigureAwait(false);

            try
            {
                byte[] Bytes = await Http.Client.GetByteArrayAsync(Url, Token).ConfigureAwait(false);

                Tile.Image = Thumbnails.Decode(Bytes, Pixels);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { } // a tile without a picture still works
            finally { Downloads.Release(); }
        }
    }
}
