using System.Numerics;
using System.Text;

namespace MC1.Core.Mcoimg;

/// <summary>Base91, the text envelope of MCOimg and meshseq.</summary>
public static class Base91
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789!#$%&()*+,./:;<=>?@[]^_`{|}~\"";
    private static readonly sbyte[] DecodeTable = BuildDecodeTable();

    private static sbyte[] BuildDecodeTable()
    {
        var t = new sbyte[128];
        Array.Fill(t, (sbyte)-1);
        for (var i = 0; i < Alphabet.Length; i++) t[Alphabet[i]] = (sbyte)i;
        return t;
    }

    private static int Value(char c) => c < 128 ? DecodeTable[c] : -1;

    public static bool IsEncodedText(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty) return false;
        foreach (var c in text) if (Value(c) < 0) return false;
        return true;
    }

    public static string Encode(ReadOnlySpan<byte> data)
    {
        var o = new StringBuilder(data.Length * 2);
        int queue = 0, bits = 0;
        foreach (var b in data)
        {
            queue |= b << bits;
            bits += 8;
            if (bits < 14) continue;
            var value = queue & 8191;
            var used = value > 88 ? 13 : 14;
            if (used == 14) value = queue & 16383;
            queue >>= used;
            bits -= used;
            o.Append(Alphabet[value % 91]).Append(Alphabet[value / 91]);
        }
        if (bits > 0)
        {
            o.Append(Alphabet[queue % 91]);
            if (bits > 7 || queue > 90) o.Append(Alphabet[queue / 91]);
        }
        return o.ToString();
    }

    /// <summary>Decodes Base91 text; null when it has a character that isn't in the alphabet.</summary>
    public static byte[]? Decode(ReadOnlySpan<char> text)
    {
        var o = new List<byte>(text.Length);
        int value = -1, bits = 0;
        long queue = 0;
        foreach (var c in text)
        {
            var d = Value(c);
            if (d < 0) return null;
            if (value < 0) { value = d; continue; }
            value += d * 91;
            queue |= (long)value << bits;
            bits += (value & 8191) > 88 ? 13 : 14;
            while (bits >= 8)
            {
                o.Add((byte)queue);
                queue >>= 8;
                bits -= 8;
            }
            value = -1;
        }
        if (value >= 0) o.Add((byte)(queue | ((long)value << bits)));
        return o.ToArray();
    }
}

/// <summary>Reads MCOimg v3 fields: least significant bit first, not aligned.</summary>
internal sealed class McoBitReader(byte[] bytes, int byteOffset = 0)
{
    private int _position = byteOffset * 8;

    /// <summary>Bits needed for a value up to <paramref name="value"/> (0 for 0).</summary>
    public static int Width(int value) => value <= 0 ? 0 : 32 - BitOperations.LeadingZeroCount((uint)value);

    public int Read(int bits)
    {
        if (bits is < 0 or > 31 || _position + bits > bytes.Length * 8) throw McoImageException.Damaged();
        var value = 0;
        for (var shift = 0; shift < bits; shift++, _position++)
            value |= ((bytes[_position >> 3] >> (_position & 7)) & 1) << shift;
        return value;
    }

    public bool Bit() => Read(1) != 0;

    public int VarUint()
    {
        long result = 0;
        for (var i = 0; i < 5; i++)
        {
            var b = Read(8);
            result |= (long)(b & 127) << (i * 7);
            // Anything past the largest picture can't be a valid length.
            if ((b & 128) == 0) return result <= int.MaxValue ? (int)result : throw McoImageException.Damaged();
        }
        throw McoImageException.Damaged();
    }

    public int Prefix(int limit)
    {
        for (var length = 0; length < limit; length++) if (Read(1) == 0) return length;
        return limit;
    }

    public int Compact() => Prefix(3) switch { 0 => Read(2), 1 => Read(4) + 4, 2 => Read(8) + 20, _ => VarUint() };

    public int Range(int maximum)
    {
        if (maximum < 0) throw McoImageException.Damaged();
        var value = maximum <= 7 ? Read(Width(maximum)) : Compact();
        return value <= maximum ? value : throw McoImageException.Damaged();
    }

