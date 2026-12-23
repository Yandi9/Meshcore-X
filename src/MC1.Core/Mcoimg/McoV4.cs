using System.Text;

namespace MC1.Core.Mcoimg;

/// <summary>MCOimg version 4: drawings made of shapes, text and pixel images (port of MeshCore One's MCOImageV4Codec).</summary>
public static class McoV4
{
    /// <summary>Decodes a body that starts with the packet nonce.</summary>
    public static McoDocument DecodeBody(byte[] body)
    {
        if (body.Length == 0) throw McoImageException.Damaged();
        try { return new McoV4Parser(body[1..]).Decode(); }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or OverflowException) { throw McoImageException.Damaged(); }
    }

    /// <summary>Puts a version 3 pixel image into a version 4 drawing, which channels send as a datagram.</summary>
    public static byte[] WrapV3Body(byte[] body) => WrapV3Body(body, McoV3.DecodeBody(body));

    internal static byte[] WrapV3Body(byte[] body, McoRaster image)
    {
        var w = new McoBitWriter();
        w.Write(1, 2); // mixed mode
        w.Write(image.Profile, 4);
        McoV3.WriteDimensions(w, image.Width, image.Height);
        w.Write(image.TransparentColor is null ? 0 : 1, 1);
        if (image.TransparentColor is not null) w.Write(0, 1);
        w.Write(15, 4); // extended
        w.Write(14, 4); // raster
        foreach (var size in new[] { image.Width, image.Height })
        {
            var margin = McoV4Parser.Margin(size);
            w.Write(margin, McoV4Parser.Bits(size + 2 * margin - 1));
        }
        w.Write(body[1] >> 4, 4);
        w.Compact(body.Length - 2);
        for (var i = 2; i < body.Length; i++) w.Write(body[i], 8);
        w.Write(0, 4); // end
        return [body[0], .. w.ToArray()];
    }
}

internal sealed class McoV4Parser(byte[] data)
{
    private const int MaximumGroupDepth = 64;
    private static readonly int[] ShortWidths = [3, 4, 5, 6];
    private readonly McoV4BitReader _reader = new(data);
    private int _width, _height, _profile, _mode, _xBits, _yBits, _scalarBits, _colorBits;
    private int _figuresLeft = 4096, _textFiguresLeft = 64, _textUnitsLeft = 1024, _groupDepth;

    private struct State
    {
        public McoStyle Style;
        public int Alignment;
        public int FontSize;
    }

    internal static int Margin(int size) => Math.Min(16, Math.Max(1, (size + 7) / 8));
    internal static int Bits(int maximum) => Math.Max(1, McoBitReader.Width(maximum));

    public McoDocument Decode()
    {
        _mode = _reader.Read(2);
        if (_mode > 1) throw McoImageException.Unsupported();
        _profile = _reader.Read(4);
        (_width, _height) = Dimensions();
        _xBits = Bits(_width + 2 * Margin(_width) - 1);
        _yBits = Bits(_height + 2 * Margin(_height) - 1);
        _scalarBits = Bits(Math.Max(_width, _height) - 1);
        _colorBits = Bits(McoPalette.Count(_profile) - 1);
        var background = _reader.Bit() ? OptionalColor() : McoPalette.White(_profile);
        var state = new State
        {
            Style = new McoStyle(null, McoPalette.Black(_profile), 1),
            Alignment = 0,
            FontSize = Math.Max(1, _width * 12 / 100),
        };
        var figures = Stream(null, ref state);
        if (_mode == 1 && !figures.Any(f => f is McoFigure.Pixels)) throw McoImageException.Damaged();
        _reader.FinishByte();
        string? target = null;
        uint? reply = null;
        if (_reader.Remaining > 0)
        {
            var flags = _reader.Read(8);
            if ((flags & ~3) != 0) throw McoImageException.Damaged();
            if ((flags & 1) != 0)
            {
                var count = _reader.VarUint();
                if (count <= 0) throw McoImageException.Damaged();
                target = StrictUtf8(_reader.Data(count));
            }
            if ((flags & 2) != 0)
                reply = (uint)_reader.Read(8) | ((uint)_reader.Read(8) << 8) | ((uint)_reader.Read(8) << 16) | ((uint)_reader.Read(8) << 24);
            if (_reader.Remaining != 0) throw McoImageException.Damaged();
        }
        return new McoDocument(_width, _height, _profile, background, figures, target, reply);
    }

