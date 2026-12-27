using MoonSharp.Interpreter;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RBX_Alt_Manager.Hive
{
    /// <summary>
    /// The date and time for scripts, by the clock and time zone of this PC. Hive:Time in Hive.lua does the same in Roblox:
    /// a change here belongs there too.
    /// </summary>
    internal sealed partial class ScriptRun
    {
        private const int FirstYear = 1400, LastYear = 9999; // what Roblox knows
        private const double LongestStepSeconds = 4e11;      // more than there is between those two

        private static readonly string[] TimeParts = { "Year", "Month", "Day", "Hour", "Minute", "Second" };
        private static readonly string[] TimeSteps = { "Years", "Months", "Weeks", "Days", "Hours", "Minutes", "Seconds" };

        private Table TimeMethods;

        private void RegisterTime(Action<string, Func<CallbackArguments, DynValue>, bool> Add)
        {
            TimeZoneInfo.ClearCachedData(); // the PC may be in another time zone than when the app was started

            TimeMethods = new Table(Lua)
            {
                ["Add"] = DynValue.NewCallback((Context, Arguments) =>
                {
                    CheckStopped();

                    return AddToTime(Arguments);
                }, "Add"),
            };

            Add("Time", Time, false);
        }

        // Time()                                    now
        // Time(1798277771)                          the moment that many seconds after 1 January 1970 (UTC)
        // Time({ Year = 2027, Month = 1, Day = 1 }) that date. What is left out before the first part given is today's,
        //                                           what is left out after it is its lowest: Time({ Hour = 18 }) is today at 18:00:00
        private DynValue Time(CallbackArguments Arguments)
        {
            DynValue When = Arguments.Count > 0 ? Arguments[0] : DynValue.Nil;

            if (When.IsNil()) return Moment(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            if (When.Type == DataType.Number) return Moment(Math.Floor(When.Number));
            if (When.Type != DataType.Table) throw Wrong("Time takes nothing, the seconds since 1970, or a table such as { Year = 2027, Month = 1, Day = 1 }.");

            foreach (TablePair Pair in When.Table.Pairs.Where(Each => !Each.Value.IsNil())) // a key set to nil is still listed
                if (Pair.Key.Type != DataType.String || !TimeParts.Contains(Pair.Key.String))
                    throw Wrong($"Time does not know '{Pair.Key.ToPrintString()}'. It knows: {string.Join(", ", TimeParts)}." +
                        (Pair.Key.Type == DataType.String && TimeSteps.Contains(Pair.Key.String) ? $" To go to the future or the past: Time():Add({{ {Pair.Key.String} = 1 }})." : ""));

            DateTime Now = LocalOf(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            double[] Values = { Now.Year, Now.Month, Now.Day, Now.Hour, Now.Minute, Now.Second };
            bool Given = false;

            for (int Index = 0; Index < TimeParts.Length; Index++)
            {
                DynValue Value = When.Table.Get(TimeParts[Index]);

                if (!Value.IsNil())
                {
                    if (Value.Type != DataType.Number || Value.Number % 1 != 0) throw Wrong($"Time: {TimeParts[Index]} must be a whole number.");

                    Values[Index] = Value.Number;
                    Given = true;
                }
                else if (Given) Values[Index] = Index < 3 ? 1 : 0;
            }

            if (Values[0] < FirstYear || Values[0] > LastYear) throw TooFar();

            if (Values[1] < 1 || Values[1] > 12 || Values[2] < 1 || Values[2] > DateTime.DaysInMonth((int)Values[0], (int)Values[1]) ||
                Values[3] < 0 || Values[3] > 23 || Values[4] < 0 || Values[4] > 59 || Values[5] < 0 || Values[5] > 59)
                throw Wrong(string.Format(CultureInfo.InvariantCulture, "Time: there is no {0}-{1:00}-{2:00} {3:00}:{4:00}:{5:00}.", Values.Cast<object>().ToArray()));

            return Moment(UnixOf(new DateTime((int)Values[0], (int)Values[1], (int)Values[2], (int)Values[3], (int)Values[4], (int)Values[5])));
        }

        // A time:Add({ Days = 3, Hours = -2 }) -> another time, that much later (or earlier, for what is below 0).
        // Years to Days go by the calendar and keep the time of day, also over a change of the clocks. A day that the month
        // does not have becomes its last one: a month after 31 January is 28 February.
        private DynValue AddToTime(CallbackArguments Arguments)
        {
            DynValue From = Arguments.Count > 0 ? Arguments[0] : DynValue.Nil, By = Arguments.Count > 1 ? Arguments[1] : DynValue.Nil;

            if (From.Type != DataType.Table || From.Table.Get("Unix").Type != DataType.Number) throw Wrong("Add is written on a time, with a colon: Time():Add({ Days = 3 }).");
            if (By.Type != DataType.Table) throw Wrong("Add takes a table such as { Days = 3 }, or { Days = -3 } for the past.");

            foreach (TablePair Pair in By.Table.Pairs.Where(Each => !Each.Value.IsNil()))
                if (Pair.Key.Type != DataType.String || !TimeSteps.Contains(Pair.Key.String))
                    throw Wrong($"Add does not know '{Pair.Key.ToPrintString()}'. It knows: {string.Join(", ", TimeSteps)}.");

            double Step(string Name, bool Whole)
            {
                DynValue Value = By.Table.Get(Name);

                if (Value.IsNil()) return 0;
                if (Value.Type != DataType.Number || !double.IsFinite(Value.Number)) throw Wrong($"Add: {Name} must be a number.");
                if (Whole && Value.Number % 1 != 0) throw Wrong($"Add: {Name} must be a whole number.");

                return Value.Number;
            }

            double Months = Step("Years", true) * 12 + Step("Months", true), Days = Step("Weeks", true) * 7 + Step("Days", true);
            double Seconds = Math.Floor(Step("Hours", false) * 3600 + Step("Minutes", false) * 60 + Step("Seconds", false) + 0.5);
            double Unix = Checked(Math.Floor(From.Table.Get("Unix").Number));

            if (Math.Abs(Months) > LongestStepSeconds || Math.Abs(Days) > LongestStepSeconds || Math.Abs(Seconds) > LongestStepSeconds) throw TooFar();

            // Only then: an hour that comes twice, when the clocks go back, would otherwise turn into the other one
            if (Months != 0 || Days != 0)
            {
                try
                {
                    DateTime Month = DateTimeOffset.FromUnixTimeSeconds((long)Unix).LocalDateTime.AddMonths((int)Math.Clamp(Months, int.MinValue, int.MaxValue));

                    if (Month.Year < FirstYear) throw TooFar();

                    Unix = UnixOf(Month.AddDays(Days));
                }
                catch (ArgumentOutOfRangeException) { throw TooFar(); }
            }

            return Moment(Unix + Seconds);
        }

        private static ScriptRuntimeException TooFar() => Wrong($"Time only goes from the year {FirstYear} to {LastYear}.");

        private static double Checked(double Unix) => Unix >= -17987443200 && Unix <= 253402300799 ? Unix : throw TooFar();

        // What the clock of this PC shows, as seconds since 1970. A time that is skipped when the clocks go forward counts as the one after it
        private static double UnixOf(DateTime Local)
        {
            DateTime Shown = DateTime.SpecifyKind(Local, DateTimeKind.Unspecified);

            return (Shown - DateTime.UnixEpoch - TimeZoneInfo.Local.GetUtcOffset(Shown)).Ticks / TimeSpan.TicksPerSecond; // whole seconds: TotalSeconds is not exact in far years
        }

        private static DateTime LocalOf(double Unix)
        {
            DateTime Local = DateTimeOffset.FromUnixTimeSeconds((long)Checked(Math.Floor(Unix))).LocalDateTime;

            return Local.Year < FirstYear ? throw TooFar() : Local;
        }

        // How a time is printed. From its Unix, which the script may have changed
        private static DynValue Shown(DynValue Time) =>
            Time.Type == DataType.Table && Time.Table.Get("Unix").Type == DataType.Number
                ? DynValue.NewString(LocalOf(Time.Table.Get("Unix").Number).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
                : throw Wrong("This time has no Unix any more.");

        private DynValue Moment(double Unix)
        {
            DateTime Local = LocalOf(Unix);

            return DynValue.NewTable(new Table(Lua)
            {
                ["Year"] = Local.Year,
                ["Month"] = Local.Month,
                ["Day"] = Local.Day,
                ["Hour"] = Local.Hour,
                ["Minute"] = Local.Minute,
                ["Second"] = Local.Second,
                ["MonthName"] = CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(Local.Month),
                ["DayName"] = Local.DayOfWeek.ToString(),
                ["Unix"] = Unix,
                MetaTable = new Table(Lua) { ["__index"] = TimeMethods, ["__tostring"] = DynValue.NewCallback((Context, Arguments) => Shown(Arguments[0])) },
            });
        }
    }
}
