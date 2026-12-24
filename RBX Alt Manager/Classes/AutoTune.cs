using System;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Automatic tuning: while the PC has no speed left for the main account, background accounts get less of the processor in
    /// steps, and get it back once there is room again.
    ///
    /// It goes by how busy the processor and graphics card are. Windows tells another program's frame rate only to an
    /// administrator, which this app never is, and a full processor or card is what makes the frame rate drop.
    /// This class only decides the step; PerformanceManager reads the PC and puts the limits on.
    /// </summary>
    internal sealed class AutoTune
    {
        public const int Steps = 3;

        /// <summary>
        /// A processor or card that is full counts only when background accounts use a real part of it. A main account
        /// with a high FPS cap fills the card by itself, and holding the others back would not give it anything.
        /// Then it is neither full nor roomy: nothing is tightened, and nothing given back either.
        /// </summary>
        public static double Counts(double Load, double Background) => Background >= WorthTaking ? Load : Math.Min(Load, Hold);

        private const double WorthTaking = 8, Hold = 80;

        /// <summary>What a background account may use at each step, in percent of one core.</summary>
        private static readonly int[] PercentOfCore = { 0, 75, 40, 20 };

        private const double Full = 90, Roomy = 70;
        private const int FullFor = 6, BetweenSteps = 10, FirstRoomyFor = 30, LongestRoomyFor = 480;

        private DateTime FullSince = DateTime.MaxValue, RoomySince = DateTime.MaxValue, LastStep = DateTime.MinValue, LastEased = DateTime.MinValue;
        private double Smooth = -1;
        private int RoomyFor = FirstRoomyFor;

        /// <summary>0: nothing extra. Higher: background accounts are held back more.</summary>
        public int Step { get; private set; }

        public void Reset()
        {
            Step = 0;
            Smooth = -1;
            FullSince = RoomySince = DateTime.MaxValue;
            RoomyFor = FirstRoomyFor;
        }

        /// <summary>Takes one reading (percent busy, 0 to 100). True when the step changed.</summary>
        public bool Feed(DateTime Now, double Processor, double Card)
        {
            double Load = Math.Max(Processor, Card);

            Smooth = Smooth < 0 ? Load : Smooth + 0.4 * (Load - Smooth); // one busy moment is not a full PC

            FullSince = Smooth < Full ? DateTime.MaxValue : FullSince == DateTime.MaxValue ? Now : FullSince;
            RoomySince = Smooth > Roomy ? DateTime.MaxValue : RoomySince == DateTime.MaxValue ? Now : RoomySince;

            if (Step == 0 && (Now - LastEased).TotalSeconds > LongestRoomyFor) RoomyFor = FirstRoomyFor; // it has been fine without for a while

            if (FullSince != DateTime.MaxValue && Step < Steps && (Now - FullSince).TotalSeconds >= FullFor && (Now - LastStep).TotalSeconds >= BetweenSteps)
            {
                // Full again soon after easing off: that step was needed, so it is held longer each time instead of going up and down
                if ((Now - LastEased).TotalSeconds < 60) RoomyFor = Math.Min(LongestRoomyFor, RoomyFor * 2);

                Step++;
                LastStep = Now;

                return true;
            }

            if (RoomySince != DateTime.MaxValue && Step > 0 && (Now - RoomySince).TotalSeconds >= RoomyFor && (Now - LastStep).TotalSeconds >= RoomyFor)
            {
                Step--;
                LastStep = LastEased = Now;

                return true;
            }

            return false;
        }

        /// <summary>The processor cap at a step, in percent of the whole PC. Rounded up: too little and Roblox loses its connection.</summary>
        public static int CapAt(int Step, int Cores) => Step <= 0 ? 100 : Math.Max(1, (int)Math.Ceiling(PercentOfCore[Math.Min(Step, Steps)] / (double)Cores));

        /// <summary>The account's settings with the step's cap in them; its own cap stays when that is lower.</summary>
        public static PerformanceSettings Tighten(PerformanceSettings Settings, int Step, int Cores)
        {
            int Cap = CapAt(Step, Cores);

            if (Step <= 0 || (Settings.CpuCapEnabled && Settings.CpuCapPercent <= Cap)) return Settings;

            PerformanceSettings Tighter = Settings.Clone();

            Tighter.CpuCapEnabled = true;
            Tighter.CpuCapPercent = Cap;

            return Tighter;
        }
    }
}