    private static readonly UTF8Encoding Strict = new(false, true);
    internal static string StrictUtf8(byte[] bytes)
    {
        try { return Strict.GetString(bytes); }
        catch (DecoderFallbackException) { throw McoImageException.Damaged(); }
    }

    private List<McoFigure> Stream(int? count, ref State state)
    {
        var figures = new List<McoFigure>();
        var history = new List<McoFigure>();
        while (count is null || figures.Count < count)
        {
            var opcode = _reader.Read(4);
            IReadOnlyList<McoFigure> next = [];
            switch (opcode)
            {
                case 0:
                    if (count is not null) throw McoImageException.Damaged();
                    return figures;
                case 1: state.Style = state.Style with { FillColor = OptionalColor() }; break;
                case 2: state.Style = state.Style with { StrokeColor = OptionalColor() }; break;
                case 3: state.Style = state.Style with { StrokeWidth = _reader.Read(_scalarBits) + 1 }; break;
                case 12:
                case 14:
                {
                    if (history.Count == 0) throw McoImageException.Damaged();
                    var delta = Translation(opcode == 14);
                    Consume(history[^1]);
                    next = [history[^1].Translated(delta.X, delta.Y, state.Style)];
                    break;
                }
                case 15: next = Extended(history, count is not null, ref state); break;
                default:
                    Consume(1);
                    next = [Figure(opcode, state.Style)];
                    break;
            }
            if (count is { } c && next.Count > c - figures.Count) throw McoImageException.Damaged();
            foreach (var f in next)
            {
                Validate(f);
                figures.Add(f);
                if (f is not McoFigure.Pixels) history.Add(f);
            }
        }
        return figures;
    }

    private (int, int) Dimensions()
    {
        int w, h;
        switch (_reader.Read(2))
        {
            case 0:
                w = _reader.Read(6) + 1;
                return (w, w);
            case 1:
                w = _reader.Read(5) + 1;
                h = _reader.Read(5) + 1;
                return w != h ? (w, h) : throw McoImageException.Damaged();
            case 2:
                w = _reader.Read(6) + 1;
                h = _reader.Read(6) + 1;
                return w != h && (w > 32 || h > 32) ? (w, h) : throw McoImageException.Damaged();
            default:
                var rectangle = _reader.Bit();
                w = _reader.Read(8) + 1;
                h = rectangle ? _reader.Read(8) + 1 : w;
                return Math.Max(w, h) > 64 && (!rectangle || w != h) ? (w, h) : throw McoImageException.Damaged();
        }
    }

    private int? OptionalColor() => _reader.Bit() ? McoPalette.FromStored(_reader.Read(_colorBits), _profile) : null;
    private McoPoint Point() => new(Coordinate(_width, _xBits), Coordinate(_height, _yBits));

    private int Coordinate(int size, int bits)
    {
        var code = _reader.Read(bits);
        return code < size + 2 * Margin(size) ? code - Margin(size) : throw McoImageException.Damaged();
    }

    private int ShortWidth() => ShortWidths[_reader.Read(2)];

    private McoPoint Translation(bool isShort)
    {
        int? bits = isShort ? ShortWidth() : null;
        return new McoPoint(_reader.Signed(bits ?? _xBits + 1), _reader.Signed(bits ?? _yBits + 1));
    }

    private void Consume(int count)
    {
        if (count > _figuresLeft) throw McoImageException.Unsupported();
        _figuresLeft -= count;
    }

    private void Consume(McoFigure figure, int copies = 1)
    {
        var cost = figure.ExpandedCost(_figuresLeft, _textFiguresLeft, _textUnitsLeft);
        if ((cost.Figures > 0 && copies > _figuresLeft / cost.Figures)
            || (cost.TextFigures > 0 && copies > _textFiguresLeft / cost.TextFigures)
            || (cost.TextUnits > 0 && copies > _textUnitsLeft / cost.TextUnits)) throw McoImageException.Unsupported();
        _figuresLeft -= copies * cost.Figures;
        _textFiguresLeft -= copies * cost.TextFigures;
        _textUnitsLeft -= copies * cost.TextUnits;
    }

    // MARK: Shapes

