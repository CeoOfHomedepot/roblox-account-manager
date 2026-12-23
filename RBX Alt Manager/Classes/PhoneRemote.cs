using RBX_Alt_Manager.Nexus;
using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace RBX_Alt_Manager.Classes
{
    // Account Control on the phone:
    //
    //   GET  /api/n        its accounts (connected, ready, what their scripts show), the saved scripts, what those printed last
    //   POST /api/control  {"on":true}               switch Account Control on or off
    //   POST /api/run      {"a":["account",...],"x":"code"}   run code in the clients of those accounts
    //   POST /api/script   {"s":"script","on":true}  start or stop a script of the Scripts tab
    //   POST /api/setting  {"s":"script","g":"for whom","n":"setting","v":value}   set what a script listed with Nexus:Settings; null: back to what counted before
    //
    // Running code is more than the rest of the remote can do, so /api/run, /api/script and /api/setting, and the scripts' names, settings and output,
    // are only there while the user has allowed it at the PC (Settings, Phone control). That is off until it is switched on.
    // The text of a saved script is never sent: a phone can start it, not read or change it.
    internal static partial class PhoneApi
    {
        internal const int CodeBodyLimit = 64 * 1024; // of /api/run: MostCode characters of up to 3 bytes, and the accounts; everything else keeps PhoneServer's own, smaller limit
        private const int MostCode = 20000, MostOutput = 15, MostNotes = 6, RemoteEveryMs = 1000;

        internal const string ScriptsKey = "PhoneScripts";

        #region What the app does for it (replaced by the tests)

        internal static Func<bool> ScriptsAllowed = () => AccountManager.General?.Get<bool>(ScriptsKey) == true;

        internal static Action<bool> SwitchControl = On => UI.Ui.Post(() => SwitchControlNow(On));

        // On the interface thread, so a while after the phone asked: the panic stop may have been used since, and stays the last word
        private static void SwitchControlNow(bool On)
        {
            if (On && AccountManager.Halted) return;

            if (On) NexusServer.Start(true);

            if (!On || AccountManager.Halted) NexusServer.Stop(); // also a panic stop that came while it was starting, and did not find it running yet
        }

        /// <summary>Sends code to those of these accounts that are connected, and returns how many that were.</summary>
        internal static Func<List<Account>, string, int> RunCode = (Accounts, Code) =>
        {
            int Sent = 0;
            byte[] Message = Encoding.UTF8.GetBytes("execute " + Code); // one for all of them: it may wait for each

            foreach (ControlledAccount Each in NexusServer.Everyone())
                if (Each.IsOnline && Accounts.Contains(Each.LinkedAccount))
                    try { Each.Context?.Send(Message); Sent++; }
                    catch (Exception x) { Program.Logger.Error($"Phone control: could not send code to {Each.Username}: {x.Message}"); }

            return Sent;
        };

        /// <summary>Starts or stops a saved script and returns null, or says why not.</summary>
        internal static Func<string, bool, string> SwitchScript = (Name, On) =>
        {
            if (!On) { AppScripts.Stop(Name); return null; }

            string Code;

            try { Code = AppScripts.Read(Name); }
            catch (Exception x) when (x is System.IO.IOException || x is UnauthorizedAccessException) { return "That script could not be read."; }

            return AppScripts.Start(Name, Code, false) ? null : AccountManager.Halted ? PanicOn : "It is running already.";
        };

        internal static Func<List<string>> SavedScripts = () => AppScripts.Saved();

        #endregion

        // What was last made of it, for every phone that asks within the next second. Under RemoteSync; Sync is never taken while it is held.
        private static readonly object RemoteSync = new object();
        private static byte[] Remote, RemoteBr;
        private static ulong RemoteMark;
        private static long RemoteAt;
        private static bool RemoteAllowed; // whether scripts were allowed when it was made

        private static void ForgetRemote()
        {
            lock (RemoteSync)
            {
                Remote = RemoteBr = null;
                RemoteMark = 0;
                RemoteAt = 0;
            }
        }

        internal static bool TakesCode(ReadOnlySpan<byte> Path) => Path.SequenceEqual("/api/run"u8);

        private static bool IsRemote(ReadOnlySpan<byte> Path) => Path.SequenceEqual("/api/control"u8) || Path.SequenceEqual("/api/run"u8) || Path.SequenceEqual("/api/script"u8) || Path.SequenceEqual("/api/setting"u8);

        private static PhoneReply RemoteNews(ReadOnlySpan<byte> Query, bool Brotli)
        {
            lock (RemoteSync)
            {
                long Now = Environment.TickCount64;
                bool Allowed = ScriptsAllowed();

                if (Remote == null || Allowed != RemoteAllowed || Now - RemoteAt >= RemoteEveryMs)
                {
                    byte[] Made = MakeRemote(Allowed);
                    ulong Mark = MarkOf(Made);

                    RemoteAt = Now;
                    RemoteAllowed = Allowed;

                    if (Remote == null || Mark != RemoteMark)
                    {
                        // The mark goes in front of what it is the mark of
                        byte[] Whole = new byte[24 + Made.Length - 1];

                        "{\"m\":\""u8.CopyTo(Whole);
                        Utf8Formatter.TryFormat(Mark, Whole.AsSpan(6), out _, new StandardFormat('x', 16));
                        "\","u8.CopyTo(Whole.AsSpan(22));
                        Made.AsSpan(1).CopyTo(Whole.AsSpan(24));

                        Remote = Whole;
                        RemoteBr = Compress(Whole);
                        RemoteMark = Mark;
                    }
                }

                if (Query.Length == 18 && Query.StartsWith("m="u8) && Utf8Parser.TryParse(Query.Slice(2), out ulong Held, out int Used, 'x') && Used == 16 && Held == RemoteMark) return PhoneReply.Empty(204);

                bool Small = Brotli && RemoteBr != null;

                return new PhoneReply { Status = 200, Type = JsonType, Body = Small ? RemoteBr : Remote, Brotli = Small };
            }
        }

        // As the Scripts tab lists them: one that is running can be stopped, also when its file is gone or was never written
        private static List<string> Scripts()
        {
            List<string> All = SavedScripts();

            foreach (string Each in AppScripts.Running())
                if (!All.Contains(Each, StringComparer.OrdinalIgnoreCase)) All.Insert(0, Each);

            return All;
        }

        // {"on":running,"w":why it is not, or why nobody can connect,"i":[[id,name,connected,note]],"x":scripts allowed,"s":[[id,name,running]],"c":settings,"o":[lines]}
        private static byte[] MakeRemote(bool Allowed)
        {
            ArrayBufferWriter<byte> Into = new ArrayBufferWriter<byte>(1024);

            using (Utf8JsonWriter Json = new Utf8JsonWriter(Into))
            {
                Dictionary<ControlledAccount, List<string>> Shown = NexusServer.FirstStats(MostNotes);

                Json.WriteStartObject();
                Json.WriteBoolean("on"u8, NexusServer.Running);

                string Why = !NexusServer.Running ? NexusServer.StartProblem : NexusServer.HasPassword ? null : "No client can connect until a web server password of at least 6 characters is set on the PC: Settings, Web server.";

                if (Why != null) Json.WriteString("w"u8, Short(Why, 300));

                Json.WriteStartArray("i"u8);

                foreach (ControlledAccount Each in NexusServer.Everyone())
                {
                    if (Each.LinkedAccount == null) continue;

                    List<string> Notes = new List<string>();

                    if (Each.IsOnline && Each.Ready) Notes.Add("Ready");
                    if (Each.LockedBy is string Owner) Notes.Add("Used by " + HiddenNames.Hide(Owner));

                    if (Shown.TryGetValue(Each, out List<string> Figures))
                        foreach (string Figure in Figures.Take(MostNotes - Notes.Count)) Notes.Add(Short(HiddenNames.Hide(Figure), 40));

                    Json.WriteStartArray();
                    WriteId(Json, AccountId(Each.LinkedAccount));
                    Json.WriteStringValue(Short(AccountManager.DisplayName(Each.LinkedAccount)));
                    Json.WriteBooleanValue(Each.IsOnline);
                    Json.WriteStringValue(string.Join("  ·  ", Notes));
                    Json.WriteEndArray();
                }

                Json.WriteEndArray();

                Json.WriteBoolean("x"u8, Allowed);

                if (Allowed)
                {
                    HashSet<string> Running = new HashSet<string>(AppScripts.Running(), StringComparer.OrdinalIgnoreCase);

                    Json.WriteStartArray("s"u8);

                    foreach (string Name in Scripts().Take(200))
                    {
                        Json.WriteStartArray();
                        WriteId(Json, ScriptId(Name));
                        Json.WriteStringValue(Short(HiddenNames.Hide(Name)));
                        Json.WriteBooleanValue(Running.Contains(Name));
                        Json.WriteEndArray();
                    }

                    Json.WriteEndArray();
                    WriteSettings(Json);
                    Json.WriteStartArray("o"u8);

                    foreach (string Line in AppScripts.LastLines.TakeLast(MostOutput)) Json.WriteStringValue(Short(HiddenNames.Hide(Line), 300));

                    Json.WriteEndArray();
                }

                Json.WriteEndObject();
            }

            return Into.WrittenSpan.ToArray();
        }

        // Single accounts are set at the PC: with many of them this would be a lot to send each time
        private static List<(string Key, string Title)> SettingScopes() => ScriptSettings.SharedScopes().Take(31).ToList();

        private const int MostSettings = 512 * 1024; // of all scripts together: what scripts list can be long, and it is there once for each group

        private static ulong SettingId(string Kind, string Name) => Id(Encoding.UTF8.GetBytes(Kind + Name));

        // "c":[[script id,name,[[id,text,kind,more]],[[for whom id,name,[[value,set for exactly them]]]]]]   kind: b switch, n number (more: [min,max,step]), t text, o one of more ([[id,name]]; the value is an id)
        private static void WriteSettings(Utf8JsonWriter All)
        {
            List<(string Key, string Title)> Scopes = SettingScopes();

            void WriteValue(Utf8JsonWriter Json, ScriptSetting Setting, Newtonsoft.Json.Linq.JValue Value)
            {
                if (Setting.Options != null) WriteId(Json, SettingId("o", (string)Value)); // by its id: what it is called may be hidden
                else if (Value.Type == Newtonsoft.Json.Linq.JTokenType.Boolean) Json.WriteBooleanValue((bool)Value);
                else if (Value.Type == Newtonsoft.Json.Linq.JTokenType.String) Json.WriteStringValue(Whole((string)Value));
                else Json.WriteNumberValue((double)Value);
            }

            All.WriteStartArray("c"u8);

            int Room = MostSettings;

            foreach (string Script in ScriptSettings.Names().Take(20))
            {
                var PerScope = Scopes.Select(Each => ScriptSettings.Of(Script, Each.Key)).ToList();

                if (PerScope.Exists(Each => Each.Count == 0 || Each.Count != PerScope[0].Count)) continue; // changed this very moment: the next look has it

                ArrayBufferWriter<byte> Into = new ArrayBufferWriter<byte>(1024);
                using Utf8JsonWriter Json = new Utf8JsonWriter(Into);

                Json.WriteStartArray();
                WriteId(Json, SettingId("c", Script));
                Json.WriteStringValue(Short(HiddenNames.Hide(Script)));
                Json.WriteStartArray();

                foreach ((ScriptSetting Setting, _, _) in PerScope[0])
                {
                    if (Json.BytesCommitted + Json.BytesPending > Room) break; // left out as a whole, below

                    Json.WriteStartArray();
                    WriteId(Json, SettingId("n", Setting.Name));
                    Json.WriteStringValue(Short(HiddenNames.Hide(Setting.Text)));

                    if (Setting.Options != null)
                    {
                        Json.WriteStringValue("o"u8);
                        Json.WriteStartArray();

                        foreach (string Option in Setting.Options)
                        {
                            Json.WriteStartArray();
                            WriteId(Json, SettingId("o", Option));
                            Json.WriteStringValue(Whole(HiddenNames.Hide(Option)));
                            Json.WriteEndArray();
                        }

                        Json.WriteEndArray();
                    }
                    else if (Setting.Default.Type == Newtonsoft.Json.Linq.JTokenType.Boolean) Json.WriteStringValue("b"u8);
                    else if (Setting.Default.Type == Newtonsoft.Json.Linq.JTokenType.String) Json.WriteStringValue("t"u8);
                    else
                    {
                        Json.WriteStringValue("n"u8);
                        Json.WriteStartArray();
                        if (Setting.Min is double Min) Json.WriteNumberValue(Min); else Json.WriteNullValue();
                        if (Setting.Max is double Max) Json.WriteNumberValue(Max); else Json.WriteNullValue();
                        Json.WriteNumberValue(Setting.Step);
                        Json.WriteEndArray();
                    }

                    Json.WriteEndArray();
                }

                Json.WriteEndArray();
                Json.WriteStartArray();

                for (int i = 0; i < Scopes.Count && Json.BytesCommitted + Json.BytesPending <= Room; i++)
                {
                    Json.WriteStartArray();
                    WriteId(Json, SettingId("g", Scopes[i].Key));
                    Json.WriteStringValue(Short(HiddenNames.Hide(Scopes[i].Title)));
                    Json.WriteStartArray();

                    foreach ((ScriptSetting Setting, Newtonsoft.Json.Linq.JValue Value, string From) in PerScope[i])
                    {
                        Json.WriteStartArray();
                        WriteValue(Json, Setting, Value);
                        Json.WriteBooleanValue(From == Scopes[i].Key);
                        Json.WriteEndArray();
                    }

                    Json.WriteEndArray();
                    Json.WriteEndArray();
                }

                Json.WriteEndArray();
                Json.WriteEndArray();
                Json.Flush();

                if (Into.WrittenCount > Room) continue; // too much for a phone, and to make every second: only at the PC

                Room -= Into.WrittenCount;
                All.WriteRawValue(Into.WrittenSpan, true);
            }

            All.WriteEndArray();
        }

        // Text as it is, but for half characters, which cannot be written
        private static string Whole(string Text) => Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(Text));

        private static ulong ScriptId(string Name) => Id(Encoding.UTF8.GetBytes("s" + Name));

        // A command of a paired phone that has not used up its commands for this minute
        private static PhoneReply RemoteCommand(ReadOnlySpan<byte> Path, ReadOnlySpan<byte> Body, PairedPhone Phone)
        {
            PhoneReply Bad = PhoneReply.Empty(400);
            bool? On = null;
            string Code = null, Script = null, Whom = null, Setting = null;
            Newtonsoft.Json.Linq.JValue Value = null;
            HashSet<ulong> Wanted = null;
            bool HasValue = false;

            try
            {
                Utf8JsonReader Reader = new Utf8JsonReader(Body, new JsonReaderOptions { MaxDepth = 3 });
                using JsonDocument Read = JsonDocument.ParseValue(ref Reader);

                if (Read.RootElement.ValueKind != JsonValueKind.Object || Reader.Read()) return Bad;

                foreach (JsonProperty Each in Read.RootElement.EnumerateObject())
                    switch (Each.Name)
                    {
                        case "on" when On == null && Each.Value.ValueKind is JsonValueKind.True or JsonValueKind.False: On = Each.Value.GetBoolean(); break;
                        case "x" when Code == null && Each.Value.ValueKind == JsonValueKind.String: Code = Each.Value.GetString(); break;
                        case "s" when Script == null && Each.Value.ValueKind == JsonValueKind.String: Script = Each.Value.GetString(); break;

                        case "g" when Whom == null && Each.Value.ValueKind == JsonValueKind.String: Whom = Each.Value.GetString(); break;
                        case "n" when Setting == null && Each.Value.ValueKind == JsonValueKind.String: Setting = Each.Value.GetString(); break;

                        case "v" when !HasValue && Each.Value.ValueKind is JsonValueKind.True or JsonValueKind.False or JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null:
                            HasValue = true;
                            Value = Each.Value.ValueKind switch
                            {
                                JsonValueKind.Null => null,
                                JsonValueKind.String => new Newtonsoft.Json.Linq.JValue(Each.Value.GetString()),
                                JsonValueKind.Number => new Newtonsoft.Json.Linq.JValue(Each.Value.TryGetDouble(out double Number) ? Number : double.NaN),
                                _ => new Newtonsoft.Json.Linq.JValue(Each.Value.GetBoolean()),
                            };
                            break;

                        case "a" when Wanted == null && Each.Value.ValueKind == JsonValueKind.Array:
                            Wanted = new HashSet<ulong>();

                            foreach (JsonElement One in Each.Value.EnumerateArray())
                                if (One.ValueKind != JsonValueKind.String || !TextId(One.GetString(), out ulong Id) || Wanted.Count >= MostAtOnce) return Bad;
                                else Wanted.Add(Id);
                            break;

                        default: return Bad;
                    }
            }
            catch (Exception x) when (x is JsonException || x is InvalidOperationException) { return Bad; } // the second: half a character

            if ((Whom != null || Setting != null || HasValue) && !Path.SequenceEqual("/api/setting"u8)) return Bad;

            if (Path.SequenceEqual("/api/control"u8))
            {
                if (On == null || Code != null || Script != null || Wanted != null) return Bad;
                if (On.Value && AccountManager.Halted) return Message(409, "e", PanicOn);

                Program.Logger.Info($"Phone control: \"{Phone.Name}\" switched Account Control {(On.Value ? "on" : "off")}");
                SwitchControl(On.Value);

                return Told(On.Value ? "Switching Account Control on" : "Switching Account Control off");
            }

            if (!ScriptsAllowed()) return Message(403, "e", "Running scripts from a phone is off. Allow it on the PC: Settings, Phone control.");

            if (Path.SequenceEqual("/api/run"u8))
            {
                if (string.IsNullOrWhiteSpace(Code) || Wanted == null || Wanted.Count == 0 || On != null || Script != null) return Bad;
                if (Code.Length > MostCode) return Message(409, "e", $"That is too long. A phone can send {MostCode} characters.");
                if (AccountManager.Halted) return Message(409, "e", PanicOn);

                List<Account> Accounts = NexusServer.Everyone().Select(Each => Each.LinkedAccount).Where(Each => Each != null && Wanted.Contains(AccountId(Each))).ToList(); // those the phone was shown: one may be removed from the app and still be connected

                if (Accounts.Count != Wanted.Count) return Message(409, "e", "The account list has changed. Try again.");

                int Sent = RunCode(Accounts, Code);

                if (Sent == 0) return Message(409, "e", "None of those accounts is connected.");

                Program.Logger.Info($"Phone control: \"{Phone.Name}\" ran a script of {Code.Length} characters on {Sent} account(s)");
                NexusServer.LogMessage($"The phone \"{Phone.Name}\" ran a script on {Sent} account{(Sent == 1 ? "" : "s")}.");

                return Told(Sent == 1 ? "Sent to 1 account" : $"Sent to {Sent} accounts");
            }

            if (Path.SequenceEqual("/api/setting"u8))
            {
                if (!HasValue || On != null || Code != null || Wanted != null || !TextId(Script, out ulong Of) || !TextId(Whom, out ulong For) || !TextId(Setting, out ulong What)) return Bad;

                string Known = ScriptSettings.Names().Find(Each => SettingId("c", Each) == Of), Scope = SettingScopes().Find(Each => SettingId("g", Each.Key) == For).Key;
                ScriptSetting Found = Known == null || Scope == null ? null : ScriptSettings.Of(Known, Scope).Find(Each => SettingId("n", Each.Setting.Name) == What).Setting;

                if (Found == null) return Message(409, "e", "That setting is not there any more.");

                if (Found.Options != null && Value != null)
                {
                    string Picked = TextId(Value.Value as string, out ulong Choice) ? Found.Options.Find(Each => SettingId("o", Each) == Choice) : null;

                    if (Picked == null) return Message(409, "e", "That value does not fit.");

                    Value = new Newtonsoft.Json.Linq.JValue(Picked);
                }

                if (!ScriptSettings.Set(Known, Scope, Found.Name, Value)) return Message(409, "e", "That value does not fit.");

                Program.Logger.Info($"Phone control: \"{Phone.Name}\" changed the setting {Found.Name} of {Known}");

                return Told(Value == null ? "Reset" : "Saved");
            }

            if (On == null || Script == null || Code != null || Wanted != null || !TextId(Script, out ulong Which)) return Bad;
            if (On.Value && AccountManager.Halted) return Message(409, "e", PanicOn); // starting one at the PC ends the panic stop; a phone may not

            string Name = Scripts().Find(Each => ScriptId(Each) == Which);

            if (Name == null) return Message(409, "e", "That script is not there any more.");

            string Problem = SwitchScript(Name, On.Value);

            if (Problem != null) return Message(409, "e", Problem);

            Program.Logger.Info($"Phone control: \"{Phone.Name}\" {(On.Value ? "started" : "stopped")} the script {Name}");

            return Told((On.Value ? "Started " : "Stopping ") + Short(HiddenNames.Hide(Name)));
        }

        private const string PanicOn = "The panic stop is on. Launch an account at the PC first.";

        private static PhoneReply Told(string Text)
        {
            lock (RemoteSync) RemoteAt = 0; // the phone asks again right after this

            return Message(200, "m", Text);
        }

        private static bool TextId(string Text, out ulong Id)
        {
            Span<byte> Bytes = stackalloc byte[8];

            Id = Text?.Length == 11 && Base64Url.TryDecodeFromChars(Text, Bytes, out int Written) && Written == 8 ? System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(Bytes) : 0;

            return Id != 0;
        }
    }
}
