using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using RAM.NetRouting.Multipath;

namespace RAM.NetRouting.Relay
{
    internal static class Program
    {
        private const string KeyVariable = "RAM_RELAY_KEY";

        private const string Usage = @"ram-relay: the exit relay for multipath routing of Roblox game traffic

  ram-relay genkey [--out <file>]
      Makes a new key. The relay and every client that may use it need the same one. Keep it secret:
      whoever has it can send game traffic through this server.

  ram-relay run (--key-file <file> | --key <key>) [options]
      Runs the relay until Ctrl+C. The key can also be given in the environment variable RAM_RELAY_KEY.
        --listen <address:port>   Where clients reach it (UDP). Default 0.0.0.0:41820. Open this port in the firewall.
        --ports <first>-<last>    Destination ports it forwards to. Default 49152-65535, the Roblox game range.
        --max-sessions <n>        Default 256. One session is one game client's connection.
        --allow-private           Also forward to private and local addresses. Only for testing on one's own network.
        --quiet                   Print errors and the hourly summary only.

  ram-relay selftest
      Runs a relay and a two-route client inside this process, over the loopback interface, and checks that
      a packet lost on one route still arrives and that duplicates are dropped. Needs no key and no network.";

        private static int Main(string[] args)
        {
            if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
            {
                Console.WriteLine(Usage);

                return args.Length == 0 ? 2 : 0;
            }

            try
            {
                Dictionary<string, string?> options = ParseOptions(args);

                switch (args[0].ToLowerInvariant())
                {
                    case "genkey": return GenerateKey(options);
                    case "run": return Run(options);
                    case "selftest": return SelfTest.Run() ? 0 : 1;
                    default:
                        Console.Error.WriteLine($"Unknown command '{args[0]}'.\n\n{Usage}");

                        return 2;
                }
            }
            catch (FormatException x)
            {
                Console.Error.WriteLine($"error: {x.Message}");

                return 2;
            }
            catch (IOException x)
            {
                Console.Error.WriteLine($"error: {x.Message}");

                return 1;
            }
            catch (UnauthorizedAccessException x)
            {
                Console.Error.WriteLine($"error: {x.Message}");

                return 1;
            }
        }

        private static int GenerateKey(Dictionary<string, string?> options)
        {
            string key = MultipathKey.Generate().Export();

            if (!options.TryGetValue("out", out string? path) || string.IsNullOrEmpty(path))
            {
                Console.WriteLine(key);

                return 0;
            }

            if (File.Exists(path)) throw new IOException($"{path} already exists. Delete it first if the old key is really to be replaced.");

            File.WriteAllText(path, key + Environment.NewLine);

            // The key is a password: nobody but the relay's own account should be able to read it.
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            Console.WriteLine($"Key written to {path}. Give the same key to the clients that may use this relay.");

            return 0;
        }