    private McoFigure Figure(int opcode, McoStyle style)
    {
        switch (opcode)
        {
            case 4: return new McoFigure.Dot(Point(), style);
            case 5: return new McoFigure.Line(Point(), Point(), style);
            case 6: return new McoFigure.Rectangle(Point(), Point(), Point(), style);
            case 7: return new McoFigure.Ellipse(Point(), Point(), Point(), style);
            case 8:
            case 13:
            {
                var swapped = _reader.Bit();
                McoPoint a = Point(), b = Point();
                var c = swapped ? new McoPoint(b.X, a.Y) : new McoPoint(a.X, b.Y);
                return opcode == 8 ? new McoFigure.Rectangle(a, b, c, style) : new McoFigure.Ellipse(a, b, c, style);
            }
            case 9:
            case 10: return PathFigure(opcode == 10, style);
            case 11:
            {
                var closed = _reader.Bit();
                McoPoint a = Point(), b = Point();
                return new McoFigure.Wave(a, b, Depth(), closed, style);
            }
            default: throw McoImageException.Damaged();
        }
    }

    private int Depth()
    {
        var negative = _reader.Bit();
        var magnitude = _reader.Read(_scalarBits) + 1;
        return negative ? -magnitude : magnitude;
    }

    private List<McoPoint> PointSequence(int count)
    {
        var bits = ShortWidth();
        var points = new List<McoPoint> { Point() };
        for (var i = 1; i < count; i++)
        {
            var next = points[^1].Moved(_reader.Signed(bits), _reader.Signed(bits));
            Validate(next);
            points.Add(next);
        }
        return points;
    }

    private int PathCount(bool closed) => _reader.Compact() + (closed ? 3 : 2);

    private McoFigure PathFigure(bool delta, McoStyle style)
    {
        var closed = _reader.Bit();
        int? bits = delta ? ShortWidth() : null;
        var count = PathCount(closed);
        var points = new List<McoPoint> { Point() };
        while (points.Count < count)
        {
            if (bits is { } b)
            {
                var p = points[^1];
                var x = _reader.Bit() ? Coordinate(_width, _xBits) : p.X + _reader.Signed(b);
                var y = _reader.Bit() ? Coordinate(_height, _yBits) : p.Y + _reader.Signed(b);
                var next = new McoPoint(x, y);
                Validate(next);
                points.Add(next);
            }
            else points.Add(Point());
        }
        return new McoFigure.Path(points, closed, style);
    }

    private McoFigure OrthogonalPath(McoStyle style)
    {
        var closed = _reader.Bit();
        var bits = ShortWidth();
        var count = PathCount(closed);
        var points = new List<McoPoint> { Point() };
        while (points.Count < count)
        {
            var vertical = _reader.Bit();
            var delta = _reader.Signed(bits);
            var next = points[^1].Moved(vertical ? 0 : delta, vertical ? delta : 0);
            Validate(next);
            points.Add(next);
        }
        return new McoFigure.Path(points, closed, style);
    }

    private McoFigure BoundsPath(bool delta, McoStyle style)
    {
        var closed = _reader.Bit();
        int? bits = delta ? ShortWidth() : null;
        var count = PathCount(closed);
        var origin = Point();
        var w = _reader.Read(_xBits) + 1;
        var h = _reader.Read(_yBits) + 1;
        Validate(origin.Moved(w - 1, h - 1));
        int xBits = Bits(w - 1), yBits = Bits(h - 1);
        var points = new List<McoPoint>();
        while (points.Count < count)
        {
            var next = bits is { } b && points.Count > 0
                ? points[^1].Moved(_reader.Signed(b), _reader.Signed(b))
                : new McoPoint(_reader.Read(xBits), _reader.Read(yBits));
            if (next.X < 0 || next.X >= w || next.Y < 0 || next.Y >= h) throw McoImageException.Damaged();
            points.Add(next);
        }
        return new McoFigure.Path(points.Select(p => origin.Moved(p.X, p.Y)).ToArray(), closed, style);
    }

    private List<McoFigure> Dots(McoStyle style)
    {
        int? bits = _reader.Bit() ? ShortWidth() : null;
        var count = _reader.Compact() + 2;
        if (count - 1 > _reader.Remaining / (bits is { } s ? 2 * s : _xBits + _yBits)) throw McoImageException.Damaged();
        Consume(count);
        var points = new List<McoPoint> { Point() };
        while (points.Count < count)
        {
            var next = bits is { } b ? points[^1].Moved(_reader.Signed(b), _reader.Signed(b)) : Point();
            Validate(next);
            points.Add(next);
        }
        return points.Select(McoFigure (p) => new McoFigure.Dot(p, style)).ToList();
    }

