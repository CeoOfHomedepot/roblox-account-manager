using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace RAM.NetRouting.Backends.Relay
{
    public enum RelayFrameType : byte
    {
        /// <summary>Client to exit: a game packet for the header's address and port.</summary>
        ClientData = 1,

        /// <summary>Exit to client: a game packet that came from that address.</summary>
        RelayData = 2,

        /// <summary>Client to exit, on every path, regularly: keeps the path known to the exit and measures all of it.</summary>
        Ping = 3,

        Pong = 4,

        /// <summary>Relay to client: why it will not serve. The payload is one <see cref="RelayRejectReason"/>.</summary>
        Reject = 5,

        /// <summary>Client to exit: the session is over.</summary>
        Close = 6,

        /// <summary>To any relay, answered by that relay itself and leaving no state: measures one hop.</summary>
        Probe = 7,

        ProbeReply = 8,

        /// <summary>Client to entry: asks what the entry has measured towards each of its exits.</summary>
        Info = 9,

        InfoReply = 10,

        /// <summary>Client to exit: asks how far the game server at the header's address is from the exit, by ping.</summary>
        Measure = 11,

        MeasureReply = 12,
    }

    public enum RelayRejectReason : byte
    {
        Unknown = 0,
        ClockDifference = 1,
        RelayFull = 2,
        DestinationNotAllowed = 3,
        RateLimited = 4,
        ExitNotAllowed = 5,
        Revoked = 6,
        WrongRole = 7,
    }

    public struct RelayHeader
    {
        public RelayFrameType Type;

        /// <summary>Which of the session's paths this copy travels on (0 to <see cref="RelayFrame.MaxPaths"/> - 1).</summary>
        public byte Path;

        public uint User;

        /// <summary>One per local socket of a routed process; chosen at random by the client.</summary>
        public ulong Session;

        /// <summary>For data: the packet's number in its direction, the same on every copy. For pings: the ping's own number on its path.</summary>
        public uint Sequence;

        /// <summary>
        /// Seconds since 1970 (UTC). From the client, and in rejects and probe replies: the sender's clock now. In an
        /// exit's pongs and data: when the exit opened the session, which is how a reopened session is told from the
        /// one before.
        /// </summary>
        public uint Time;

        /// <summary>The game server's IPv4 address, most significant byte first (1.2.3.4 is 0x01020304).</summary>
        public uint Address;

        public ushort Port;

        /// <summary>The number of the exit relay the session belongs to.</summary>
        public ushort Exit;

        public int PayloadLength;
    }

    /// <summary>
    /// What a user is given to use the relays: their number and the key that proves it. Made by the operator with
    /// 'ram-relayd token'. It is a password: it belongs in a file git ignores, never in source or in a log.
    /// </summary>
    public sealed class RelayToken
    {
        private readonly byte[] _key;

        public uint User { get; }

        internal ReadOnlySpan<byte> Key => _key;

        private RelayToken(uint user, byte[] key)
        {
            User = user;
            _key = key;
        }

        /// <summary>Parses a token as 'ram-relayd token' prints it: 36 bytes in base64.</summary>
        public static RelayToken Parse(string text)
        {
            const string expected = "A relay token is 48 characters of base64, as 'ram-relayd token' prints it.";

            if (string.IsNullOrWhiteSpace(text)) throw new FormatException("The relay token is empty. " + expected);

            byte[] bytes;

            try { bytes = Convert.FromBase64String(text.Trim()); }
            catch (FormatException) { throw new FormatException("The relay token is not valid base64. " + expected); }

            if (bytes.Length != 36) throw new FormatException($"The relay token is {bytes.Length} bytes long, not 36. " + expected);

            uint user = BinaryPrimitives.ReadUInt32BigEndian(bytes);

            if (user == 0) throw new FormatException("The relay token is for user 0, which is the relays' own identity and is never given out.");

            return new RelayToken(user, bytes.AsSpan(4).ToArray());
        }

        /// <summary>Safe to log: the user's number, nothing of the key.</summary>
        public override string ToString() => $"user {User}";
    }

    /// <summary>
    /// The relay wire format, version 2: one UDP datagram per frame. The authoritative description is at the top of
    /// relay-server/src/proto.rs; relay-server/protocol-vectors.txt holds frames this class must reproduce exactly.
    ///
    /// <code>
    ///  0  magic (0xD7)       1  version (2)       2  type          3  path
    ///  4  user (4)           8  session (8)      16  sequence (4)  20  time (4)
    /// 24  address (4)       28  port (2)         30  exit (2)
    /// 32  payload ...       then a 16-byte tag: HMAC-SHA256 with the user's key over everything before it
    /// </code>
    /// </summary>
    public static class RelayFrame
    {
        public const int HeaderLength = 32;
        public const int TagLength = 16;
        public const int Overhead = HeaderLength + TagLength;

        /// <summary>The largest game datagram a frame carries: anything that fits an Ethernet packet.</summary>
        public const int MaxPayload = 1472;

        public const int MaxPaths = 4;

        private const byte Magic = 0xD7;
        private const byte Version = 2;

        public static uint UnixTime() => (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        /// <summary>
        /// Completes a frame around a payload that is already in place at <see cref="HeaderLength"/>.
        /// Returns the frame's length. Allocates nothing.
        /// </summary>
        public static int Write(Span<byte> buffer, in RelayHeader header, RelayToken token)
        {
            int signed = HeaderLength + header.PayloadLength;

            if (header.PayloadLength < 0 || buffer.Length < signed + TagLength) throw new ArgumentException("The buffer is too small for the frame.", nameof(buffer));

            buffer[0] = Magic;
            buffer[1] = Version;
            buffer[2] = (byte)header.Type;
            buffer[3] = header.Path;

            BinaryPrimitives.WriteUInt32BigEndian(buffer.Slice(4), header.User);
            BinaryPrimitives.WriteUInt64BigEndian(buffer.Slice(8), header.Session);
            BinaryPrimitives.WriteUInt32BigEndian(buffer.Slice(16), header.Sequence);
            BinaryPrimitives.WriteUInt32BigEndian(buffer.Slice(20), header.Time);
            BinaryPrimitives.WriteUInt32BigEndian(buffer.Slice(24), header.Address);
            BinaryPrimitives.WriteUInt16BigEndian(buffer.Slice(28), header.Port);
            BinaryPrimitives.WriteUInt16BigEndian(buffer.Slice(30), header.Exit);

            WriteTag(buffer.Slice(0, signed), buffer.Slice(signed, TagLength), token);

            return signed + TagLength;
        }

        /// <summary>
        /// Checks a received datagram and reads its header. False for anything that is not a frame sealed with this
        /// token's key; the caller drops it without a word.
        /// </summary>
        public static bool TryRead(ReadOnlySpan<byte> frame, RelayToken token, out RelayHeader header)
        {
            header = default;

            if (frame.Length < Overhead || frame.Length > MaxPayload + Overhead || frame[0] != Magic || frame[1] != Version) return false;

            int signed = frame.Length - TagLength;

            Span<byte> expected = stackalloc byte[TagLength];

            WriteTag(frame.Slice(0, signed), expected, token);

            if (!CryptographicOperations.FixedTimeEquals(expected, frame.Slice(signed, TagLength))) return false;

            header.Type = (RelayFrameType)frame[2];
            header.Path = frame[3];
            header.User = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(4));
            header.Session = BinaryPrimitives.ReadUInt64BigEndian(frame.Slice(8));
            header.Sequence = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(16));
            header.Time = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(20));
            header.Address = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(24));
            header.Port = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(28));
            header.Exit = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(30));
            header.PayloadLength = signed - HeaderLength;

            return true;
        }

        private static void WriteTag(ReadOnlySpan<byte> signed, Span<byte> tag, RelayToken token)
        {
            Span<byte> full = stackalloc byte[HMACSHA256.HashSizeInBytes];

            HMACSHA256.HashData(token.Key, signed, full);

            full.Slice(0, TagLength).CopyTo(tag);
        }
    }

    /// <summary>
    /// Tells a packet's first copy from its later ones, by sequence number. It remembers the last
    /// <see cref="Size"/> numbers below the highest one seen; a copy that arrives later than that is refused too.
    /// Not safe for use from two threads at once.
    /// </summary>
    public sealed class DuplicateFilter
    {
        public const int Size = 2048;

        private readonly ulong[] _seen = new ulong[Size / 64];
        private uint _highest;
        private bool _started;

        /// <summary>True the first time a number is offered, false for a duplicate or for one too old to tell.</summary>
        public bool Accept(uint sequence)
        {
            if (!_started)
            {
                _started = true;
                _highest = sequence;

                Mark(sequence);

                return true;
            }

            if (sequence > _highest)
            {
                uint ahead = sequence - _highest;

                // Every number skipped over is one not seen yet, whatever was in its slot a window ago.
                if (ahead >= Size) Array.Clear(_seen);
                else for (uint skipped = _highest + 1; skipped != sequence; skipped++) Unmark(skipped);

                _highest = sequence;

                Unmark(sequence);
                Mark(sequence);

                return true;
            }

            if (_highest - sequence >= Size || IsMarked(sequence)) return false;

            Mark(sequence);

            return true;
        }

        /// <summary>Forgets everything: the sender started numbering again.</summary>
        public void Reset()
        {
            Array.Clear(_seen);

            _highest = 0;
            _started = false;
        }

        private void Mark(uint sequence) => _seen[(sequence % Size) >> 6] |= 1UL << (int)(sequence & 63);

        private void Unmark(uint sequence) => _seen[(sequence % Size) >> 6] &= ~(1UL << (int)(sequence & 63));

        private bool IsMarked(uint sequence) => (_seen[(sequence % Size) >> 6] & (1UL << (int)(sequence & 63))) != 0;
    }
}
