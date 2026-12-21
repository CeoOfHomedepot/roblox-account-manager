using log4net.Appender;
using log4net.Core;
using log4net.Repository.Hierarchy;
using System;
using System.Collections.Generic;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>One line of the app's log, as the Logs page shows it.</summary>
    public sealed class LogLine
    {
        public DateTime Time { get; init; }
        public string Level { get; init; }
        public string Message { get; init; }
        public long Number { get; init; }
    }

    /// <summary>
    /// Keeps the most recent lines of this session's log in memory, alongside log.txt, and tells the Logs page as they
    /// come in. Lines are written from any thread; Since hands back the ones a reader has not seen yet.
    /// </summary>
    public sealed class LiveLog : AppenderSkeleton
    {
        public const int Capacity = 5000;
        private const int LongestLine = 8000; // a repeated long error is kept once in log.txt in full, not 5000 times here

        private static readonly object Sync = new object();
        private static readonly LinkedList<LogLine> Lines = new LinkedList<LogLine>();
        private static long Written;

        /// <summary>Raised on the thread that logged, after a line is added. Keep handlers cheap.</summary>
        public static event Action Added;

        /// <summary>Adds the live log to log4net's root logger, next to whatever log4.config set up.</summary>
        public static void Attach()
        {
            try
            {
                if (log4net.LogManager.GetRepository() is not Hierarchy Repository) return;

                LiveLog Appender = new LiveLog { Name = "LiveLog", Threshold = Level.All };
                Appender.ActivateOptions();

                Repository.Root.AddAppender(Appender);
                Repository.Configured = true;
                Repository.RaiseConfigurationChanged(EventArgs.Empty);
            }
            catch { } // the app runs fine without it; the Logs page is just empty
        }

        protected override void Append(LoggingEvent Event)
        {
            string Message = Event.RenderedMessage ?? string.Empty;

            if (Event.ExceptionObject != null) Message += Environment.NewLine + Event.ExceptionObject;

            if (Message.Length > LongestLine) Message = Message.Substring(0, LongestLine) + " … (cut short here; log.txt has all of it)";

            lock (Sync)
            {
                Lines.AddLast(new LogLine { Time = Event.TimeStamp, Level = Event.Level?.Name ?? "INFO", Message = Message, Number = ++Written });

                while (Lines.Count > Capacity) Lines.RemoveFirst();
            }

            try { Added?.Invoke(); } catch { }
        }

        /// <summary>The kept lines numbered above After, oldest first. Pass 0 for all of them.</summary>
        public static List<LogLine> Since(long After)
        {
            List<LogLine> Found = new List<LogLine>();

            lock (Sync)
                for (LinkedListNode<LogLine> Node = Lines.Last; Node != null && Node.Value.Number > After; Node = Node.Previous)
                    Found.Add(Node.Value);

            Found.Reverse();

            return Found;
        }
    }
}