    private McoFigure Text(ref State state)
    {
        var origin = Point();
        var mask = _reader.Read(3);
        int? width = (mask & 1) != 0 ? _reader.Read(_xBits) + 1 : null;
        if ((mask & 2) != 0) state.Alignment = _reader.Read(2);
        if (state.Alignment >= 3) throw McoImageException.Damaged();
        if ((mask & 4) != 0) state.FontSize = _reader.Read(_scalarBits) + 1;
        var bitLength = _reader.Compact();
        if (bitLength > _reader.Remaining) throw McoImageException.Damaged();
        var bytes = new byte[(bitLength + 7) / 8];
        for (var i = 0; i < bitLength; i++) if (_reader.Bit()) bytes[i / 8] |= (byte)(1 << (7 - i % 8));
        return new McoFigure.Text(origin, width, state.Alignment, state.FontSize, McoText.Decode(bytes, bitLength), state.Style);
    }

    private McoFigure Raster()
    {
        var origin = Point();
        var header = (_reader.Read(4) << 4) | _profile;
        var count = _reader.Compact();
        if (count < 2) throw McoImageException.Damaged();
        var image = McoV3.DecodeBodyWithoutNonce([(byte)header, .. _reader.Data(count)]);
        return image.Profile == _profile ? new McoFigure.Pixels(origin, image) : throw McoImageException.Damaged();
    }

    // MARK: Extended commands

    private IReadOnlyList<McoFigure> Extended(List<McoFigure> history, bool nested, ref State state)
    {
        var opcode = _reader.Read(4);
        if (opcode is not (9 or 10 or 11 or 12 or 13 or 15)) Consume(1);
        var style = state.Style;
        switch (opcode)
        {
            case 0:
            {
                var p = PointSequence(2);
                return [new McoFigure.Line(p[0], p[1], style)];
            }
            case 1:
            {
                var vertical = _reader.Bit();
                var bits = ShortWidth();
                var start = Point();
                var delta = _reader.Signed(bits);
                return [new McoFigure.Line(start, start.Moved(vertical ? 0 : delta, vertical ? delta : 0), style)];
            }
            case 2:
            {
                var ellipse = _reader.Bit();
                var p = PointSequence(3);
                return [ellipse ? new McoFigure.Ellipse(p[0], p[1], p[2], style) : new McoFigure.Rectangle(p[0], p[1], p[2], style)];
            }
            case 3:
            {
                var closed = _reader.Bit();
                var depth = Depth();
                var p = PointSequence(2);
                return [new McoFigure.Wave(p[0], p[1], depth, closed, style)];
            }
            case 4: return [OrthogonalPath(style)];
            case 5: return [BoundsPath(false, style)];
            case 6: return [BoundsPath(true, style)];
            case 7:
            {
                var vertical = _reader.Bit();
                var first = vertical ? Coordinate(_width, _xBits) : Coordinate(_height, _yBits);
                var start = vertical ? Coordinate(_height, _yBits) : Coordinate(_width, _xBits);
                var end = vertical ? Coordinate(_height, _yBits) : Coordinate(_width, _xBits);
                return [vertical ? new McoFigure.Line(new(first, start), new(first, end), style) : new McoFigure.Line(new(start, first), new(end, first), style)];
            }
            case 8:
            {
                McoPoint a = Point(), b = Point();
                return [new McoFigure.Ellipse(a, b, EllipseThird(a, b, Depth()), style)];
            }
            case 9:
            {
                var distance = _reader.Read(3) + 1;
                if (distance < 2 || distance > history.Count) throw McoImageException.Damaged();
                var delta = Translation(_reader.Bit());
                var previous = history[^distance];
                Consume(previous);
                return [previous.Translated(delta.X, delta.Y, style)];
            }
            case 10: return Dots(style);
            case 11:
            {
                var mask = _reader.Read(3);
                if (mask == 0) throw McoImageException.Damaged();
                if ((mask & 1) != 0) style = style with { FillColor = OptionalColor() };
                if ((mask & 2) != 0) style = style with { StrokeColor = OptionalColor() };
                if ((mask & 4) != 0) style = style with { StrokeWidth = _reader.Read(_scalarBits) + 1 };
                state.Style = style;
                return [];
            }
            case 12: return RepeatedColors(history, ref state);
            case 13:
            {
                var count = _reader.Compact() + 1;
                if (_groupDepth >= MaximumGroupDepth) throw McoImageException.Unsupported();
                _groupDepth++;
                var inner = state;
                var figures = Stream(count, ref inner);
                _groupDepth--;
                return [new McoFigure.Group(figures, state.Style)];
            }
            case 14:
                if (_mode != 1 || nested) throw McoImageException.Damaged();
                return [Raster()];
            default:
            {
                if (_reader.Read(4) != 0) throw McoImageException.Unsupported();
                var text = Text(ref state);
                Consume(text);
                return [text];
            }
        }
    }

