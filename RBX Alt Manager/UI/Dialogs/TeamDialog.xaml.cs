using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Nexus;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace RBX_Alt_Manager.UI
{
    /// <summary>
    /// Several PCs as one team (Nexus/TeamLink.cs): making this the main PC, letting others in one by one, or joining another.
    /// Closing the window ends the code that is out and turns a PC that waits away.
    /// </summary>
    public partial class TeamDialog : Window
    {
        private enum Step { Overview, Code, Allow, Type, Wait }

        private readonly DispatcherTimer Clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private Step Now = Step.Overview;
        private long CodeUntil; // Environment.TickCount64: the PC's clock can be set meanwhile
        private string Asking;  // the number of the PC that waits to be allowed
        private bool Filling, WallThere = true;
        private string WallChecked;
        private string Said; // what Fill wrote last: it goes when it is not so any more

        public TeamDialog()
        {
            InitializeComponent();

            Clock.Tick += (s, e) => Tick();
            TeamLink.Changed += OnChanged;

            Closed += (s, e) =>
            {
                Clock.Stop();
                TeamLink.Changed -= OnChanged;
                TeamLink.EndJoining();
                TeamLink.StopJoining();
            };

            // Hidden along with the main window ("Keep running when the window is closed"), it would leave the code working unseen
            IsVisibleChanged += (s, e) => { if (!IsVisible) Ui.Post(() => { if (Application.Current?.MainWindow?.IsVisible == false) Close(); }); };

            Show(Step.Overview);
            Clock.Start();
        }

        private void OnChanged() => Ui.Post(() =>
        {
            if (!IsVisible) return;

            if (Now is Step.Code or Step.Allow && TeamLink.Waiting(out _, out _, out string Number)) { if (Number != Asking) Show(Step.Allow); }
            else if (Now == Step.Allow) Show(Step.Overview, "That PC does not wait any more.");
            else if (Now == Step.Overview) Show(Step.Overview, State.Text);
        });

        private void Tick()
        {
            if (Now == Step.Overview) { Fill(); return; }
            if (Now == Step.Allow && !TeamLink.Waiting(out _, out _, out _)) { Show(Step.Overview, "That PC does not wait any more."); return; }
            if (Now != Step.Code) return;

            long Left = (CodeUntil - Environment.TickCount64) / 1000;

            if (Left <= 0) Show(Step.Overview, "The code ran out. Choose Add a PC for a new one.");
            else if (!TeamLink.IsCodeOut) Show(Step.Overview, "The code does not work any more. Choose Add a PC for a new one."); // Account Control stopped, or whoever used it gave up at once
            else CodeState.Text = $"On the other PC, open Account Control, Teamwork, Several PCs, and choose Join a team. The code works once, for another {Left / 60}:{Left % 60:00}.";
        }

        private void Show(Step Next, string Text = "")
        {
            TeamRole Role = TeamLink.Role;
            Visibility If(bool Is) => Is ? Visibility.Visible : Visibility.Collapsed;

            Now = Next;
            State.Text = Text;
            State.Visibility = If(Text.Length > 0);

            NonePart.Visibility = If(Next == Step.Overview && Role == TeamRole.None);
            MainPart.Visibility = If(Next == Step.Overview && Role == TeamRole.Main);
            CodePart.Visibility = Copy.Visibility = If(Next == Step.Code);
            JoinPart.Visibility = Ask.Visibility = If(Next == Step.Type);
            NumberPart.Visibility = If(Next is Step.Allow or Step.Wait);
            Permit.Visibility = Deny.Visibility = If(Next == Step.Allow);
            Back.Visibility = If(Next is Step.Code or Step.Type or Step.Wait);
            Add.Visibility = If(Next == Step.Overview && Role == TeamRole.Main);
            Quit.Visibility = If(Next == Step.Overview && Role != TeamRole.None);
            Quit.Content = Role == TeamRole.Main ? "End the team" : "Leave the team";

            Heading.Text = Next switch { Step.Code => "Add a PC", Step.Allow => "Allow this PC?", Step.Type => "Join a team", Step.Wait => "Waiting for the main PC", _ => "Several PCs as one team" };
            About.Text = Next switch
            {
                Step.Code => "Copy this to the other PC, or type it in there.",
                Step.Allow => "It has the code and asks to join.",
                Step.Type => "At the main PC, open this window and choose Add a PC. Then paste or type its code here.",
                Step.Wait => "Allow this PC there. It shows this number too.",
                _ => Role switch
                {
                    TeamRole.Main => "This is the main PC. The accounts of the PCs below work together with yours, as if they were all here.",
                    TeamRole.Member => $"This PC is part of the team of {TeamLink.MainName}. Your scripts share locks, values, channels and jobs with the accounts there, and the main PC can launch and close the accounts here that other accounts can use.\n\nScripts here need the current Nexus.lua: click Get Nexus.lua on the Settings tab and use that file from now on.",
                    _ => "Accounts on two or more PCs can share locks, values, channels and jobs. One PC is the main one, the others join it. No cookie or password leaves a PC, and none can run scripts on another.",
                },
            };

            if (Next == Step.Overview) Fill();

            if (Next != Step.Allow) Asking = null;
            else if (TeamLink.Waiting(out string Name, out string From, out string Shown))
            {
                Asking = Shown;
                Who.Text = $"{Name}, at {From}";
                Number.Text = Shown;
                NumberHint.Text = "Allow it only if this is your PC and it shows the same number. If the number differs, or you did not type the code in just now, choose Don't allow.";
                Activate();
            }

            if (Next == Step.Wait)
            {
                Who.Text = string.Empty;
                Number.Text = "…";
                NumberHint.Text = string.Empty;
            }
        }

        private void Say(string Text)
        {
            State.Text = Said = Text;
            State.Visibility = Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void Fill()
        {
            if (State.Text == Said) Say("");

            if (TeamLink.Role == TeamRole.Member)
            {
                Say(TeamLink.IsConnected ? $"Connected to {TeamLink.MainName}." : TeamLink.Problem ?? (NexusServer.Running ? "Connecting…" : "It connects when Account Control is started."));
                return;
            }

            if (TeamLink.Role != TeamRole.Main)
            {
                if (State.Text.Length == 0 && TeamLink.Problem is string Why) Say(Why);
                return;
            }

            List<(string Id, string Name, bool Connected, int Accounts, DateTime LastSeen)> Pcs = TeamLink.Pcs();

            Filling = true;
            Reach.SelectedIndex = TeamLink.Anywhere ? 1 : 0;
            Filling = false;

            Empty.Visibility = Pcs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Add.IsEnabled = TeamLink.Port > 0 && Pcs.Count < TeamLink.MaxPcs;

            // The same rows stay while the PCs do, so the keyboard stays where it is
            if (Rows.Children.Count != Pcs.Count) Rows.Children.Clear();

            for (int i = 0; i < Pcs.Count; i++)
            {
                (string Id, string Name, bool Connected, int Accounts, DateTime LastSeen) = Pcs[i];

                if (i < Rows.Children.Count && (string)((FrameworkElement)Rows.Children[i]).Tag != Id) Rows.Children.RemoveRange(i, Rows.Children.Count - i);
                if (i >= Rows.Children.Count) Rows.Children.Add(MakeRow(Id, Name));

                StackPanel Words = (StackPanel)((DockPanel)Rows.Children[i]).Children[1];

                ((TextBlock)Words.Children[0]).Text = Name;
                ((TextBlock)Words.Children[1]).Text = $"{(Connected ? "Connected" : $"Not connected, last seen {LastSeen.ToLocalTime():g}")}  ·  {Accounts} account{(Accounts == 1 ? "" : "s")}";
            }

            if (TeamLink.Port == 0) Say(TeamLink.Problem ?? "Start Account Control to let the other PCs connect.");

            CheckWall();
        }

        private DockPanel MakeRow(string Id, string Name)
        {
            DockPanel Row = new DockPanel { Margin = new Thickness(0, 6, 0, 6), Tag = Id };
            Button Remove = new Button { Content = "Remove", VerticalAlignment = VerticalAlignment.Center };
            StackPanel Words = new StackPanel();

            System.Windows.Automation.AutomationProperties.SetName(Remove, $"Remove {Name}");

            Remove.Click += (s, e) =>
            {
                if (MessageBox.Show($"Take {Name} out of the team? Its accounts are freed, and it needs a new code to come back.", "Several PCs", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != RBX_Alt_Manager.DialogResult.Yes) return;

                Task.Run(() => TeamLink.Remove(Id));
            };

            Words.Children.Add(new TextBlock());
            Words.Children.Add(new TextBlock { Style = (Style)FindResource("Hint") });

            DockPanel.SetDock(Remove, Dock.Right);
            Row.Children.Add(Remove);
            Row.Children.Add(Words);

            return Row;
        }

        // Whether Windows lets the others in. Asked once for each port and way, off this thread: it takes a moment
        private void CheckWall()
        {
            int Port = TeamLink.Port;
            bool Anywhere = TeamLink.Anywhere;
            string Rule = Port == 0 ? null : PhoneFirewall.RuleName(Port, Anywhere, true);

            WallRow.Visibility = Rule != null && !WallThere ? Visibility.Visible : Visibility.Collapsed;

            if (Rule == null || Rule == WallChecked) return;

            WallChecked = Rule;
            WallThere = true;

            Task.Run(() => PhoneFirewall.Exists(Port, Anywhere, true)).ContinueWith(Found => Ui.Post(() =>
            {
                if (Rule != WallChecked) return; // asked about another one since

                WallThere = Found.Status == TaskStatus.RanToCompletion && Found.Result;
                WallRow.Visibility = Now == Step.Overview && !WallThere ? Visibility.Visible : Visibility.Collapsed;
            }));
        }

        private async void Wall_Click(object sender, RoutedEventArgs e)
        {
            int Port = TeamLink.Port;
            bool Anywhere = TeamLink.Anywhere;

            Wall.IsEnabled = false;

            try { if (Port > 0) await Task.Run(() => PhoneFirewall.Add(Port, Anywhere, true)); }
            finally { Wall.IsEnabled = true; }

            WallChecked = null;

            if (Now == Step.Overview) Fill();
        }

        private async void Main_Click(object sender, RoutedEventArgs e)
        {
            await Task.Run(() => TeamLink.BecomeMain(false));
            Show(Step.Overview);
        }

        private async void Reach_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (Filling || Reach.SelectedIndex < 0) return;

            bool Anywhere = Reach.SelectedIndex == 1;

            await Task.Run(() => TeamLink.BecomeMain(Anywhere));

            if (Now == Step.Overview) Show(Step.Overview);
        }

        private void Join_Click(object sender, RoutedEventArgs e)
        {
            Show(Step.Type);
            Typed.Clear();
            Typed.Focus();
        }

        private void Add_Click(object sender, RoutedEventArgs e)
        {
            string Made = TeamLink.BeginJoining(out string Why);

            if (Made == null) { Show(Step.Overview, Why); return; }

            CodeUntil = Environment.TickCount64 + 600000;
            Show(Step.Code);
            Code.Text = Made;
            Copy.Content = "Copy";
            Tick();
        }

        private void Copy_Click(object sender, RoutedEventArgs e)
        {
            try { Clipboard.SetText(Code.Text); Copy.Content = "Copied"; }
            catch (System.Runtime.InteropServices.COMException) { State.Text = "Another program is using the clipboard. Try again."; State.Visibility = Visibility.Visible; }
        }

        private void Typed_TextChanged(object sender, TextChangedEventArgs e) => Ask.IsEnabled = !string.IsNullOrWhiteSpace(Typed.Text);

        private async void Ask_Click(object sender, RoutedEventArgs e)
        {
            string With = Typed.Text;

            Show(Step.Wait);

            string Problem = await Task.Run(() => TeamLink.Join(With, Shown => Ui.Post(() => { if (Now == Step.Wait) Number.Text = Shown; })));

            if (!IsVisible || Now != Step.Wait) return; // given up meanwhile

            if (Problem == null) { Typed.Clear(); Show(Step.Overview); }
            else Show(Step.Type, Problem);
        }

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            TeamLink.EndJoining();
            TeamLink.StopJoining();
            Show(Step.Overview);
        }

        private void Permit_Click(object sender, RoutedEventArgs e)
        {
            string Who = Asking;
            bool Was = TeamLink.Answer(Who, true);

            Show(Step.Overview, Was ? "" : "That PC does not wait any more.");
        }

        private void Deny_Click(object sender, RoutedEventArgs e)
        {
            TeamLink.Answer(Asking, false);
            Show(Step.Overview);
        }

        private async void Quit_Click(object sender, RoutedEventArgs e)
        {
            string Question = TeamLink.Role == TeamRole.Main ? "End the team? The other PCs work on their own again, and need a new code to come back." : $"Leave the team of {TeamLink.MainName}? This PC needs a new code to come back.";

            if (MessageBox.Show(Question, "Several PCs", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != RBX_Alt_Manager.DialogResult.Yes) return;

            await Task.Run(TeamLink.Leave);
            Show(Step.Overview);
        }
    }
}
