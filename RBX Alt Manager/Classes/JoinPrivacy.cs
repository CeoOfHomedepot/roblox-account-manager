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
            public Dictionary<int, string> Needs = new Dictionary<int, string>(), OnlineNeeds = new Dictionary<int, string>(); // the choices Roblox lists for this account, with what each one takes; empty = not told

            /// <summary>True when the online status setting lets fewer people in than this choice needs.</summary>
            public bool OnlineTooNarrow(int Choice) => Online > Choice;

            /// <summary>Why Roblox would refuse this choice. Null when nothing it reported stands in the way.</summary>
            public string WhyNot(int Choice) => Why(Needs, Choice);

            /// <summary>What has to be done on Roblox before opening the online status up for this choice makes sense. Null when it is worth a try: "Inherited" can go away with it, and a mark the app does not know may be harmless.</summary>
            public string FirstNeeded(int Choice) => Firm(OnlineNeeds, Choice) ?? Firm(Needs, Choice);

            private static string Firm(Dictionary<int, string> Listed, int Choice) =>
                Listed.TryGetValue(Choice, out string Need) && Need is "ParentalConsent" or "ParentConsentInherited" or "VpcForFae" or "FacialAgeEstimation" or "IdVerification" or "ContentAgeRestrictionVerification" or "AgeCheckPending" or "ReadableButNotActionable" ? Why(Listed, Choice) : null;

            private static string Why(Dictionary<int, string> Listed, int Choice)
            {
                if (Listed.Count == 0) return null;
                if (!Listed.TryGetValue(Choice, out string Need)) return "Roblox does not offer this choice to this account. That can be because of its age or parental controls.";

                return Need switch
                {
                    null or "None" or "SelfUpdateSetting" => null,
                    "ParentalConsent" or "ParentConsentInherited" or "VpcForFae" => "Roblox wants a parent's permission before this account can use this choice. Ask for it in the privacy settings on the Roblox site.",
                    "FacialAgeEstimation" or "IdVerification" or "ContentAgeRestrictionVerification" => "Roblox wants an age check before this account can use this choice. Do it on the Roblox site, then try again.",
                    "AgeCheckPending" => "This account has an age check on Roblox that is not finished. Finish it on the Roblox site, then try again.",
                    "Inherited" => "Another privacy setting of this account does not allow this choice. Look at the privacy settings on the Roblox site.",
                    "ReadableButNotActionable" => "Roblox does not let this account change this setting.",
                    _ => $"Roblox wants something else first before this account can use this choice ({Need}). Look at the privacy settings on the Roblox site.",
                };
            }
        }

        public static State Parse(string Json)
        {
            if (!Tools.TryParseJson(Json ?? string.Empty, out JToken Data) || Data is not JObject Settings) return null;

            JObject Join = Settings[JoinSetting] as JObject, Online = Settings[OnlineSetting] as JObject;

            if (Join == null) return null;

            return new State
            {
                Join = Array.FindIndex(Choices, Each => Each.Join == Text(Join["currentValue"])),
                Online = Array.FindIndex(Choices, Each => Each.Online == Text(Online?["currentValue"])),
                Needs = Listed(Join, Each => Each.Join),
                OnlineNeeds = Listed(Online, Each => Each.Online),
            };
        }

        private static Dictionary<int, string> Listed(JObject Setting, Func<(string Join, string Online, string Label), string> Name)
        {
            var Found = new Dictionary<int, string>();

            foreach (JObject Option in (Setting?["options"] as JArray ?? new JArray()).OfType<JObject>())
            {
                string Value = Text((Option["option"] as JObject)?["optionValue"]);
                int Index = Array.FindIndex(Choices, Each => Name(Each) == Value);

                if (Index >= 0) Found[Index] = Text(Option["requirement"]);
            }

            return Found;
        }

        private static string Text(JToken Value) => Value?.Type == JTokenType.String ? Value.Value<string>() : null;

        /// <summary>Asks Roblox for the current settings. Null when it could not say.</summary>
        public static State Read(Account Target)
        {
            RestResponse Response = AccountManager.ApisClient.Execute(Request(Target, "/settings-and-options", Method.Get));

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
            AccountManager.ApisClient.Execute(Request(Target, string.Empty, Method.Post).AddHeader("X-CSRF-TOKEN", Token).AddJsonBody(new Dictionary<string, string> { [Setting] = Value }));

        // Asked for by the page with the account's settings, as in a browser
        private static RestRequest Request(Account Target, string Path, Method How) =>
            Target.MakeTrackedRequest("user-settings-api/v1/user-settings" + Path, How).AddHeader("Referer", "https://www.roblox.com/my/account");
    }
}
