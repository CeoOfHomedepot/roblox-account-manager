using RBX_Alt_Manager.Classes;
using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace RBX_Alt_Manager.UI
{
    /// <summary>Sets when a launch preset starts by itself.</summary>
    public partial class ScheduleDialog : Window
    {
        private PresetSchedule Made;

        private ScheduleDialog(LaunchPreset Preset)
        {
            InitializeComponent();

            PresetSchedule Now = Preset.Schedule ?? new PresetSchedule { Minute = 18 * 60 };

            Heading.Text = Preset.Name;

            foreach (DayOfWeek Day in Schedules.WeekFromFirstDay())
            {
                ToggleButton Button = new ToggleButton { Content = CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedDayName(Day), Tag = Day, IsChecked = Now.Days.Contains(Day), Margin = new Thickness(2, 0, 2, 0), Padding = new Thickness(0, 6, 0, 6), HorizontalAlignment = HorizontalAlignment.Stretch };

                System.Windows.Automation.AutomationProperties.SetName(Button, CultureInfo.CurrentCulture.DateTimeFormat.GetDayName(Day));
                Button.Click += Changed;
                Days.Children.Add(Button);
            }

            CloseAfter.Value = Now.CloseAfter;
            Restart.IsChecked = Now.Restart;
            Off.Visibility = Now.On ? Visibility.Visible : Visibility.Collapsed;
            Time.Text = DateTime.Today.AddMinutes(Now.Minute).ToString("t");

            Loaded += (s, e) => { Time.Focus(); Time.SelectAll(); };
        }

        /// <summary>What the boxes say, or null when the time can't be read.</summary>
        private PresetSchedule Read()
        {
            if (!DateTime.TryParse(Time.Text, CultureInfo.CurrentCulture, DateTimeStyles.NoCurrentDateDefault, out DateTime At) || At.Date != DateTime.MinValue.Date) return null;

            int Minute = At.Hour * 60 + At.Minute;

            return new PresetSchedule
            {
                On = true,
                Since = DateTime.Now,
                Minute = Minute,
                Days = Days.Children.OfType<ToggleButton>().Where(Each => Each.IsChecked == true).Select(Each => (DayOfWeek)Each.Tag).ToList(),
                Date = DateTime.SpecifyKind(DateTime.Today.AddMinutes(Minute) > DateTime.Now ? DateTime.Today : DateTime.Today.AddDays(1), DateTimeKind.Unspecified), // a day, not a moment: the same in every time zone
                CloseAfter = (int)CloseAfter.Value,
                Restart = Restart.IsChecked == true
            };
        }

        private void Changed(object sender, RoutedEventArgs e)
        {
            if (Accept == null || Summary == null) return; // still being built

            PresetSchedule Now = Read();

            Accept.IsEnabled = Now != null;
            Summary.Text = Now == null ? "Type a time, such as 18:30 or 6:30 PM." : $"Next launch: {Schedules.NextAt(Now, DateTime.Now):f}";
        }

        private void Accept_Click(object sender, RoutedEventArgs e)
        {
            Accept.Focus(); // a number that is still being typed counts once its box is left

            if ((Made = Read()) != null) DialogResult = true;
        }

        private void Off_Click(object sender, RoutedEventArgs e)
        {
            Made = null;
            DialogResult = true;
        }

        /// <summary>Asks for the preset's schedule and saves it.</summary>
        public static void ShowFor(LaunchPreset Preset, Window Owner)
        {
            ScheduleDialog Dialog = new ScheduleDialog(Preset) { Owner = Owner };

            if (Dialog.ShowDialog() != true) return;

            Preset.Schedule = Dialog.Made;
            Schedules.Forget(Preset);
            LaunchPresets.Save();
        }
    }
}
