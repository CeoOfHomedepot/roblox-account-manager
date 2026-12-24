using MoonSharp.Interpreter;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.UI;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace RBX_Alt_Manager.Nexus
{
    // OnMessage, OnConnect, OnDisconnect, OnReady and Every: functions of a script in the Scripts tab that are called when
    // something happens. They run on the script's own thread, one at a time and never in the middle of its other code: while
    // the script waits in Wait, and after it has come to its end, which it then does not end at until it is stopped.
    public static partial class AppScripts
    {
        /// <summary>Tells the scripts that listen for it. Never waits for them, and may be called on any thread. Returns how many listen, or -1 when one of those has too much waiting to take it.</summary>
        internal static int Happened(string Event, ControlledAccount Account, string Content = null, bool IsJson = false)
        {
            if (Account.LinkedAccount == null) return 0;

            List<ScriptRun> Listening;

            lock (Runs)
            {
                if (Runs.Count == 0) return 0;

                Listening = Runs.Values.Where(Each => Each.Listens(Event)).ToList();
            }

            bool Full = false;

            foreach (ScriptRun Each in Listening) Full |= !Each.Queue(Event, Account.LinkedAccount, Content, IsJson);

            return Full ? -1 : Listening.Count;
        }
    }

    internal sealed partial class ScriptRun
    {
        private const int MaxHandlers = 100, MaxQueued = 5000, MaxQueuedEach = 1000; // messages; twice as much may wait when it is not a message, so messages cannot hide that an account left
        private const long MaxQueuedChars = 8 * 1024 * 1024, MaxQueuedCharsEach = 1024 * 1024; // Each: of one account, so it cannot take the place of the others

        private sealed class Handler
        {
            public string Event; // null: a timer
            public DynValue Function;
            public double Seconds;
            public long Due; // Environment.TickCount64
            public bool Gone;
        }

        private sealed class Happening
        {
            public string Event, Content;
            public Account Who;
            public bool IsJson;
        }

        private readonly List<Handler> Handlers = new List<Handler>(); // only used on the script's thread
        private volatile string[] Heard = Array.Empty<string>();       // which events have a handler, for the other threads

        // Under itself
        private readonly Queue<Happening> Happenings = new Queue<Happening>();
        private readonly Dictionary<Account, (int Count, long Chars)> QueuedOf = new Dictionary<Account, (int Count, long Chars)>(ReferenceEqualityComparer.Instance);
        private long QueuedChars;
        private bool Overfull;

        private readonly AutoResetEvent Woken = new AutoResetEvent(false);
        private bool InHandler;

        // The handlers are all called in one coroutine: the interpreter sets aside 2 MB for each one that is made
        private const string CallerCode = "local pcall = pcall return function(idle, ended) local function call(work, ...) return pcall(work, ...) end while true do ended(call(idle())) end end";
        private DynValue CallerFunction;
        private string Called;
        private Coroutine Caller; // waits in idle for the next function to call; null: none yet, or an error pcall does not catch ended it

        internal bool Listens(string Event) => Array.IndexOf(Heard, Event) >= 0;

        internal bool Queue(string Event, Account Who, string Content, bool IsJson)
        {
            bool First;
            int Length = Content?.Length ?? 0, Times = Content != null ? 1 : 2;

            lock (Happenings)
            {
                QueuedOf.TryGetValue(Who, out (int Count, long Chars) Its);

                if (Happenings.Count < MaxQueued * Times && Its.Count < MaxQueuedEach * Times && QueuedChars + Length <= MaxQueuedChars && Its.Chars + Length <= MaxQueuedCharsEach)
                {
                    Happenings.Enqueue(new Happening { Event = Event, Who = Who, Content = Content, IsJson = IsJson });
                    QueuedOf[Who] = (Its.Count + 1, Its.Chars + Length);
                    QueuedChars += Length;
                    Woken.Set();

                    return true;
                }

                First = !Overfull;
                Overfull = true;
            }

            if (First) Tell("Too much is waiting for this script's functions; some of what happens now is not told to it until it has caught up.");

            return false;
        }

        private void RegisterEvents(Action<string, Func<CallbackArguments, DynValue>, bool> Add)
        {
            CallerFunction = Lua.DoString(CallerCode, null, "built in");

            foreach (string Event in new[] { "OnMessage", "OnConnect", "OnDisconnect", "OnReady" })
                Add(Event, Arguments => Listen(new Handler { Event = Event, Function = Function(Arguments, 0, Event) }), false);

            Add("Every", Arguments =>
            {
                double Seconds = Number(Arguments, 0, double.NaN, "Every's time");

                if (!(Seconds >= 0.1 && Seconds <= LongestWaitSeconds)) throw Wrong("Every needs the seconds between two calls (0.1 or more) and a function.");

                return Listen(new Handler { Function = Function(Arguments, 1, "Every"), Seconds = Seconds, Due = Environment.TickCount64 + (long)(Seconds * 1000) });
            }, false);
        }

        private static DynValue Function(CallbackArguments Arguments, int Index, string Name) =>
            Arguments.Count > Index && (Arguments[Index].Type == DataType.Function || Arguments[Index].Type == DataType.ClrFunction) ? Arguments[Index] : throw Wrong($"{Name} needs a function to call.");

        // Returns a function that ends it
        private DynValue Listen(Handler New)
        {
            if (Handlers.Count >= MaxHandlers) throw Wrong($"A script can have at most {MaxHandlers} functions waiting for something to happen.");

            Handlers.Add(New);
            NoteHeard();

            return DynValue.NewCallback((Context, Arguments) =>
            {
                New.Gone = true;
                Handlers.Remove(New);
                NoteHeard();

                return DynValue.Nil;
            });
        }

        private void NoteHeard() => Heard = Handlers.Where(Each => Each.Event != null).Select(Each => Each.Event).Distinct().ToArray();

        /// <summary>
        /// Calls the handlers for what happens, until the time is over or, without one, until the script is stopped or no handler
        /// is left. Inside a handler it only waits: handlers do not interrupt each other.
        /// </summary>
        private void Attend(TimeSpan? Time)
        {
            long End = Time != null ? Environment.TickCount64 + (long)Math.Ceiling(Time.Value.TotalMilliseconds) : long.MaxValue;

            while (Time != null || Handlers.Count > 0)
            {
                CheckStopped(); // and its memory: functions this short are never paused to look at it, but may keep what they are sent

                long Now = Environment.TickCount64;

                if (Now >= End) return;

                Handler Timer = Handlers.Where(Each => Each.Event == null).MinBy(Each => Each.Due);

                if (Timer != null && Timer.Due <= Now)
                {
                    // On the beat, however long the function takes; beats that were missed are not made up for
                    Timer.Due += (long)(Timer.Seconds * 1000);

                    if (Timer.Due <= Now) Timer.Due = Now + (long)(Timer.Seconds * 1000);

                    Call(Timer);
                }

                if (Next() is Happening Happened)
                {
                    foreach (Handler Each in Handlers.Where(Each => Each.Event == Happened.Event).ToList())
                        if (!Each.Gone)
                        {
                            DynValue Who = Describe(Happened.Who);

                            if (Happened.Event == "OnMessage") Call(Each, Who, Happened.IsJson ? FromJson(Happened.Content) : DynValue.NewString(Happened.Content));
                            else Call(Each, Who);
                        }

                    continue;
                }

                long Wake = Math.Min(End, Handlers.Where(Each => Each.Event == null).Select(Each => Each.Due).DefaultIfEmpty(long.MaxValue).Min());
                int Milliseconds = (int)Math.Clamp(Wake == long.MaxValue ? 60_000 : Wake - Environment.TickCount64, 0, 60_000);

                if (Milliseconds > 0) WaitHandle.WaitAny(new WaitHandle[] { Stopping.Token.WaitHandle, Woken }, Milliseconds);
            }
        }

        private Happening Next()
        {
            lock (Happenings)
            {
                if (!Happenings.TryDequeue(out Happening First)) { Overfull = false; return null; }

                int Length = First.Content?.Length ?? 0;
                (int Count, long Chars) Its = QueuedOf[First.Who];

                QueuedChars -= Length;

                if (Its.Count == 1) QueuedOf.Remove(First.Who);
                else QueuedOf[First.Who] = (Its.Count - 1, Its.Chars - Length);

                return First;
            }
        }

        // An error in one ends only that call: a script that watches over accounts for days should not end over one bad message
        private void Call(Handler What, params DynValue[] With)
        {
            Coroutine Work = Caller;

            Caller = null;
            Called = What.Event ?? "Every";
            InHandler = true;

            try
            {
                if (Work == null)
                {
                    Work = Lua.CreateCoroutine(CallerFunction).Coroutine;
                    Work.AutoYieldCounter = StepsBetweenChecks;
                    Drive(Work, DynValue.NewCallback((Context, Arguments) => DynValue.NewYieldReq(Array.Empty<DynValue>())), DynValue.NewCallback(CallEnded));
                }

                Drive(Work, With.Prepend(What.Function).ToArray());
                Caller = Work;
            }
            catch (IndexOutOfRangeException) when (!Stopping.IsCancellationRequested) { Say($"Error in {Called}'s function: a function called itself too many times (stack overflow)."); }
            catch (Exception x) when (!Stopping.IsCancellationRequested && x is not OutOfMemoryException) { Say($"Error in {Called}'s function: {(x as InterpreterException)?.DecoratedMessage ?? x.Message}"); } // such as os.date with a number no date has
            finally { InHandler = false; }

            CheckStopped(); // also looks at the memory: a short function that keeps what it is given never gets to the look in Drive
        }

        // Gets what pcall answered for a handler
        private DynValue CallEnded(ScriptExecutionContext Context, CallbackArguments Arguments)
        {
            if (!Arguments[0].CastToBool())
            {
                string Problem = Arguments[1].CastToString();

                if (Stopping.IsCancellationRequested) throw new ScriptRuntimeException(Problem) { DoNotDecorateMessage = true }; // it says why

                Say($"Error in {Called}'s function: {Problem}");
            }

            return DynValue.Nil;
        }

        // Runs the coroutine until it waits in idle, looking every few hundred steps whether it has to stop
        private void Drive(Coroutine Work, params DynValue[] With)
        {
            Work.Resume(With);

            while (Work.State == CoroutineState.ForceSuspended)
            {
                CheckStopped();
                Work.Resume();
            }
        }

        // A table a script sent with Nexus:TellManager. Checked when it came in: at most 64 KB and 32 deep
        private DynValue FromJson(string Json)
        {
            using JsonTextReader Reader = new JsonTextReader(new StringReader(Json)) { DateParseHandling = DateParseHandling.None };

            return ToLua(JToken.ReadFrom(Reader));
        }

        private DynValue ToLua(JToken Value)
        {
            switch (Value)
            {
                case JArray List:
                {
                    Table Made = new Table(Lua);

                    for (int i = 0; i < List.Count; i++) Made.Set(i + 1, ToLua(List[i]));

                    return DynValue.NewTable(Made);
                }

                case JObject Named:
                {
                    Table Made = new Table(Lua);

                    foreach (JProperty Each in Named.Properties()) Made.Set(Each.Name, ToLua(Each.Value));

                    return DynValue.NewTable(Made);
                }
            }

            return Value.Type switch
            {
                JTokenType.String => DynValue.NewString((string)Value),
                JTokenType.Boolean => DynValue.NewBoolean((bool)Value),
                JTokenType.Integer or JTokenType.Float => DynValue.NewNumber((double)Value),
                _ => DynValue.Nil,
            };
        }
    }

    public partial class ControlledAccount
    {
        private bool HandleTellManager(string Name, Func<string, string> Value, Action<bool, string, Dictionary<string, object>> Reply)
        {
            if (Name != "TellManager") return false;

            object Content = MessageContent(Value, out string Wrong);

            if (Wrong != null) { Reply(false, Wrong, null); return true; }

            int Heard = AppScripts.Happened("OnMessage", this, Value("Content"), Content is JRaw);

            Reply(Heard > 0, Heard > 0 ? null : Heard == 0 ? "No script under Scripts, In this app is listening with OnMessage." : "The script in the account manager has too much waiting. Try again later.", null);

            return true;
        }
    }
}
