using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// The Windows Firewall rule for phone control, and with "Team" for a team of several PCs (Nexus/TeamLink.cs). Without one, Windows asks by itself the first time the app listens, and
    /// its "Allow" lets the whole app be reached on any port. The rule made here is as narrow as it can be: this app, the
    /// one port, and only from the home network (or only from Tailscale's addresses, when that is chosen).
    ///
    /// Adding a rule needs an administrator, so Windows shows its own prompt for it; the app itself never runs as one.
    /// Only Windows' own netsh is started, by its full path, with the values given as they are: no shell and no script file
    /// that another program could change in between.
    /// </summary>
    internal static class PhoneFirewall
    {
        private static string Netsh => Path.Combine(Environment.SystemDirectory, "netsh.exe");

        /// <summary>The rule's name: no spaces, and different for each port and reach, so a changed setting is seen as not set up yet.</summary>
        internal static string RuleName(int Port, bool Anywhere, bool Team = false) => RuleName(Port, Anywhere, Environment.ProcessPath, Team);

        // Also different for each place the app runs from: a rule names the program, so one made for another copy does not count
        internal static string RuleName(int Port, bool Anywhere, string Program, bool Team = false) =>
            $"FlamsAccountManager{(Team ? "Team" : "Phone")}-{Port}-{(Anywhere ? "tailscale" : "home")}-{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes((Program ?? string.Empty).ToUpperInvariant())), 0, 4)}";

        /// <summary>What netsh is asked to add. Null when the app's own path can't be used in it.</summary>
        internal static string AddArguments(int Port, bool Anywhere, string Program, bool Team = false)
        {
            if (Port <= 1024 || Port > 65535 || string.IsNullOrEmpty(Program) || Program.IndexOfAny(new[] { '"', '%' }) >= 0 || !Path.IsPathFullyQualified(Program)) return null; // "%" too: Windows reads %NAME% in a rule's program as a variable

            // From Tailscale's own addresses on whatever kind of network Windows takes its adapter for; from the home network only where Windows knows it as private
            string From = Anywhere ? "profile=any remoteip=100.64.0.0/10" : "profile=private remoteip=LocalSubnet";

            return $"advfirewall firewall add rule name={RuleName(Port, Anywhere, Program, Team)} dir=in action=allow program=\"{Program}\" protocol=TCP localport={Port} {From}";
        }

        /// <summary>True when the rule for this port and reach is there. Asks Windows, which takes a moment: not for the interface's thread.</summary>
        public static bool Exists(int Port, bool Anywhere, bool Team = false)
        {
            try
            {
                using Process Asked = Process.Start(new ProcessStartInfo(Netsh, $"advfirewall firewall show rule name={RuleName(Port, Anywhere, Team)}") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, WorkingDirectory = Environment.SystemDirectory });

                if (Asked == null) return false;

                Asked.StandardOutput.ReadToEnd();

                if (!Asked.WaitForExit(10000)) { try { Asked.Kill(); } catch (InvalidOperationException) { } return false; }

                return Asked.ExitCode == 0; // 1 when no rule has the name
            }
            catch (Exception x) when (x is Win32Exception || x is InvalidOperationException || x is IOException) { return false; }
        }

        /// <summary>Adds the rule. Windows asks for an administrator first; false when that was refused or the rule could not be added.</summary>
        public static bool Add(int Port, bool Anywhere, bool Team = false)
        {
            string Arguments = AddArguments(Port, Anywhere, Environment.ProcessPath, Team);

            if (Arguments == null) return false;

            try
            {
                using Process Adding = Process.Start(new ProcessStartInfo(Netsh, Arguments) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Environment.SystemDirectory }); // never started in the app's own folder, which any program of the user's can write to

                if (Adding == null || !Adding.WaitForExit(30000)) return false;

                bool Added = Adding.ExitCode == 0;

                Program.Logger.Info(Added ? $"Added the Windows Firewall rule {RuleName(Port, Anywhere, Team)}" : $"Windows did not add the firewall rule (netsh ended with {Adding.ExitCode})");

                return Added;
            }
            catch (Win32Exception) { return false; } // the administrator prompt was refused
            catch (InvalidOperationException) { return false; }
        }
    }
}
