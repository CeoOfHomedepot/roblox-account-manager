using Newtonsoft.Json;
using System.Collections.Generic;

namespace RBX_Alt_Manager
{
    /// <summary>What thumbnails.roblox.com answers when it is asked for pictures of players.</summary>
    public class PlayerPictures
    {
        [JsonProperty("data")] public List<PlayerPicture> Pictures { get; set; }
    }

    public class PlayerPicture
    {
        /// <summary>The <see cref="IdFor"/> it was asked for with. Only in answers from v1/batch.</summary>
        [JsonProperty("requestId")] public string AskedAs { get; set; }

        [JsonProperty("imageUrl")] public string Link { get; set; }

        private const string Size = "48x48", Format = "png";

        /// <summary>The name v1/batch gives its answer about a player token.</summary>
        public static string IdFor(string Token) => $"0:{Token}:AvatarHeadshot:{Size}:{Format}:regular";

        /// <summary>
        /// The question for v1/batch about someone in a server's player list. Roblox only gives a token for each player there,
        /// not who it is, so the picture is what a player is recognised by.
        /// </summary>
        public static object Question(string Token) =>
            new { requestId = IdFor(Token), type = "AvatarHeadShot", targetId = 0L, token = Token, format = Format, size = Size };
    }
}
