using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// Sets phone control up one question at a time: where the phone will be used, turning it on (with the Windows Firewall
    /// rule), the trusted address from Tailscale, and pairing a phone. Each step says what is about to happen and waits by
    /// itself for things done elsewhere (Tailscale being installed, its certificates being turned on). Steps that are done
    /// already are passed over, so the same window serves for changing the setup later.
    /// </summary>
    public partial class PhoneSetupDialog : Window
    {
        internal enum Page { Where, TurnOn, Trusted, Phone, Done }

        private const string Title_ = "Phone control", TailscaleDownload = "https://tailscale.com/download";

        private readonly DispatcherTimer Clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        private Page Now;
        private bool Working;         // a step is being carried out: the buttons wait
        private bool TailscaleReady, TailscaleAsked;
        private string TailscaleName; // this PC's name in Tailscale, once known
        private bool WallMissing;     // Windows did not add the firewall rule
        private bool TrustedBegun;    // the trusted address is wanted: chosen here, or before
        private bool TrustedWaited;   // this window is waiting for it, and goes on by itself when it is there
        private bool Gone;            // the window was closed: what was still under way stops there
        private readonly string AddressBefore; // what paired phones use, when this window opened
        private string Added;         // the phone that was paired here

        internal PhoneSetupDialog()
        {
            InitializeComponent();

            PhoneControl.LookTrusted(out TrustedBegun, out _, out _, out _);
            AddressBefore = PhoneControl.Address;

            if (PhoneControl.HasSetup) (PhoneControl.Anywhere ? Far : Home).IsChecked = true;

            Clock.Tick += (s, e) => Look();
            PhoneControl.Changed += OnChanged;

            Closing += (s, e) => e.Cancel = Working; // not in the middle of a step: Windows' own prompt may be up

            Closed += (s, e) =>
            {
                Gone = true;
                Clock.Stop();
                PhoneControl.Changed -= OnChanged;
            };

            Go(Page.Where);
        }

        private void OnChanged() => Ui.Post(() => { if (IsVisible) Draw(); });

        private bool Anywhere => Far.IsChecked == true;

        private List<Page> Pages => Anywhere ? new List<Page> { Page.Where, Page.TurnOn, Page.Trusted, Page.Phone } : new List<Page> { Page.Where, Page.TurnOn, Page.Phone };

        internal void Go(Page To)
        {
            if (Gone) return;

            Now = To;

            if (To == Page.Where && Anywhere) CheckTailscale();

            Clock.Stop();

            if (To == Page.Where || To == Page.Trusted) Clock.Start(); // things done outside the app are noticed by looking again

            Draw();
        }

        // What the timer does: looks again at what the user may have done elsewhere meanwhile
        private void Look()
        {
            if (Working) return;

            if (Now == Page.Where && Anywhere && !TailscaleReady) CheckTailscale();
            else if (Now == Page.Trusted && TrustedBegun)
            {
                PhoneControl.LookTrusted(out _, out string Name, out _, out bool NeedsSwitch);

                if (Name == null && NeedsSwitch) PhoneControl.LookAgainForName(); // now, instead of at its own slower pace
            }
        }

        private async void CheckTailscale()
        {
            string Name = null;

            try { Name = await Task.Run(PhoneTailscale.FindName); }
            catch (Exception x) { Program.Logger.Error($"Phone control: asking Tailscale failed: {x.Message}"); }

            TailscaleAsked = true;
            TailscaleReady = Name != null;
            TailscaleName = Name ?? TailscaleName;

            if (!Gone) Draw();
        }

        // Phones paired before use the address the page had then; false when there are none or it is still the same
        private bool PhonesNeedPairing => AddressBefore != null && PhoneControl.Address is string Address && Address != AddressBefore && PhoneControl.Phones().Count > (Added == null ? 0 : 1);


        private void Reach_Changed(object sender, RoutedEventArgs e)
        {
            if (Now != Page.Where) return;

            if (Anywhere && !TailscaleReady) CheckTailscale();

            Draw();
        }

        private void Say(string Text)
        {
            NoteText.Text = Text ?? string.Empty;
            Note.Visibility = string.IsNullOrEmpty(Text) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void Buttons(string Main, bool MainOn = true, string Second = null)
        {
            Next.Content = Main;
            Next.IsEnabled = MainOn && !Working;
            Other.Content = Second ?? string.Empty;
            Other.Visibility = Second == null ? Visibility.Collapsed : Visibility.Visible;
            Other.IsEnabled = !Working;
            Back.IsEnabled = Leave.IsEnabled = Where.IsEnabled = !Working;
            Back.Visibility = Now == Page.Where || Now == Page.Done ? Visibility.Hidden : Visibility.Visible;
            Busy.Visibility = Working ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>Shows the step that is on, from what is true right now.</summary>
        private void Draw()
        {
            if (Gone) return;

            List<Page> All = Pages;

            Step.Text = Now == Page.Done ? "Done" : $"Step {All.IndexOf(Now) + 1} of {All.Count}";
            Where.Visibility = Now == Page.Where ? Visibility.Visible : Visibility.Collapsed;
            Leave.Content = Now == Page.Done ? "Close" : "Cancel";
            Leave.Visibility = Now == Page.Done ? Visibility.Collapsed : Visibility.Visible;

            switch (Now)
            {
                case Page.Where:
                    Heading.Text = "Where do you want to use your phone?";
                    About.Text = "You can change this later.";

                    if (!Anywhere) Say(null);
                    else if (TailscaleReady) Say("Tailscale is ready on this PC.");
                    else if (!TailscaleAsked) Say("Looking for Tailscale on this PC...");
                    else Say("Tailscale is not ready on this PC yet. Install it, sign in, and this window continues by itself. Put Tailscale on your phone too, with the same account.");

                    Buttons("Continue", Home.IsChecked == true || (Anywhere && TailscaleReady), Anywhere && TailscaleAsked && !TailscaleReady ? "Get Tailscale" : null);
                    break;

                case Page.TurnOn:
                    bool Change = PhoneControl.Running && !WallMissing;

                    Heading.Text = Change ? "Apply the change" : "Turn it on";
                    About.Text = "Windows will ask for permission once, so your phone can get through its firewall. It is opened for this app only, on one port, and only from " + (Anywhere ? "Tailscale." : "your home network.") + " Choose Yes when it asks.";

                    string Problem = PhoneControl.Running ? null : PhoneControl.Problem;

                    if (Working) Say("One moment...");
                    else if (Problem != null) Say(Problem);
                    else if (WallMissing) Say("It is on, but Windows did not add the firewall rule. Windows may ask in its own way when your phone connects: choose Allow there. Or go back and try again.");
                    else Say(null);

                    Buttons(Problem != null ? "Try again" : WallMissing ? "Continue" : Change ? "Apply" : "Turn on");
                    break;

                case Page.Trusted:
                    PhoneControl.LookTrusted(out _, out string Name, out string Why, out bool NeedsSwitch);

                    Heading.Text = "Skip the warning, and get an app icon";
                    About.Text = "Tailscale can give this PC a trusted address. Your phone then opens the page without a security warning and can install it like an app, with its own icon.\n\nFor that, this PC's Tailscale name" + (TailscaleName == null ? string.Empty : $" ({TailscaleName})") + " is put on a public list of certificates. Anyone can see that the name exists; only your own Tailscale devices can reach it.";

                    if (Name != null)
                    {
                        Say("The trusted address is ready.");
                        Buttons("Continue", true, "Turn off");
                    }
                    else if (!TrustedBegun)
                    {
                        Say(null);
                        Buttons("Set it up", true, "Skip");
                    }
                    else if (NeedsSwitch)
                    {
                        Say("One thing to do on Tailscale's website:\n\n1. Choose \"Open Tailscale's page\" below and sign in.\n2. Under \"HTTPS Certificates\", choose \"Enable HTTPS\".\n\nThis window continues by itself once that is done.");
                        Buttons("Open Tailscale's page", true, "Skip for now");
                    }
                    else if (Why != null)
                    {
                        Say(Why);
                        Buttons("Try again", true, "Skip for now");
                    }
                    else
                    {
                        Say("Asking Tailscale for a certificate. The first time can take a minute...");
                        Buttons("Continue", false, "Skip for now");
                        Busy.Visibility = Visibility.Visible;
                    }

                    break;

                case Page.Phone:
                    PhoneControl.LookTrusted(out _, out string Trusted, out _, out _);

                    Heading.Text = "Add your phone";
                    About.Text = (Anywhere ? "1. On your phone, open Tailscale and make sure it is on.\n" : "1. Connect your phone to the same Wi-Fi as this PC.\n") +
                        "2. Open the phone's camera and scan the code on the next screen.\n" +
                        "3. Your phone and this PC then show a number. If it is the same on both, choose Allow here." +
                        (Anywhere && Trusted != null ? string.Empty : "\n\nThe first time, your phone warns that the connection is not private. That is expected here: choose Advanced (or Show details), then continue to the page.") +
                        (PhonesNeedPairing ? "\n\nThe page's address has changed, so phones that were paired before have to scan a new code once as well." : string.Empty);

                    Say(null);
                    Buttons("Show the code", PhoneControl.Running, "Skip");
                    break;

                case Page.Done:
                    PhoneControl.LookTrusted(out _, out string Ready, out _, out _);

                    Heading.Text = Added != null ? $"{Added} is paired" : "Phone control is set up";
                    About.Text = (Added == null ? "No phone was added this time. Add one from Settings whenever you like." :
                        Anywhere && Ready != null ? "On the phone, tap \"Install as an app\" at the bottom of the page, or \"Add to Home Screen\" in the browser's menu. It then has its own icon and opens full screen." :
                        "On the phone, add the page to the home screen from the browser's menu, so it is easy to find again.") +
                        (PhonesNeedPairing ? "\n\nThe page's address has changed. Phones that were paired before have to scan a new code once: choose \"Add a phone\" in Settings." : string.Empty) +
                        "\n\nPhones are listed in Settings, where each can be removed at any time.";

                    Say(null);
                    Buttons("Finish");
                    break;
            }

            // A step that waited for something outside the app goes on by itself
            if (Now == Page.Trusted && TrustedWaited && !Working)
            {
                PhoneControl.LookTrusted(out _, out string Got, out _, out _);

                if (Got == null) return;

                TrustedWaited = false; // once: coming back to this step shows it as ready
                Go(Page.Phone);
            }
        }

        private async void Next_Click(object sender, RoutedEventArgs e)
        {
            if (Working) return;

            try { await Forward(); }
            catch (Exception x)
            {
                Program.Logger.Error($"Phone control: the setup step failed: {x}");

                if (!Gone) { Draw(); Say("That did not work: " + x.Message); }
            }
        }

        /// <summary>Shows that something is being done until it is; the buttons wait meanwhile.</summary>
        private async Task<bool> WhileWorking(Func<Task<bool>> Step)
        {
            Working = true;

            try
            {
                Draw();

                return await Step();
            }
            finally { Working = false; }
        }

        private async Task Forward()
        {
            switch (Now)
            {
                case Page.Where:
                    // Nothing to do when it runs this way already, with its firewall rule
                    bool Far = Anywhere, Same = PhoneControl.Running && PhoneControl.Anywhere == Far;
                    int Port = PhoneControl.Port;

                    if (Same)
                    {
                        bool There = await WhileWorking(() => Task.Run(() => PhoneFirewall.Exists(Port, Far)));

                        if (Gone) return;

                        if (There) { Go(Far ? Page.Trusted : Page.Phone); return; }
                    }

                    WallMissing = false;
                    Go(Page.TurnOn);
                    break;

                case Page.TurnOn:
                    if (WallMissing && PhoneControl.Running) { Go(Anywhere ? Page.Trusted : Page.Phone); return; }

                    await TurnOn();
                    break;

                case Page.Trusted:
                    PhoneControl.LookTrusted(out _, out string Name, out _, out bool NeedsSwitch);

                    if (Name != null) { Go(Page.Phone); return; }

                    if (TrustedBegun && NeedsSwitch)
                    {
                        Open(PhoneTailscale.AdminPage);

                        TrustedWaited = true;
                        PhoneControl.LookAgainForName();
                        Draw();
                        return;
                    }

                    TrustedBegun = TrustedWaited = true;
                    PhoneControl.SetTrusted(true); // also asks again at once
                    Draw();
                    break;

                case Page.Phone:
                    Added = PhonePairDialog.Ask(this) ?? Added;

                    if (Added != null) Go(Page.Done);
                    break;

                case Page.Done:
                    DialogResult = true;
                    break;
            }
        }

        private async Task TurnOn()
        {
            bool Far = Anywhere, Wall = await WhileWorking(() => SwitchOn(Far));

            if (Gone) return;

            WallMissing = PhoneControl.Supported && !Wall;

            if (PhoneControl.Running && !WallMissing) Go(Far ? Page.Trusted : Page.Phone);
            else Draw();
        }

        /// <summary>Turns it on. True when Windows' firewall lets phones through.</summary>
        private static async Task<bool> SwitchOn(bool Far)
        {
            static Task<bool> Open(int Port, bool Far) => Task.Run(() => PhoneFirewall.Exists(Port, Far) || PhoneFirewall.Add(Port, Far));

            int Port = PhoneControl.Port;
            bool Wall = false;

            try
            {
                // The rule first, so Windows has no reason to ask in its own, wider way once the app listens
                if (PhoneControl.Supported) Wall = await Open(Port, Far);

                PhoneControl.SetAnywhere(Far);
                PhoneControl.SetOn(true);

                // It may have had to take another port than the rule was made for
                if (PhoneControl.Running && PhoneControl.Port != Port) Wall = await Open(PhoneControl.Port, Far);
            }
            catch (Exception x) { Program.Logger.Error($"Phone control: turning it on failed: {x}"); }

            return Wall;
        }

        private void Other_Click(object sender, RoutedEventArgs e)
        {
            if (Working) return;

            switch (Now)
            {
                case Page.Where: Open(TailscaleDownload); break;
                case Page.Trusted:
                    PhoneControl.LookTrusted(out _, out string Name, out _, out _);

                    if (Name == null) { TrustedWaited = false; Go(Page.Phone); break; } // skipped; what was begun goes on in the background and is used once it is there

                    if (!MessageBox.Ask("The page goes back to this PC's plain address: phones warn once again and have to be paired once more, and the app installed on a phone stops working until this is turned on again.", Title_, "Turn off the trusted address?", "Turn off", "Cancel", MessageBoxIcon.Warning)) break;

                    TrustedBegun = TrustedWaited = false;
                    PhoneControl.SetTrusted(false);
                    Draw();
                    break;
                case Page.Phone: Go(Page.Done); break;
            }
        }

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            if (Working) return;

            List<Page> All = Pages;
            int At = All.IndexOf(Now);

            if (At > 0) Go(All[At - 1]);
        }

        private void Open(string Address)
        {
            try { Process.Start(new ProcessStartInfo(Address) { UseShellExecute = true })?.Dispose(); }
            catch (System.ComponentModel.Win32Exception) { MessageBox.Show("Open this page in your browser:\n\n" + Address, Title_, MessageBoxButtons.OK, MessageBoxIcon.Information); }
        }

        /// <summary>Walks the user through setting phone control up, or changing how it is set up.</summary>
        public static void Run(Window Owner) => new PhoneSetupDialog { Owner = Owner }.ShowDialog();
    }
}
