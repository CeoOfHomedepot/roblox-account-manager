using Newtonsoft.Json;
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace RBX_Alt_Manager
{
    /// <summary>Small helpers that belong to no part of the app in particular.</summary>
    public static class Tools
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern int PostMessageW(nint Window, uint Message, nint First, nint Second);

        /// <summary>Leaves a message for a window without waiting for the window to handle it.</summary>
        public static bool Post(nint Window, uint Message, nint First, nint Second) => PostMessageW(Window, Message, First, Second) != 0;

        [DllImport("wininet.dll")]
        private static extern int InternetGetConnectedState(out uint Kind, uint Unused);

        /// <summary>Whether Windows thinks this PC is online. Instant: nothing is sent, so a connection that is up but does not work still counts.</summary>
        public static bool IsOnline() => InternetGetConnectedState(out _, 0) != 0;

        // Unknown members and text after the value are errors, so that what is accepted is really what was expected. Safe to share: it is never changed.
        private static readonly JsonSerializer StrictJson = JsonSerializer.Create(new JsonSerializerSettings { MissingMemberHandling = MissingMemberHandling.Error, CheckAdditionalContent = true });

        /// <summary>
        /// Reads JSON as a T. False (and nothing thrown) when it is not JSON, does not fit T or has something T does not know.
        /// The JSON word null does count, and gives null.
        /// </summary>
        public static bool TryParseJson<T>(this string Text, out T Result)
        {
            Result = default;

            if (string.IsNullOrWhiteSpace(Text)) return false; // Newtonsoft would read nothing as null

            try
            {
                using JsonTextReader Reader = new JsonTextReader(new StringReader(Text)) { ArrayPool = JsonCharPool.Instance }; // disposing it gives the borrowed buffer back

                Result = StrictJson.Deserialize<T>(Reader);

                return true;
            }
            catch (Exception x) when (x is JsonException || x is FormatException || x is OverflowException || x is InvalidCastException || x is ArgumentException)
            {
                Result = default;

                return false;
            }
        }

        /// <summary>Lends Newtonsoft's readers their character buffers from the shared pool instead of new arrays each time.</summary>
        private sealed class JsonCharPool : IArrayPool<char>
        {
            public static readonly JsonCharPool Instance = new JsonCharPool();

            public char[] Rent(int MinimumLength) => System.Buffers.ArrayPool<char>.Shared.Rent(MinimumLength);

            public void Return(char[] Array) => System.Buffers.ArrayPool<char>.Shared.Return(Array);
        }

        /// <summary>
        /// A short fixed name for a text, as 32 upper-case hex digits. Not for anything secret. Saved "don't ask again" answers are
        /// filed under it, so it must always give the same result.
        /// </summary>
        public static string MD5(string Text) => Convert.ToHexString(System.Security.Cryptography.MD5.HashData(Encoding.ASCII.GetBytes(Text ?? string.Empty)));

        /// <summary>Seconds since 1970 with the milliseconds as a fraction, like Luau's tick(). The time is taken as it is, without looking at its time zone.</summary>
        public static double ToRobloxTick(this DateTime Time) => Math.Floor((Time - DateTime.UnixEpoch).TotalMilliseconds) / 1000;

        /// <summary>
        /// Opens a link, file or folder with whatever Windows has registered for it.
        /// (Modern .NET no longer goes through the shell by default, so a bare Process.Start on a URL throws.)
        /// </summary>
        public static void OpenUrl(string Target)
        {
            ProcessStartInfo ByWindows = new ProcessStartInfo { FileName = Target, UseShellExecute = true };

            try { using (Process.Start(ByWindows)) { } } // none when a program that is already open takes it
            catch (Exception x) { Program.Logger.Error($"Failed to open {Target}: {x.Message}"); }
        }
    }
}