        private static int Run(Dictionary<string, string?> options)
        {
            MultipathKey key = ReadKey(options);
            IPEndPoint listen = new IPEndPoint(IPAddress.Any, MultipathRelayServer.DefaultPort);

            if (options.TryGetValue("listen", out string? listenText) && (listenText == null || !IPEndPoint.TryParse(listenText, out listen!) || listen.AddressFamily != AddressFamily.InterNetwork || listen.Port == 0))
                throw new FormatException("--listen needs an IPv4 address and port, e.g. 0.0.0.0:41820.");

            ushort first = 49152, last = 65535;

            if (options.TryGetValue("ports", out string? ports))
            {
                string[] parts = (ports ?? string.Empty).Split('-');

                if (parts.Length != 2 || !ushort.TryParse(parts[0], out first) || !ushort.TryParse(parts[1], out last) || first == 0 || first > last)
                    throw new FormatException("--ports needs a range, e.g. 49152-65535.");
            }

            int maxSessions = 256;

            if (options.TryGetValue("max-sessions", out string? maxText) && (!int.TryParse(maxText, out maxSessions) || maxSessions < 1))
                throw new FormatException("--max-sessions needs a number above 0.");

            bool quiet = options.ContainsKey("quiet");
            MultipathRelayServer server;

            try
            {
                server = new MultipathRelayServer(new MultipathRelayOptions
                {
                    Key = key,
                    Listen = listen,
                    FirstPort = first,
                    LastPort = last,
                    MaxSessions = maxSessions,
                    AllowPrivateDestinations = options.ContainsKey("allow-private"),
                });
            }
            catch (SocketException x)
            {
                Console.Error.WriteLine($"error: could not listen on {listen} (UDP): {x.Message}");

                return 1;
            }

            using (server)
            using (ManualResetEventSlim stop = new ManualResetEventSlim())
            {
                if (!quiet) server.Log += Print;

                Console.CancelKeyPress += (_, e) =>
                {
                    e.Cancel = true;

                    stop.Set();
                };

                // "systemctl stop" and "docker stop" send a termination signal rather than Ctrl+C.
                AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Set();

                server.Start();

                Print($"Listening on {server.LocalEndPoint} (UDP). Forwarding to ports {first}-{last}" + (options.ContainsKey("allow-private") ? ", private addresses included." : " on public addresses."));

                string lastSummary = string.Empty;

                while (!stop.Wait(TimeSpan.FromHours(1)))
                {
                    string summary = server.Statistics.ToString();

                    if (summary != lastSummary) Print($"{server.SessionCount} session(s) now; so far {summary}");

                    lastSummary = summary;
                }

                Print($"Stopping. In total: {server.Statistics}");
            }

            return 0;
        }

        private static MultipathKey ReadKey(Dictionary<string, string?> options)
        {
            if (options.TryGetValue("key-file", out string? path))
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) throw new FormatException($"Key file not found: {path}");

                return MultipathKey.Parse(File.ReadAllText(path));
            }

            if (options.TryGetValue("key", out string? text) && text != null) return MultipathKey.Parse(text);

            string? fromEnvironment = Environment.GetEnvironmentVariable(KeyVariable);

            if (!string.IsNullOrWhiteSpace(fromEnvironment)) return MultipathKey.Parse(fromEnvironment);

