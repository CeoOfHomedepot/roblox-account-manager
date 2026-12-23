using Newtonsoft.Json.Linq;
using RestSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Who can join an account in games ("Show my current experience" on Roblox's privacy page). Roblox keeps it within the
    /// account's "who can see my online status" setting, and an OK answer to the change does not prove that it was applied,
    /// so the setting is read back after every change.
    /// </summary>
    public static class JoinPrivacy
    {
        public const string JoinSetting = "whoCanJoinMeInExperiences", OnlineSetting = "whoCanSeeMyOnlineStatus";

        /// <summary>The choices from the most people to nobody, in the order of the menu. The two settings spell them differently.</summary>
        public static readonly (string Join, string Online, string Label)[] Choices =
        {
            ("All", "AllUsers", "Everyone"),
            ("Followers", "FriendsFollowingAndFollowers", "Friends, followed, followers"),
            ("Following", "FriendsAndFollowing", "Friends, followed"),
            ("Friends", "Friends", "Friends"),
            ("TrustedFriends", "TrustedFriends", "Trusted friends"),
            ("NoOne", "NoOne", "No one"),
        };

        /// <summary>The message box; the tests put their own here.</summary>
        internal static Func<string, MessageBoxButtons, MessageBoxIcon, DialogResult> Show = (Text, Buttons, Icon) => MessageBox.Show(Text, "Account Manager", Buttons, Icon);

        /// <summary>What Roblox reports: places in <see cref="Choices"/>, -1 when it did not say.</summary>
        public sealed class State
        {
            public int Join = -1, Online = -1;
            public int[] Offered = Array.Empty<int>(); // the choices Roblox lets this account make (age, parental controls); empty = not told

            /// <summary>True when the online status setting lets fewer people in than this choice needs.</summary>
            public bool OnlineTooNarrow(int Choice) => Online > Choice;
        }

        public static State Parse(string Json)
        {
            if (!Utilities.TryParseJson(Json ?? string.Empty, out JToken Data) || Data is not JObject Settings) return null;

            JObject Join = Settings[JoinSetting] as JObject, Online = Settings[OnlineSetting] as JObject;

            if (Join == null) return null;

            return new State
            {
                Join = Array.FindIndex(Choices, Each => Each.Join == Text(Join["currentValue"])),
                Online = Array.FindIndex(Choices, Each => Each.Online == Text(Online?["currentValue"])),
                Offered = (Join["options"] as JArray ?? new JArray())
                    .Select(Option => Text(((Option as JObject)?["option"] as JObject)?["optionValue"]))
                    .Select(Value => Array.FindIndex(Choices, Each => Each.Join == Value))
                    .Where(Index => Index >= 0).ToArray(),
            };
        }

        private static string Text(JToken Value) => Value?.Type == JTokenType.String ? Value.Value<string>() : null;

        /// <summary>Asks Roblox for the current settings. Null when it could not say.</summary>
        public static State Read(Account Target)
        {
            RestResponse Response = AccountManager.ApisClient.Execute(Target.MakeRequest("user-settings-api/v1/user-settings/settings-and-options").AddHeader("Referer", "https://www.roblox.com/my/account"));

            return Response.IsSuccessful ? Parse(Response.Content) : null;
        }

        /// <summary>Reads until Roblox reports the choice; it can take a moment to show up. Gives the last answer otherwise.</summary>
        public static State ReadBack(Account Target, int Choice)
        {
            State Last = null;

            for (int Try = 0; Try < 3; Try++)
            {
                if (Try > 0) Thread.Sleep(1000);

                Last = Read(Target) ?? Last;

                if (Last?.Join == Choice) break;
            }

            return Last;
        }

        public static RestResponse Send(Account Target, string Token, string Setting, string Value) =>
            AccountManager.ApisClient.Execute(Target.MakeRequest("user-settings-api/v1/user-settings", Method.Post)
                .AddHeader("Referer", "https://www.roblox.com/my/account")
                .AddHeader("X-CSRF-TOKEN", Token)
                .AddJsonBody(new Dictionary<string, string> { [Setting] = Value }));
    }
}