    private List<McoFigure> RepeatedColors(List<McoFigure> history, ref State state)
    {
        if (history.Count == 0) throw McoImageException.Damaged();
        var previous = history[^1];
        var stroke = _reader.Bit();
        var delta = Translation(_reader.Bit());
        var count = _reader.Compact() + 2;
        var hasColors = _reader.Bit();
        if (hasColors && count - 1 > _reader.Remaining) throw McoImageException.Damaged();
        Consume(previous, count);
        var baseStyle = state.Style;
        var current = baseStyle;
        var figures = new List<McoFigure>(count);
        for (var i = 0; i < count; i++)
        {
            if (i > 0 && hasColors) current = stroke ? baseStyle with { StrokeColor = OptionalColor() } : baseStyle with { FillColor = OptionalColor() };
            var f = previous.Translated(delta.X, delta.Y, current);
            Validate(f);
            figures.Add(f);
            previous = f;
        }
        state.Style = current;
        return figures;
    }

    private static McoPoint EllipseThird(McoPoint a, McoPoint b, int depth)
    {
        int dx = b.X - a.X, dy = b.Y - a.Y, squared = dx * dx + dy * dy, length = (int)Math.Sqrt(squared);
        if (length <= 0 || length * length != squared) throw McoImageException.Damaged();
        int denominator = 2 * length, nx = (a.X + b.X) * length - 2 * dy * depth, ny = (a.Y + b.Y) * length + 2 * dx * depth;
        if (nx % denominator != 0 || ny % denominator != 0) throw McoImageException.Damaged();
        return new McoPoint(nx / denominator, ny / denominator);
    }

    // MARK: Validation

    private void Validate(McoPoint p)
    {
        if (p.X < -Margin(_width) || p.X >= _width + Margin(_width) || p.Y < -Margin(_height) || p.Y >= _height + Margin(_height))
            throw McoImageException.Damaged();
    }

    private void Validate(McoFigure figure)
    {
        var limit = Math.Max(_width, _height);
        if (figure.Style.StrokeWidth < 1 || figure.Style.StrokeWidth > limit) throw McoImageException.Damaged();
        switch (figure)
        {
            case McoFigure.Dot f:
                Validate(f.Point);
                if (f.Look.StrokeColor is null) throw McoImageException.Damaged();
                break;
            case McoFigure.Line f: Validate(f.Start); Validate(f.End); break;
            case McoFigure.Rectangle f: ValidateTriple(f.First, f.Second, f.Third); break;
            case McoFigure.Ellipse f: ValidateTriple(f.First, f.Second, f.Third); break;
            case McoFigure.Path f:
                if (f.Points.Count < (f.Closed ? 3 : 2)) throw McoImageException.Damaged();
                foreach (var p in f.Points) Validate(p);
                break;
            case McoFigure.Wave f:
                Validate(f.Start);
                Validate(f.End);
                if (f.Depth == 0 || Math.Abs(f.Depth) > limit) throw McoImageException.Damaged();
                break;
            case McoFigure.Text f:
                Validate(f.Origin);
                if (f.Width is { } w && (w < 1 || w > _width)) throw McoImageException.Damaged();
                if (f.FontSize < 1 || f.FontSize > limit) throw McoImageException.Damaged();
                break;
            case McoFigure.Group f: foreach (var c in f.Figures) Validate(c); break;
            case McoFigure.Pixels f: Validate(f.Origin); break;
        }
    }

    private void ValidateTriple(McoPoint a, McoPoint b, McoPoint c)
    {
        Validate(a);
        Validate(b);
        Validate(c);
        if (a == b || a == c || b == c) throw McoImageException.Damaged();
    }
}