            throw new FormatException($"run needs the key: --key-file <file>, --key <key> or the environment variable {KeyVariable}. Make one with 'ram-relay genkey'.");
        }

        private static Dictionary<string, string?> ParseOptions(string[] args)
        {
            Dictionary<string, string?> options = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            for (int i = 1; i < args.Length; i++)
            {
                if (!args[i].StartsWith("--", StringComparison.Ordinal)) throw new FormatException($"'{args[i]}' was not expected. Options start with --.");

                string name = args[i].Substring(2);
                bool isFlag = name is "quiet" or "allow-private" || i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal);

                options[name] = isFlag ? null : args[++i];
            }

            return options;
        }

        private static readonly object ConsoleGate = new object();

        private static void Print(string message)
        {
            lock (ConsoleGate) Console.WriteLine($"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z  {message}");
        }
    }

    /// <summary>
    /// The relay against a minimal client, on loopback. It is here, and not only in the test project, so that the
    /// relay can be checked on the machine and operating system it will actually run on.
    /// </summary>
    internal static class SelfTest
    {
        private const int Packets = 50;

        public static bool Run()
        {
            MultipathKey key = MultipathKey.Generate();

            using MultipathRelayServer relay = new MultipathRelayServer(new MultipathRelayOptions
            {
                Key = key,
                Listen = new IPEndPoint(IPAddress.Loopback, 0),
                AllowPrivateDestinations = true,
                FirstPort = 1,
            });

            using Socket game = Udp();
            using Socket routeA = Udp();
            using Socket routeB = Udp();

            relay.Start();

            IPEndPoint gameAddress = (IPEndPoint)game.LocalEndPoint!;
            uint gameIp = 0x7F000001;
            ulong session = 0x1122334455667788;
            byte[] frame = new byte[MultipathFrame.Overhead + 64];
            int gameReceived = 0;

            // The "game server": counts what reaches it and answers each packet with the same bytes.
            Thread gameThread = new Thread(() =>
            {
                byte[] buffer = new byte[2048];
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);

                try
                {
                    while (true)
                    {
                        int n = game.ReceiveFrom(buffer, ref from);

                        Interlocked.Increment(ref gameReceived);

                        game.SendTo(buffer, 0, n, SocketFlags.None, from);
                    }
                }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
            }) { IsBackground = true };

            gameThread.Start();

            // Each packet goes out on both routes, except that route A "loses" every even one and route B every third.
            int copies = 0;

            for (uint sequence = 1; sequence <= Packets; sequence++)
            {
                BitConverter.TryWriteBytes(frame.AsSpan(MultipathFrame.HeaderLength), sequence);

                for (byte path = 0; path < 2; path++)
                {
                    if (path == 0 && sequence % 2 == 0) continue;
                    if (path == 1 && sequence % 3 == 0 && sequence % 2 != 0) continue;

                    FrameHeader header = new FrameHeader
                    {
                        Type = FrameType.ClientData,
                        Path = path,
                        Session = session,
                        Sequence = sequence,
                        Time = MultipathFrame.UnixTime(),
                        Address = gameIp,
                        Port = (ushort)gameAddress.Port,
                        PayloadLength = 4,
                    };

                    int length = MultipathFrame.Write(frame, in header, key);

                    (path == 0 ? routeA : routeB).SendTo(frame, 0, length, SocketFlags.None, relay.LocalEndPoint);

                    copies++;
                }
            }

            // Replies arrive on both routes; a client keeps the first copy of each.
            ReplayWindow window = new ReplayWindow();
            int unique = 0, arrived = 0;
            long deadline = Environment.TickCount64 + 5000;
            byte[] reply = new byte[2048];

            while (unique < Packets && Environment.TickCount64 < deadline)
            {
                foreach (Socket route in new[] { routeA, routeB })
                {
                    while (route.Available > 0)
                    {
                        int n = route.Receive(reply);

                        if (!MultipathFrame.TryRead(reply.AsSpan(0, n), key, out FrameHeader header) || header.Type != FrameType.RelayData || header.Session != session) continue;

                        arrived++;

                        if (window.Accept(header.Sequence)) unique++;
                    }
                }

                Thread.Sleep(5);
            }

            Thread.Sleep(100);

            bool ok = true;

            ok &= Check($"every packet reached the game server exactly once ({Volatile.Read(ref gameReceived)} of {Packets}, from {copies} copies sent)", Volatile.Read(ref gameReceived) == Packets);
            ok &= Check($"the relay dropped the duplicates ({relay.Statistics.Duplicates} of {copies - Packets})", relay.Statistics.Duplicates == copies - Packets);
            // Not "twice each": the relay sends copies on a route once it has heard from the client on it, so the first
            // replies may come over one route only.
            ok &= Check($"every reply came back ({unique} of {Packets} unique, {arrived} copies over two routes)", unique == Packets && arrived >= Packets);

            // A datagram that was not made with the key gets no answer and reaches nobody.
            long before = relay.Statistics.Unauthenticated;

            frame[MultipathFrame.HeaderLength] ^= 0xFF;
            routeA.SendTo(frame, 0, MultipathFrame.Overhead + 4, SocketFlags.None, relay.LocalEndPoint);

            Thread.Sleep(200);

            ok &= Check("a datagram altered on the way is ignored", relay.Statistics.Unauthenticated == before + 1 && Volatile.Read(ref gameReceived) == Packets);

            Console.WriteLine(ok ? "Self-test passed." : "Self-test FAILED.");

            return ok;
        }

        private static bool Check(string what, bool passed)
        {
            Console.WriteLine($"  {(passed ? "ok  " : "FAIL")}  {what}");

            return passed;
        }

        private static Socket Udp()
        {
            Socket socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));

            return socket;
        }
    }
}
