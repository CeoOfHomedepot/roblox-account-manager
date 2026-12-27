using MoonSharp.Interpreter;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

// LuaRunner.exe <Hive.lua> <roblox.lua> <test.lua> <port> <key>
//
// Plain Lua 5.2 (MoonSharp, the interpreter the app has too) with just enough of Roblox made up in roblox.lua to run the
// real Hive.lua. What Lua cannot do itself is here: websockets, JSON the way Roblox does it, and the clock.
// It checks what Hive.lua does, not that Luau would accept it: so Hive.lua should keep to what both languages know.
internal static class Program
{
    private static readonly ConcurrentQueue<(int Id, string Kind, string Text)> Events = new();
    private static readonly AutoResetEvent Happened = new(false);
    private static readonly Dictionary<int, ClientWebSocket> Sockets = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    private static int Main(string[] Arguments)
    {
        Script Lua = new(CoreModules.Preset_Complete);

        Lua.Options.DebugPrint = Console.WriteLine;

        Lua.Globals["_now"] = (Func<double>)(() => Clock.Elapsed.TotalSeconds);
        Lua.Globals["_shown"] = (Func<double, bool, DynValue>)((Unix, IsLocal) => // DateTime:ToLocalTime and ToUniversalTime
        {
            DateTimeOffset When = DateTimeOffset.FromUnixTimeSeconds((long)Unix);
            DateTime Shown = IsLocal ? When.LocalDateTime : When.UtcDateTime;

            if (Shown.Year < 1400) throw new ScriptRuntimeException("out of range");

            return DynValue.NewTable(new Table(Lua) { ["Year"] = Shown.Year, ["Month"] = Shown.Month, ["Day"] = Shown.Day, ["Hour"] = Shown.Hour, ["Minute"] = Shown.Minute, ["Second"] = Shown.Second, ["Millisecond"] = 0 });
        });
        Lua.Globals["_unix"] = (Func<double, double, double, double, double, double, bool, double>)((Year, Month, Day, Hour, Minute, Second, IsLocal) =>
        {
            if (!(Year >= 1400 && Year <= 9999 && Month >= 1 && Month <= 12 && Day >= 1 && Day <= DateTime.DaysInMonth((int)Year, (int)Month))) throw new ScriptRuntimeException("invalid date");

            DateTime Shown = new DateTime((int)Year, (int)Month, (int)Day).AddHours(Hour).AddMinutes(Minute).AddSeconds(Second);

            // As Roblox does it: fromLocalTime goes by winter time all year (devforum.roblox.com/t/3548279), ToLocalTime is right
            return (Shown - DateTime.UnixEpoch - (IsLocal ? TimeZoneInfo.Local.BaseUtcOffset : TimeSpan.Zero)).Ticks / TimeSpan.TicksPerSecond;
        });
        Lua.Globals["_utcnow"] = (Func<double>)(() => DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Lua.Globals["_port"] = Arguments[3];
        Lua.Globals["_key"] = Arguments[4];
        Lua.Globals["_source"] = File.ReadAllText(Arguments[0]);
        Lua.Globals["_loader"] = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Arguments[0]), "HiveLoader.lua"));
        Lua.Globals["_test"] = File.ReadAllText(Arguments[2]);
        Lua.Globals["_selftest"] = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Arguments[1]), "..", "..", "..", "SelfTest", "Hive self-test.lua"));
        Lua.Globals["_encode"] = (Func<DynValue, string>)(Value => { StringBuilder Text = new(); Encode(Value, Text); return Text.ToString(); });
        Lua.Globals["_decode"] = (Func<string, DynValue>)(Text => { using JsonDocument Read = JsonDocument.Parse(Text); return Decode(Lua, Read.RootElement); });
        Lua.Globals["_connect"] = (Func<string, int>)Connect;
        Lua.Globals["_send"] = (Action<int, string>)((Id, Text) =>
        {
            try { Sockets[Id].SendAsync(Encoding.UTF8.GetBytes(Text), WebSocketMessageType.Text, true, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (Exception x) { throw new ScriptRuntimeException(x.Message); } // a closed socket is an error the script can catch, as in Roblox
        });
        Lua.Globals["_close"] = (Action<int>)(Id => Sockets[Id].Abort());
        Lua.Globals["_next"] = (Func<double, DynValue>)(Seconds =>
        {
            if (Events.IsEmpty && Seconds > 0) Happened.WaitOne(TimeSpan.FromSeconds(Math.Min(Seconds, 0.25)));

            return Events.TryDequeue(out var Event) ? DynValue.NewTable(Lua, DynValue.NewNumber(Event.Id), DynValue.NewString(Event.Kind), DynValue.NewString(Event.Text)) : DynValue.Nil;
        });

        try
        {
            return (int)Lua.DoString(File.ReadAllText(Arguments[1]), null, "roblox.lua").Number;
        }
        catch (InterpreterException x)
        {
            Console.WriteLine("  FAIL  " + (x.DecoratedMessage ?? x.Message));
            return 1;
        }
    }

    private static int Connect(string Address)
    {
        ClientWebSocket Socket = new();

        try { Socket.ConnectAsync(new Uri(Address), CancellationToken.None).GetAwaiter().GetResult(); }
        catch (WebSocketException x) { throw new ScriptRuntimeException(x.Message); } // one a script can catch: Account Control is stopped

        int Id = Sockets.Count + 1;

        Sockets[Id] = Socket;

        Task.Run(async () =>
        {
            byte[] Buffer = new byte[64 * 1024];
            using MemoryStream Message = new();

            try
            {
                while (true)
                {
                    WebSocketReceiveResult Got = await Socket.ReceiveAsync(new ArraySegment<byte>(Buffer), CancellationToken.None);

                    if (Got.MessageType == WebSocketMessageType.Close) break;

                    Message.Write(Buffer, 0, Got.Count);

                    if (!Got.EndOfMessage) continue;

                    Tell(Id, "message", Encoding.UTF8.GetString(Message.GetBuffer(), 0, (int)Message.Length));
                    Message.SetLength(0);
                }
            }
            catch { }

            Tell(Id, "close", "");
        });

        return Id;
    }

    private static void Tell(int Id, string Kind, string Text)
    {
        Events.Enqueue((Id, Kind, Text));
        Happened.Set();
    }

    // As HttpService does it: an empty table is a list, and what JSON has no word for becomes null
    private static void Encode(DynValue Value, StringBuilder Text)
    {
        switch (Value.Type)
        {
            case DataType.Boolean: Text.Append(Value.Boolean ? "true" : "false"); break;
            case DataType.Number: Text.Append(Value.Number.ToString("R", System.Globalization.CultureInfo.InvariantCulture)); break;
            case DataType.String: Text.Append(JsonSerializer.Serialize(Value.String)); break;
            case DataType.Table:
                if (Value.Table.Length > 0 || !Value.Table.Pairs.Any())
                {
                    Text.Append('[');
                    for (int i = 1; i <= Value.Table.Length; i++) { if (i > 1) Text.Append(','); Encode(Value.Table.Get(i), Text); }
                    Text.Append(']');
                    break;
                }

                bool First = true;

                Text.Append('{');

                foreach (TablePair Pair in Value.Table.Pairs)
                {
                    if (Pair.Value.IsNil()) continue;
                    if (!First) Text.Append(',');

                    First = false;
                    Text.Append(JsonSerializer.Serialize(Pair.Key.CastToString())).Append(':');
                    Encode(Pair.Value, Text);
                }

                Text.Append('}');
                break;
            default: Text.Append("null"); break;
        }
    }

    private static DynValue Decode(Script Lua, JsonElement Value)
    {
        switch (Value.ValueKind)
        {
            case JsonValueKind.True: return DynValue.True;
            case JsonValueKind.False: return DynValue.False;
            case JsonValueKind.Number: return DynValue.NewNumber(Value.GetDouble());
            case JsonValueKind.String: return DynValue.NewString(Value.GetString());
            case JsonValueKind.Array:
                {
                    Table List = new(Lua);
                    int At = 0;

                    foreach (JsonElement Each in Value.EnumerateArray()) List.Set(++At, Decode(Lua, Each));

                    return DynValue.NewTable(List);
                }
            case JsonValueKind.Object:
                {
                    Table Made = new(Lua);

                    foreach (JsonProperty Each in Value.EnumerateObject()) Made.Set(Each.Name, Decode(Lua, Each.Value));

                    return DynValue.NewTable(Made);
                }
            default: return DynValue.Nil;
        }
    }
}
