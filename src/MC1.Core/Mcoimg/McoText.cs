using System.Text;

namespace MC1.Core.Mcoimg;

internal sealed record McoTextModel(int[] Primary, int[] Extension, int[] Start, int[] PunctuationStart, int[] Top4, IReadOnlyDictionary<int, int> Uppercase)
{
    public int[] Symbols { get; } = [.. Primary, .. Extension];
}

internal static partial class McoTextModels
{
    public const int Generation = 0;
    public static McoTextModel[] All => s_all ??= [En, Ru, Fr, De, It, Uk, Be];
    private static McoTextModel[]? s_all;
    public static readonly int[] Punctuation =
    [
        0x20, 0x2E, 0x2C, 0x21, 0x3F, 0x3A, 0x3B, 0x2D, 0x2014, 0x5F, 0x27, 0x22, 0xAB, 0xBB, 0x201C, 0x201D,
        0x201E, 0x2018, 0x2019, 0x28, 0x29, 0x5B, 0x5D, 0x2F, 0x5C, 0x40, 0x23, 0x25, 0x26, 0x2B, 0x3D, 0x0A,
    ];
}

/// <summary>MCOtxt: compressed text inside version 4 drawings.</summary>
internal static class McoText
{
    public static string Decode(byte[] data, int bitLength)
    {
        if (bitLength < 0 || bitLength > data.Length * 8) throw McoImageException.Damaged();
        return new Decoder(data, bitLength).Decode();
    }

    private enum Context { Start, Punctuation, Symbol }

    private sealed class Decoder(byte[] data, int limit)
    {
        private readonly StringBuilder _output = new();
        private int _offset, _languageA, _language, _previous = -1;
        private int? _languageB;
        private Context _context = Context.Start;
        private bool _shift, _capitals;

        private int Remaining => limit - _offset;

        private int Read(int count)
        {
            if (count > Remaining) throw McoImageException.Damaged();
            var v = 0;
            for (var i = 0; i < count; i++, _offset++) v = (v << 1) | ((data[_offset >> 3] >> (7 - (_offset & 7))) & 1);
            return v;
        }

        private bool Bit() => Read(1) != 0;
        private int HeaderField() => Read(3) is var v && v == 7 ? 7 + Read(8) : v;

        public string Decode()
        {
            if (HeaderField() != 1) throw McoImageException.Unsupported();
            var generation = HeaderField();
            int first = Read(3), second = Read(3);
            if (first == 7)
            {
                if (second == 1)
                {
                    if (Read(4) != 0 || Remaining % 8 != 0) throw McoImageException.Damaged();
                    return Utf8(Remaining / 8);
                }
                if (second != 0) throw McoImageException.Damaged();
                _languageA = Read(8);
                var partner = Read(8);
                _languageB = partner == 255 ? null : partner;
            }
            else
            {
                _languageA = first;
                _languageB = second == 7 ? null : second;
            }
            var models = McoTextModels.All;
            if (_languageA >= models.Length || _languageB >= models.Length) throw McoImageException.Damaged();
            if (generation != McoTextModels.Generation) throw McoImageException.Unsupported();
            _language = _languageA;
            while (Remaining > 0) Token(models[_language]);
            if (_shift) throw McoImageException.Damaged();
            return _output.ToString();
        }

        private int TokenPrefix()
        {
            for (var i = 0; i < 6; i++) if (!Bit()) return i;
            return 6;
        }

        private void Token(McoTextModel model)
        {
            switch (TokenPrefix())
            {
                case 0:
                {
                    var rank = !Bit() ? 0 : !Bit() ? 1 : Bit() ? 3 : 2;
                    int index;
                    if (_context == Context.Start) index = model.Start[rank];
                    else if (_context == Context.Punctuation) index = model.PunctuationStart[rank];
                    else
                    {
                        var i = Array.IndexOf(model.Symbols, _previous);
                        if (_previous < 0 || i < 0) throw McoImageException.Damaged();
                        index = model.Top4[i * 4 + rank];
                    }
                    Emit(model.Symbols[index], model);
                    break;
                }
                case 1: Emit(model.Primary[Read(5)], model); break;
                case 2:
                {
                    RequireNoShift();
                    var rune = McoTextModels.Punctuation[Read(5)];
                    Append(rune);
                    if (rune == 0x0A) Reset();
                    else if (rune == 0x20) { if (_context != Context.Symbol) Reset(); }
                    else { _context = Context.Punctuation; _previous = -1; }
                    break;
                }
                case 3:
                {
                    var i = Read(5);
                    if (i >= model.Extension.Length) throw McoImageException.Damaged();
                    Emit(model.Extension[i], model);
                    break;
                }
                case 4:
                    RequireNoShift();
                    _shift = true;
                    break;
                case 5:
                    RequireNoShift();
                    if (_languageB is not { } b || (_language != _languageA && _language != b)) throw McoImageException.Damaged();
                    _language = _language == _languageA ? b : _languageA;
                    Reset();
                    break;
                default: Extended(); break;
            }
        }

        private void Extended()
        {
            RequireNoShift();
            switch (Read(3))
            {
                case 0:
                    var next = Read(8);
                    if (next >= McoTextModels.All.Length) throw McoImageException.Damaged();
                    _language = next;
                    Reset();
                    break;
                case 1: Reset(); break;
                case 2:
                    _output.Append(Utf8(Read(5) + 1));
                    Reset();
                    break;
                case 3: _capitals = !_capitals; break;
                default: throw McoImageException.Damaged();
            }
        }

        private void Emit(int rune, McoTextModel model)
        {
            var hasUpper = model.Uppercase.TryGetValue(rune, out var upper);
            if (_shift && !hasUpper) throw McoImageException.Damaged();
            Append(hasUpper && _capitals != _shift ? upper : rune);
            _context = Context.Symbol;
            _previous = rune;
            _shift = false;
        }

        private void Append(int rune) => _output.Append(Rune.IsValid(rune) ? new Rune(rune).ToString() : throw McoImageException.Damaged());

        private string Utf8(int count)
        {
            if (count > Remaining / 8) throw McoImageException.Damaged();
            var bytes = new byte[count];
            for (var i = 0; i < count; i++) bytes[i] = (byte)Read(8);
            return McoV4Parser.StrictUtf8(bytes);
        }

        private void RequireNoShift() { if (_shift) throw McoImageException.Damaged(); }
        private void Reset() { _context = Context.Start; _previous = -1; }
    }
}
