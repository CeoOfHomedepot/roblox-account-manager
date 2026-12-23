using System;
using System.Collections.Generic;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>Reads the username:password lines pasted into "From user:pass list".</summary>
    public static class LoginCombo
    {
        /// <summary>
        /// One entry per line that holds a combo. The password ends at the first space, so a note after it is dropped:
        /// "Name:Pass (Main)" gives Name and Pass. This also means a password containing a space cannot be imported this way.
        /// </summary>
        public static List<(string Username, string Password)> ParseList(string Text)
        {
            var Combos = new List<(string Username, string Password)>();

            foreach (string Line in Text.Split('\n'))
            {
                int Colon = Line.IndexOf(':');

                if (Colon < 0) continue;

                string Password = Line.Substring(Colon + 1).Trim();
                int End = Password.AsSpan().IndexOfAny(" \t\u00A0"); // \u00A0: the space that text copied from a web page often has

                Combos.Add((Line.Substring(0, Colon).Trim(), End < 0 ? Password : Password.Substring(0, End)));
            }

            return Combos;
        }
    }
}
