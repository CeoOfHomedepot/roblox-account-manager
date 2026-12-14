using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using RAM.NetRouting.Packets;

namespace RAM.NetRouting.Routing
{
    /// <summary>
    /// The IPv4 destinations the router concerns itself with. Packets to anywhere else are not even handed to it by
    /// the driver: the ranges become part of the capture filter.
    /// </summary>
    public sealed class AddressRanges
    {
        private readonly (uint First, uint Last)[] _ranges;

        /// <summary>No restriction: every IPv4 destination.</summary>
        public static AddressRanges Any { get; } = new AddressRanges(new[] { (0u, uint.MaxValue) });

        /// <summary>
        /// The networks Roblox (AS22697) announces, as of the list built into this assembly
        /// (relay-server/deploy/roblox-ranges.txt, which says where it came from and when). The same list is what an
        /// exit relay is allowed to send to.
        /// </summary>
        public static AddressRanges Roblox { get; } = LoadBuiltIn();

        private AddressRanges((uint First, uint Last)[] ranges) => _ranges = ranges;

        /// <summary>The ranges, merged and in order.</summary>
        public IReadOnlyList<(uint First, uint Last)> Ranges => _ranges;

        public bool IsAny => _ranges.Length == 1 && _ranges[0].First == 0 && _ranges[0].Last == uint.MaxValue;

        /// <summary>Parses one network per line, as a.b.c.d/len; '#' starts a comment.</summary>
        public static AddressRanges Parse(string text)
        {
            List<(uint First, uint Last)> ranges = new List<(uint, uint)>();
            int number = 0;

            foreach (string raw in (text ?? string.Empty).Split('\n'))
            {
                number++;

                string line = raw.Split('#')[0].Trim();

                if (line.Length == 0) continue;

                int slash = line.IndexOf('/');
                string addressText = slash < 0 ? line : line.Substring(0, slash);
                int length = 32;

                if (!IPAddress.TryParse(addressText.Trim(), out IPAddress? address) || address.AddressFamily != AddressFamily.InterNetwork ||
                    (slash >= 0 && (!int.TryParse(line.AsSpan(slash + 1), out length) || length < 0 || length > 32)))
                    throw new FormatException($"Address list line {number}: '{line}' is not a network written as a.b.c.d/len.");

                uint mask = length == 0 ? 0 : uint.MaxValue << (32 - length);
                uint first = Ipv4Udp.ToUInt32(address) & mask;

                ranges.Add((first, first | ~mask));
            }

            if (ranges.Count == 0) throw new FormatException("The address list is empty.");

            return new AddressRanges(Merge(ranges));
        }

        private static (uint First, uint Last)[] Merge(List<(uint First, uint Last)> ranges)
        {
            List<(uint First, uint Last)> merged = new List<(uint, uint)>();

            foreach ((uint first, uint last) in ranges.OrderBy(range => range.First))
            {
                // Overlapping or touching the one before: one range.
                if (merged.Count > 0 && (ulong)first <= (ulong)merged[^1].Last + 1)
                    merged[^1] = (merged[^1].First, Math.Max(merged[^1].Last, last));
                else
                    merged.Add((first, last));
            }

            return merged.ToArray();
        }

        /// <summary>Used for every captured packet: a handful of comparisons, no allocation.</summary>
        public bool Contains(uint address)
        {
            (uint First, uint Last)[] ranges = _ranges;

            for (int i = 0; i < ranges.Length; i++)
                if (address >= ranges[i].First && address <= ranges[i].Last) return true;

            return false;
        }

        /// <summary>The ranges as a condition for a WinDivert filter, or null when there is no restriction.</summary>
        internal string? ToFilter()
        {
            if (IsAny) return null;

            StringBuilder filter = new StringBuilder();

            foreach ((uint first, uint last) in _ranges)
            {
                if (filter.Length > 0) filter.Append(" or ");

                filter.Append(first == last
                    ? $"ip.DstAddr == {Ipv4Udp.ToIPAddress(first)}"
                    : $"(ip.DstAddr >= {Ipv4Udp.ToIPAddress(first)} and ip.DstAddr <= {Ipv4Udp.ToIPAddress(last)})");
            }

            return filter.ToString();
        }

        public override string ToString() =>
            IsAny ? "any address" : string.Join(", ", _ranges.Select(range => range.First == range.Last ? Ipv4Udp.ToIPAddress(range.First).ToString() : $"{Ipv4Udp.ToIPAddress(range.First)}-{Ipv4Udp.ToIPAddress(range.Last)}"));

        private static AddressRanges LoadBuiltIn()
        {
            using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("roblox-ranges.txt");

            if (stream == null) throw new InvalidOperationException("The built-in list of Roblox networks is missing from this build of RAM.NetRouting.");

            using StreamReader reader = new StreamReader(stream);

            return Parse(reader.ReadToEnd());
        }
    }
}
