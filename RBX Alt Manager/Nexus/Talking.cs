using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RBX_Alt_Manager.Nexus
{
    // Accounts asking each other something and getting the answer (Nexus:Ask, Nexus:Handle), and channels: messages for
    // whoever listens to a name instead of for one account or for everyone.
    public partial class ControlledAccount
    {
        /// <summary>Handles the commands for questions and channels. Returns false when the name is not one.</summary>
        private bool HandleTalking(string Name, Func<string, string> Value, NexusConnection From, Action<bool, string, Dictionary<string, object>> Reply)
        {
            switch (Name)
            {
                case "Hive.Ask":
                {
                    string Topic = Value("Name"), Data = Value("Data");
                    string Wrong = string.IsNullOrEmpty(Value("To")) ? "Who to ask is needed." : NexusServer.NameProblem(Topic, "The name of what you ask for") ?? (Data == null ? null : NexusJson.Problem(Data));

                    if (Value("Id")?.Length > NexusServer.MaxNameLength) Wrong ??= "The request's id is too long."; // it is kept until the answer comes

                    if (Value("Id")?.Length > NexusServer.MaxNameLength) Wrong ??= "The id of the request is too long."; // it is kept until the answer comes

                    if (Wrong != null) { Reply(false, Wrong, null); return true; }

                    double Seconds = double.TryParse(Value("Seconds"), NumberStyles.Float, CultureInfo.InvariantCulture, out double Asked) && Asked > 0 ? Math.Min(Asked, NexusServer.MaxAskSeconds) : 15;

                    NexusServer.AskAccount(this, From, Value("To"), Topic, Data, Seconds, Reply);
                    return true;
                }

                case "Hive.Answer":
                {
                    bool Ok = Value("Ok") == "true";
                    string Data = Ok ? Value("Data") : null, Error = Ok ? null : Value("Error") ?? "It could not answer.";

                    if (Data != null && NexusJson.Problem(Data) is string Wrong) { Ok = false; Data = null; Error = $"{Username}'s answer could not be sent: {Wrong}"; }

                    if (!InHive) { Ok = false; Data = null; Error = $"{Username} is not allowed to work with other accounts any more."; } // its switches were turned off after it was asked

                    NexusServer.TakeAnswer(From, Value("Ticket"), Ok, Data, Error?.Length > 1000 ? Error.Substring(0, 1000) : Error);
                    return true;
                }

                case "Hive.Channel.Join":
                case "Hive.Channel.Leave":
                case "Hive.Channel.Send":
                {
                    string Channel = Value("Channel");
                    string Wrong = NexusServer.NameProblem(Channel, "The channel's name");

                    if (Wrong != null) Reply(false, Wrong, null);
                    else if (Name == "Hive.Channel.Join") { Wrong = NexusServer.JoinChannel(From, Channel); Reply(Wrong == null, Wrong, Wrong == null && !InHive ? new Dictionary<string, object> { ["Waiting"] = WaitsForSwitches } : null); }
                    else if (Name == "Hive.Channel.Leave") { NexusServer.LeaveChannel(From, Channel); Reply(true, null, null); }
                    else if (MessageContent(Value, out Wrong) is not object Content) Reply(false, Wrong, null);
                    else Reply(true, null, new Dictionary<string, object> { ["Delivered"] = NexusServer.SendToChannel(this, From, Channel, Content) });

                    return true;
                }

                default: return false;
            }
        }

        /// <summary>What a message holds: its text, or with Table = true a value sent as JSON. Null when there is none, or it cannot be sent (then Wrong says why).</summary>
        private static object MessageContent(Func<string, string> Value, out string Wrong)
        {
            string Content = Value("Content");

            Wrong = Content == null ? "Content is needed." : Value("Table") == "true" ? NexusJson.Problem(Content) : null;

            return Wrong != null ? null : Value("Table") == "true" ? new JRaw(Content) : Content;
        }
    }

    public static partial class NexusServer
    {
        #region Questions

        internal const double MaxAskSeconds = 600;

        private const int MaxAsksEach = 100;
        private const int AskSpareSeconds = 5; // the asking script gives up by itself first, so its own time limit is what counts

        private sealed class Question
        {
            public NexusConnection Asker, Asked;
            public ControlledAccount AskerAccount;
            public string AskedName;
            public DateTime GiveUpAt;
            public Action<bool, string, Dictionary<string, object>> Reply;
        }

        // By a ticket nobody can guess. Only the connection that was asked may answer, and only once.
        private static readonly Dictionary<string, Question> Questions = new Dictionary<string, Question>(); // under itself; nothing is sent while it is held

        internal static void AskAccount(ControlledAccount Asker, NexusConnection From, string To, string Topic, string Data, double Seconds, Action<bool, string, Dictionary<string, object>> Reply)
        {
            ControlledAccount Target = TeamAccounts().FirstOrDefault(Each => Each != Asker && Each.InHive && string.Equals(Each.Username, To, StringComparison.OrdinalIgnoreCase));
            NexusConnection Asked = Target?.IsOnline == true ? Target.Context : null;

            if (Asked == null || Asked.IsClosed)
            {
                Reply(false, string.Equals(To, Asker.Username, StringComparison.OrdinalIgnoreCase) ? "An account cannot ask itself." : $"{To} is not connected, or not allowed to work with other accounts.", null);
                return;
            }

            string Ticket = Guid.NewGuid().ToString("N");
            bool Full;

            lock (Questions)
            {
                Full = Questions.Values.Count(Each => Each.Asker == From) >= MaxAsksEach;

                if (!Full) Questions[Ticket] = new Question { Asker = From, AskerAccount = Asker, Asked = Asked, AskedName = Target.Username, GiveUpAt = DateTime.UtcNow.AddSeconds(Seconds + AskSpareSeconds), Reply = Reply };
            }

            if (Full) { Reply(false, $"This account is already waiting for {MaxAsksEach} answers.", null); return; }

            Dictionary<string, object> Message = new Dictionary<string, object> { ["Ticket"] = Ticket, ["From"] = Asker.Username, ["Name"] = Topic };

            if (Data != null) Message["Data"] = new JRaw(Data);

            Asked.Send("hive:ask " + JsonConvert.SerializeObject(Message));

            if (Asked.IsClosed) EndQuestions(Each => Each.Asked == Asked, true); // it went in this very moment, and may have been cleaned up before this question was there

            if (ShowAccountMessages) Note($"{Asker.Username} asked {Target.Username} for {Topic}.");
        }

        internal static void TakeAnswer(NexusConnection From, string Ticket, bool Ok, string Data, string Error)
        {
            Question Answered;

            if (string.IsNullOrEmpty(Ticket)) return;

            lock (Questions)
            {
                if (!Questions.TryGetValue(Ticket, out Answered) || Answered.Asked != From) return; // too late, or not its to answer

                Questions.Remove(Ticket);
            }

            // Its switches may have been turned off since it asked
            if (!Answered.AskerAccount.InHive) { Answered.Reply(false, $"{Answered.AskerAccount.Username} is not allowed to work with other accounts any more.", null); return; }

            Answered.Reply(Ok, Error, Data == null ? null : new Dictionary<string, object> { ["Data"] = new JRaw(Data) });
        }

        // Tell: whoever asked and is still there hears that no answer will come.
        private static void EndQuestions(Func<Question, bool> Which, bool Tell)
        {
            List<Question> Ended = null;

            lock (Questions)
            {
                if (Questions.Count == 0) return;

                foreach (KeyValuePair<string, Question> Each in Questions.Where(Each => Which(Each.Value)).ToList())
                {
                    Questions.Remove(Each.Key);
                    (Ended ??= new List<Question>()).Add(Each.Value);
                }
            }

            if (Tell && Ended != null)
                foreach (Question Each in Ended) Each.Reply(false, $"{Each.AskedName} disconnected before it answered.", null);
        }

        // Questions nobody answered. The scripts that asked have given up already.
        private static void SweepQuestions()
        {
            DateTime Now = DateTime.UtcNow;

            EndQuestions(Each => Each.GiveUpAt <= Now, false);
        }

        #endregion

        #region Channels

        private const int MaxChannelsEach = 50;

        // Capital A to Z do not matter in a channel's name, any other letter does. That is what Lua's lower knows: were more names
        // the same here, a client would get messages for a spelling it does not recognise as a channel it listens to.
        private static string ChannelKey(string Channel) => string.Concat(Channel.Select(Each => char.IsAsciiLetterUpper(Each) ? char.ToLowerInvariant(Each) : Each));

        // Who listens to which channel. Under ChannelLock; nothing is sent while it is held.
        private static readonly object ChannelLock = new object();
        private static readonly Dictionary<string, HashSet<NexusConnection>> Channels = new Dictionary<string, HashSet<NexusConnection>>();
        private static readonly Dictionary<NexusConnection, HashSet<string>> Listening = new Dictionary<NexusConnection, HashSet<string>>();

        internal static string JoinChannel(NexusConnection Listener, string Channel)
        {
            if (Listener == null || Listener.IsClosed) return "Not connected.";

            Channel = ChannelKey(Channel);

            lock (ChannelLock)
            {
                if (!Listening.TryGetValue(Listener, out HashSet<string> Mine)) Listening[Listener] = Mine = new HashSet<string>();

                if (Mine.Contains(Channel)) return null;
                if (Mine.Count >= MaxChannelsEach) return $"An account can listen to at most {MaxChannelsEach} channels.";

                Mine.Add(Channel);

                if (!Channels.TryGetValue(Channel, out HashSet<NexusConnection> Listeners)) Channels[Channel] = Listeners = new HashSet<NexusConnection>();

                Listeners.Add(Listener);

                return null;
            }
        }

        /// <summary>Stops listening to one channel, or with null to every channel (the connection ended).</summary>
        internal static void LeaveChannel(NexusConnection Listener, string Channel)
        {
            if (Listener == null) return;

            lock (ChannelLock)
            {
                if (!Listening.TryGetValue(Listener, out HashSet<string> Mine)) return;

                foreach (string Each in Channel != null ? new List<string> { ChannelKey(Channel) } : Mine.ToList())
                {
                    if (!Mine.Remove(Each) || !Channels.TryGetValue(Each, out HashSet<NexusConnection> Listeners)) continue;

                    Listeners.Remove(Listener);

                    if (Listeners.Count == 0) Channels.Remove(Each);
                }

                if (Mine.Count == 0) Listening.Remove(Listener);
            }
        }

        /// <summary>Sends to everyone else who listens to the channel. The sender does not have to listen to it. Returns how many got it.</summary>
        internal static int SendToChannel(ControlledAccount Sender, NexusConnection From, string Channel, object Content)
        {
            NexusConnection[] Listeners;
            string Key = ChannelKey(Channel);

            lock (ChannelLock) Listeners = Channels.TryGetValue(Key, out HashSet<NexusConnection> Found) ? Found.ToArray() : Array.Empty<NexusConnection>();

            byte[] Message = null; // one copy, however many listen
            int Delivered = 0;

            foreach (NexusConnection Each in Listeners)
            {
                if (Each == From || Each.IsClosed || !ContextList.TryGetValue(Each, out ControlledAccount Account) || !Account.InHive) continue;

                Each.Send(Message ??= System.Text.Encoding.UTF8.GetBytes("hive:channel " + JsonConvert.SerializeObject(new Dictionary<string, object> { ["Channel"] = Channel, ["From"] = Sender.Username, ["Content"] = Content })));
                Delivered++;
            }

            if (ShowAccountMessages) Note($"{Sender.Username} to channel {Channel} ({Delivered}): {Shorten(Flat(Content.ToString()))}");

            return Delivered;
        }

        #endregion
    }
}
