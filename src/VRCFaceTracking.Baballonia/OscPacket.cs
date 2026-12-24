using System.Buffers.Binary;
using System.Text;

namespace VRCFaceTracking.Baballonia;

/// <summary>
/// A minimal OSC 1.0 reader for BFR Link data: single-float messages, alone or in bundles (nested bundles too). Anything
/// else in a packet is skipped; a malformed packet stops at the first bad element. Also reads the two-boolean
/// initialization request (see <see cref="TryReadTwoBools"/>).
/// </summary>
internal sealed class OscPacket
{
    private const int MaxDepth = 4;

    // One reader per socket thread. A tracking frame repeats the same short addresses,
    // but either socket can receive arbitrary names, so never intern them globally.
    private const int MaxCachedAddresses = 128;
    private const int MaxCachedLength = 64;
    private readonly Dictionary<string, int> _indices = new(StringComparer.Ordinal);
    private readonly List<(string Name, byte[] Bytes)> _addresses = new();
    private int _next;

    /// <summary>Calls <paramref name="onFloat"/> for every float message in the packet.</summary>
    public void ForEachFloat(ReadOnlySpan<byte> packet, Action<string, float> onFloat) =>
        Read(packet, onFloat, 0);

    private void Read(ReadOnlySpan<byte> p, Action<string, float> onFloat, int depth)
    {
        if (p.Length >= 16 && p[..8].SequenceEqual("#bundle\0"u8))
        {
            if (depth >= MaxDepth)
                return;
            var at = 16;   // after the time tag
            while (at + 4 <= p.Length)
            {
                var size = BinaryPrimitives.ReadInt32BigEndian(p.Slice(at, 4));
                if (size <= 0 || size > p.Length - at - 4)
                    return;
                Read(p.Slice(at + 4, size), onFloat, depth + 1);
                at += 4 + size;
            }
            return;
        }
        if (p.Length == 0 || p[0] != (byte)'/')
            return;
        var end = p.IndexOf((byte)0);
        if (end <= 0)
            return;
        var tags = Padded(end + 1);
        // ",f" then padding: one float argument.
        if (tags + 8 > p.Length || p[tags] != (byte)',' || p[tags + 1] != (byte)'f' || p[tags + 2] != 0)
            return;
        var value = BinaryPrimitives.ReadSingleBigEndian(p.Slice(tags + 4, 4));
        onFloat(ReadAddress(p[..end]), value);
    }

    private string ReadAddress(ReadOnlySpan<byte> bytes)
    {
        // Channels normally arrive in the same order every frame. Always check
        // the bytes first so missing or reordered packets cannot misroute a value.
        if (_next < _addresses.Count && bytes.SequenceEqual(_addresses[_next].Bytes))
            return _addresses[_next++].Name;
        return LookupAddress(bytes);
    }

    private string LookupAddress(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaxCachedLength)
            return Encoding.ASCII.GetString(bytes);

        Span<char> chars = stackalloc char[bytes.Length];
        Encoding.ASCII.GetChars(bytes, chars);
        if (_indices.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(chars, out var index))
        {
            _next = index + 1;
            return _addresses[index].Name;
        }

        var address = new string(chars);
        if (_addresses.Count < MaxCachedAddresses)
        {
            _indices.Add(address, _addresses.Count);
            _addresses.Add((address, bytes.ToArray()));
            _next = _addresses.Count;
        }
        return address;
    }

    /// <summary>Reads the specified address with exactly two boolean arguments (",TT", ",TF", ",FT" or ",FF").</summary>
    public static bool TryReadTwoBools(ReadOnlySpan<byte> p, string address, out bool first, out bool second)
    {
        first = second = false;
        var tags = Padded(address.Length + 1);
        // OSC booleans live in the type tags alone; they carry no argument bytes.
        if (tags + 4 > p.Length || p[tags] != (byte)',' || !IsBool(p[tags + 1]) || !IsBool(p[tags + 2]) ||
            p[tags + 3] != 0 || p[address.Length] != 0 || !Ascii.Equals(p[..address.Length], address))
            return false;
        first = p[tags + 1] == (byte)'T';
        second = p[tags + 2] == (byte)'T';
        return true;
    }

    private static bool IsBool(byte tag) => tag is (byte)'T' or (byte)'F';

    private static int Padded(int n) => (n + 3) & ~3;
}
