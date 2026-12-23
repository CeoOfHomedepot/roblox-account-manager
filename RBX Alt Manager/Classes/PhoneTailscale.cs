using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Asks Tailscale for this PC's name in the user's private network and a certificate for it that phones trust. With
    /// those the remote page opens without a warning and can be installed like an app.
    ///
    /// Only Tailscale's own program is started, by its full path under Program Files. It hands the certificate over
    /// directly, so its private key is never written to a file by this app, and it renews and keeps the certificate itself.
    /// </summary>
    internal static class PhoneTailscale
    {
        /// <summary>Where the user turns on certificates for their network.</summary>
        public const string AdminPage = "https://login.tailscale.com/admin/dns";

        private const int MostOutput = 256 * 1024;

        internal sealed class Answer
        {
            public string Name;                         // this PC's full name, when known
            public X509Certificate2 Certificate;        // with its key; null when there is none
            public X509Certificate2Collection Between;  // the certificates between it and the one phones know
            public bool HttpsOff;                       // the user still has to turn certificates on
            public bool Refused;                        // a certificate was asked for and not given: not to be asked again too soon
            public string Problem;                      // why there is no certificate, or null
        }

        private static string Exe => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");

        /// <summary>The certificate, or why there is none. Replaced by the tests.</summary>
        internal static Func<CancellationToken, Task<Answer>> Ask = AskNow;

        /// <summary>This PC's name, without asking for a certificate; null when Tailscale is not installed or signed in.</summary>
        public static async Task<string> FindName() => (await AskStatus(CancellationToken.None)).Name;

        private static async Task<Answer> AskNow(CancellationToken Cancel)
        {
            Answer Found = await AskStatus(Cancel);

            if (Found.Problem != null) return Found;

            (byte[] Pem, int Length, string Error) = await Run(Exe, $"cert --min-validity 720h --cert-file - --key-file - {Found.Name}", TimeSpan.FromMinutes(2), Cancel);

            try
            {
                if (Error != null)
                {
                    Found.Refused = true;
                    Found.Problem = "Tailscale did not give a certificate: " + Error;
                    return Found;
                }

                Read(Pem.AsMemory(0, Length), Found);
            }
            catch (Exception x) when (x is CryptographicException || x is ArgumentException) { Found.Problem = "Tailscale's certificate could not be read: " + x.Message; }
            finally { CryptographicOperations.ZeroMemory(Pem); }

            return Found;
        }

        private static async Task<Answer> AskStatus(CancellationToken Cancel)
        {
            if (!File.Exists(Exe)) return new Answer { Problem = "Tailscale was not found on this PC. Install it from tailscale.com and sign in." };

            (byte[] Text, int Length, string Error) = await Run(Exe, "status --json --peers=false", TimeSpan.FromSeconds(20), Cancel);

            if (Error != null) return new Answer { Problem = "Tailscale did not answer: " + Error };

            try { return ReadStatus(Text.AsMemory(0, Length)); }
            catch (Exception x) when (x is JsonException || x is InvalidOperationException) { return new Answer { Problem = "Tailscale's answer could not be read." }; }
        }

        internal static Answer ReadStatus(ReadOnlyMemory<byte> Text)
        {
            using JsonDocument All = JsonDocument.Parse(Text);
            JsonElement Root = All.RootElement;

            if (!Root.TryGetProperty("BackendState", out JsonElement State) || State.GetString() != "Running") return new Answer { Problem = "Tailscale is not connected on this PC. Open it and sign in." };

            string Name = Root.TryGetProperty("Self", out JsonElement Self) && Self.ValueKind == JsonValueKind.Object && Self.TryGetProperty("DNSName", out JsonElement Dns) ? Dns.GetString()?.TrimEnd('.').ToLowerInvariant() : null;

            if (!IsName(Name)) return new Answer { Problem = "Tailscale has no name for this PC. Turn on MagicDNS on Tailscale's DNS page." };

            bool Offered = false;

            if (Root.TryGetProperty("CertDomains", out JsonElement Domains) && Domains.ValueKind == JsonValueKind.Array)
                foreach (JsonElement Each in Domains.EnumerateArray()) Offered |= string.Equals(Each.GetString(), Name, StringComparison.OrdinalIgnoreCase);

            return Offered ? new Answer { Name = Name } : new Answer { Name = Name, HttpsOff = true, Problem = "One step left: turn on \"HTTPS Certificates\" on Tailscale's DNS page. This is noticed here by itself." };
        }

        /// <summary>Only a plain name in Tailscale's own domain is ever passed on or listened to.</summary>
        internal static bool IsName(string Name) => Name != null && Name.Length <= 200 && Regex.IsMatch(Name, @"\A[a-z0-9][a-z0-9-]{0,62}(\.[a-z0-9][a-z0-9-]{0,62}){1,4}\.ts\.net\z", RegexOptions.CultureInvariant);

        /// <summary>Takes the certificate, those after it and the key out of the text Tailscale gave.</summary>
        internal static void Read(ReadOnlyMemory<byte> Pem, Answer Into)
        {
            char[] Text = new char[Pem.Length];

            try
            {
                Encoding.ASCII.GetChars(Pem.Span, Text);

                X509Certificate2Collection All = new X509Certificate2Collection();

                All.ImportFromPem(Text);

                if (All.Count == 0) { Into.Problem = "Tailscale gave no certificate."; return; }

                All[0].Dispose(); // the PC's own; read again below, with its key
                All.RemoveAt(0);

                byte[] Packed;

                using (X509Certificate2 Own = X509Certificate2.CreateFromPem(Text, Text)) Packed = Own.Export(X509ContentType.Pkcs12);

                X509Certificate2 Ready;

                // Through PKCS#12, as with the app's own: Windows' TLS can't use a key that only exists in memory
                try { Ready = X509CertificateLoader.LoadPkcs12(Packed, null, X509KeyStorageFlags.DefaultKeySet); }
                finally { CryptographicOperations.ZeroMemory(Packed); }

                if (!Ready.HasPrivateKey || !Ready.MatchesHostname(Into.Name) || DateTime.Now >= Ready.NotAfter)
                {
                    Ready.Dispose();
                    foreach (X509Certificate2 Each in All) Each.Dispose();

                    Into.Problem = "Tailscale's certificate is not for this PC or has run out.";
                    return;
                }

                Into.Certificate = Ready;
                Into.Between = All;
            }
            finally { Array.Clear(Text); }
        }

        // What the program wrote, or why it failed. The caller wipes the bytes when they hold a key.
        private static async Task<(byte[] Output, int Length, string Error)> Run(string Program, string Arguments, TimeSpan Longest, CancellationToken Cancel)
        {
            byte[] Output = new byte[MostOutput];
            int Length = 0;

            using CancellationTokenSource Limit = CancellationTokenSource.CreateLinkedTokenSource(Cancel);

            Limit.CancelAfter(Longest);

            Process Asked = null;

            try
            {
                Asked = Process.Start(new ProcessStartInfo(Program, Arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Environment.SystemDirectory });

                // Reading what a program writes can't be interrupted on Windows, so a program that hangs is ended: that ends the reading
                using CancellationTokenRegistration Ending = Limit.Token.Register(Started => End((Process)Started), Asked);

                Task<string> Errors = Asked.StandardError.ReadToEndAsync();

                while (true)
                {
                    int Read = await Asked.StandardOutput.BaseStream.ReadAsync(Output.AsMemory(Length));

                    if (Read == 0) break;

                    Length += Read;

                    if (Length == Output.Length) throw new InvalidOperationException("its answer was too long");
                }

                string Error = await Errors;

                Limit.Token.ThrowIfCancellationRequested(); // ended by us, not by itself

                await Asked.WaitForExitAsync(Limit.Token);

                if (Asked.ExitCode == 0) return (Output, Length, null);

                Error = Error.Trim().Split('\n')[0].Trim();

                CryptographicOperations.ZeroMemory(Output);

                return (Output, 0, Error.Length == 0 ? $"it ended with {Asked.ExitCode}" : Error.Length > 160 ? Error.Substring(0, 160) : Error);
            }
            catch (Exception x) when (x is OperationCanceledException || x is InvalidOperationException || x is System.ComponentModel.Win32Exception || x is IOException)
            {
                CryptographicOperations.ZeroMemory(Output);

                if (Asked != null) End(Asked);

                Cancel.ThrowIfCancellationRequested();

                return (Output, 0, x is OperationCanceledException ? "it took too long" : x.Message);
            }
            finally { Asked?.Dispose(); }
        }

        private static void End(Process Running)
        {
            try { Running.Kill(); }
            catch (Exception x) when (x is InvalidOperationException || x is System.ComponentModel.Win32Exception) { } // ended already
        }
    }
}