    public int Bounded(int maximum)
    {
        if (maximum < 0) throw McoImageException.Damaged();
        if (maximum <= 7) return Range(maximum);
        int value;
        switch (Prefix(3))
        {
            case 0: value = Read(2); break;
            case 1: value = Read(4) + 4; break;
            case 2: value = Read(8) + 20; break;
            default:
                if (maximum < 276) throw McoImageException.Damaged();
                value = Read(Width(maximum - 276)) + 276;
                break;
        }
        return value <= maximum ? value : throw McoImageException.Damaged();
    }

    public int Signed()
    {
        long e = Compact();
        return (int)((e & 1) == 0 ? e / 2 : -(e + 1) / 2);
    }

    public void Finish()
    {
        if (Read((8 - _position % 8) % 8) != 0 || _position != bytes.Length * 8) throw McoImageException.Damaged();
    }
}

internal sealed class McoBitWriter
{
    private readonly List<byte> _bytes = [];
    private int _position;

    public byte[] ToArray() => _bytes.ToArray();
    public int ByteCount => _bytes.Count;

    public void Write(int value, int bits)
    {
        for (var shift = 0; shift < bits; shift++, _position++)
        {
            if ((_position & 7) == 0) _bytes.Add(0);
            _bytes[_position >> 3] |= (byte)(((value >> shift) & 1) << (_position & 7));
        }
    }

    public void VarUint(int value)
    {
        var rest = (uint)value;
        do
        {
            var b = rest & 127;
            rest >>= 7;
            if (rest != 0) b |= 128;
            Write((int)b, 8);
        } while (rest != 0);
    }

    public void Compact(int value)
    {
        if (value <= 3) { Write(0, 1); Write(value, 2); }
        else if (value <= 19) { Write(1, 2); Write(value - 4, 4); }
        else if (value <= 275) { Write(3, 3); Write(value - 20, 8); }
        else { Write(7, 3); VarUint(value); }
    }

    public void Bounded(int value, int maximum)
    {
        if (maximum <= 7) Write(value, McoBitReader.Width(maximum));
        else if (value <= 275) Compact(value);
        else { Write(7, 3); Write(value - 276, McoBitReader.Width(maximum - 276)); }
    }
}

/// <summary>Reads MCOimg v4 fields.</summary>
internal sealed class McoV4BitReader(byte[] bytes)
{
    private int _offset;
    public int Remaining => bytes.Length * 8 - _offset;

    public int Read(int bits)
    {
        if (bits is < 0 or > 31 || bits > Remaining) throw McoImageException.Damaged();
        var value = 0;
        for (var shift = 0; shift < bits; shift++, _offset++)
            value |= ((bytes[_offset >> 3] >> (_offset & 7)) & 1) << shift;
        return value;
    }

    public bool Bit() => Read(1) != 0;

    public int Signed(int bits)
    {
        var v = Read(bits);
        return (v & 1) == 0 ? v >> 1 : -(v >> 1) - 1;
    }

    public int Compact()
    {
        if (!Bit()) return Read(2);
        if (!Bit()) return Read(4) + 4;
        if (!Bit()) return Read(8) + 20;
        var v = VarUint();
        return v > 275 ? v : throw McoImageException.Damaged();
    }

    public int VarUint()
    {
        long value = 0;
        for (var i = 0; i < 5; i++)
        {
            var b = Read(8);
            var payload = b & 0x7F;
            value |= (long)payload << (i * 7);
            if ((b & 0x80) != 0) continue;
            if (i > 0 && payload == 0) throw McoImageException.Damaged();
            // Counts this large never fit the expansion limits; clamp so later sums can't overflow.
            return (int)Math.Min(value, int.MaxValue / 4);
        }
        throw McoImageException.Damaged();
    }

    public byte[] Data(int count)
    {
        if (count < 0 || count > Remaining / 8) throw McoImageException.Damaged();
        var o = new byte[count];
        for (var i = 0; i < count; i++) o[i] = (byte)Read(8);
        return o;
    }

    public void FinishByte()
    {
        var rest = _offset % 8;
        if (rest != 0 && Read(8 - rest) != 0) throw McoImageException.Damaged();
    }
}
