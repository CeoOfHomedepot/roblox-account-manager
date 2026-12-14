using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace RAM.NetRouting.Multipath
{
    /// <summary>The secret a client and its relay share. Without it the relay answers nothing and forwards nothing.</summary>
    public sealed class MultipathKey
    {
        public const int Length = 32;

        private readonly byte[] _bytes;

        private MultipathKey(byte[] bytes) => _bytes = bytes;

        public ReadOnlySpan<byte> Bytes => _bytes;

        public static MultipathKey Generate() => new MultipathKey(RandomNumberGenerator.GetBytes(Length));

        /// <summary>Parses a key as 'ram-relay genkey' prints it: 32 bytes in base64.</summary>
        public static MultipathKey Parse(string text)
        {
            const string expected = "A multipath key is 32 random bytes in base64 (44 characters), as printed by 'ram-relay genkey'.";

            if (string.IsNullOrWhiteSpace(text)) throw new FormatException("The multipath key is empty. " + expected);

            byte[] bytes;

            try { bytes = Convert.FromBase64String(text.Trim()); }
            catch (FormatException) { throw new FormatException("The multipath key is not valid base64. " + expected); }

            if (bytes.Length != Length) throw new FormatException($"The multipath key is {bytes.Length} bytes long. " + expected);

            return new MultipathKey(bytes);
        }

        /// <summary>The key as text, for writing to a key file. Never log this.</summary>
        public string Export() => Convert.ToBase64String(_bytes);

        /// <summary>Safe to log: says nothing about the key.</summary>
        public override string ToString() => "(multipath key)";
    }

    public enum FrameType : byte
    {
        /// <summary>Client to relay: a game packet for <see cref="FrameHeader.Address"/>:<see cref="FrameHeader.Port"/>.</summary>
        ClientData = 1,

        /// <summary>Relay to client: a game packet that came from that address.</summary>
        RelayData = 2,

        /// <summary>Client to relay, on every route, regularly: keeps the route known to the relay and measures it.</summary>
        Ping = 3,

        /// <summary>Relay to client: the ping, echoed.</summary>
        Pong = 4,

        /// <summary>Relay to client: why the relay will not serve this session. The payload is one <see cref="RejectReason"/>.</summary>
        Reject = 5,

        /// <summary>Client to relay: the session is over.</summary>
        Close = 6,
    }

    public enum RejectReason : byte
    {
        Unknown = 0,

        /// <summary>The client's clock and the relay's differ by more than the relay accepts for a new session.</summary>
        ClockDifference = 1,

        /// <summary>The relay is serving as many sessions as it is configured to.</summary>
        RelayFull = 2,

        /// <summary>The relay does not forward to that address or port.</summary>
        DestinationNotAllowed = 3,
    }

    public struct FrameHeader
    {
        public FrameType Type;

        /// <summary>Which of the client's routes this copy travelled on (0 to <see cref="MultipathFrame.MaxPaths"/> - 1).</summary>
        public byte Path;

        /// <summary>One per local socket of a routed process; chosen at random by the client.</summary>
        public ulong Session;

        /// <summary>
        /// For data: the packet's number in its direction. Every copy of a packet carries the same number, which is how
        /// the receiver recognises the duplicates. For pings: the ping's own number on its route.
        /// </summary>
        public uint Sequence;

        /// <summary>
        /// Seconds since 1970 (UTC). From the client, and in a <see cref="FrameType.Reject"/>: the sender's clock now.
        /// In the relay's pongs and data: when the relay opened the session. A relay that restarts opens the session
        /// again and numbers its packets from 1 again; the later time is how the client knows to start over too.
        /// </summary>
        public uint Time;

        /// <summary>The game server's IPv4 address, most significant byte first (1.2.3.4 is 0x01020304).</summary>
        public uint Address;

        public ushort Port;

        public int PayloadLength;
    }

    /// <summary>
    /// The multipath wire format: one UDP datagram per frame.
    ///
    /// <code>
    ///  0  magic (0xD7)            1  version (high 4 bits) and type (low 4 bits)
    ///  2  path                    3  reserved (0)
    ///  4  session (8 bytes)      12  sequence (4)      16  time (4)
    /// 20  address (4)            24  port (2)          26  reserved (0)
    /// 28  payload ...            then a 16-byte tag: HMAC-SHA256 over everything before it, truncated
    /// </code>
    ///
    /// The header is 28 bytes on purpose: that is the size of the IPv4 and UDP headers it replaces in front of a
    /// game packet's payload, and of the ones written back over it on the way to the client.
    ///
    /// The tag proves the sender has the key and that nothing was altered. The payload is not encrypted; it is the
    /// game's own traffic, exactly what would have crossed the network without the relay.
    /// </summary>
    public static class MultipathFrame
    {
        public const int HeaderLength = 28;
        public const int TagLength = 16;
        public const int Overhead = HeaderLength + TagLength;

        /// <summary>The largest game datagram a frame carries. Roblox stays far below this.</summary>
        public const int MaxPayload = 4000;

        public const int MaxPaths = 4;

        private const byte Magic = 0xD7;
        private const byte Version = 1;

        public static uint UnixTime() => (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        /// <summary>
        /// Completes a frame around a payload that is already in place at <see cref="HeaderLength"/>.
        /// Returns the frame's length. Allocates nothing.
        /// </summary>
        public static int Write(Span<byte> buffer, in FrameHeader header, MultipathKey key)
        {
            int signed = HeaderLength + header.PayloadLength;

            if (header.PayloadLength < 0 || buffer.Length < signed + TagLength) throw new ArgumentException("The buffer is too small for the frame.", nameof(buffer));

            buffer[0] = Magic;
            buffer[1] = (byte)((Version << 4) | ((byte)header.Type & 0x0F));
            buffer[2] = header.Path;
            buffer[3] = 0;

            BinaryPrimitives.WriteUInt64BigEndian(buffer.Slice(4), header.Session);
            BinaryPrimitives.WriteUInt32BigEndian(buffer.Slice(12), header.Sequence);
            BinaryPrimitives.WriteUInt32BigEndian(buffer.Slice(16), header.Time);
            BinaryPrimitives.WriteUInt32BigEndian(buffer.Slice(20), header.Address);
            BinaryPrimitives.WriteUInt16BigEndian(buffer.Slice(24), header.Port);

            buffer[26] = 0;
            buffer[27] = 0;

            WriteTag(buffer.Slice(0, signed), buffer.Slice(signed, TagLength), key);

            return signed + TagLength;
        }

        /// <summary>
        /// Checks a received datagram and reads its header. False for anything that is not a frame made with this key;
        /// the caller then drops it without a word.
        /// </summary>
        public static bool TryRead(ReadOnlySpan<byte> frame, MultipathKey key, out FrameHeader header)
        {
            header = default;

            if (frame.Length < Overhead || frame[0] != Magic || frame[1] >> 4 != Version) return false;

            int signed = frame.Length - TagLength;

            Span<byte> expected = stackalloc byte[TagLength];

            WriteTag(frame.Slice(0, signed), expected, key);

            if (!CryptographicOperations.FixedTimeEquals(expected, frame.Slice(signed, TagLength))) return false;

            header.Type = (FrameType)(frame[1] & 0x0F);
            header.Path = frame[2];
            header.Session = BinaryPrimitives.ReadUInt64BigEndian(frame.Slice(4));
            header.Sequence = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(12));
            header.Time = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(16));
            header.Address = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(20));
            header.Port = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(24));
            header.PayloadLength = signed - HeaderLength;

            return true;
        }

        private static void WriteTag(ReadOnlySpan<byte> signed, Span<byte> tag, MultipathKey key)
        {
            Span<byte> full = stackalloc byte[HMACSHA256.HashSizeInBytes];

            HMACSHA256.HashData(key.Bytes, signed, full);

            full.Slice(0, TagLength).CopyTo(tag);
        }
    }

    /// <summary>
    /// Tells a packet's first copy from its later ones, by sequence number. The receiving half of multipath.
    ///
    /// It remembers the last <see cref="Size"/> numbers below the highest one seen. A copy that arrives later than that
    /// is refused too: by then the game has long given the packet up. Not safe for use from two threads at once.
    /// </summary>
    public sealed class ReplayWindow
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
