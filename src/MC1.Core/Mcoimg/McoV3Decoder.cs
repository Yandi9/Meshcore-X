namespace MC1.Core.Mcoimg;

/// <summary>MCOimg version 3: compressed pixel images (port of MeshCore One's MCOImageV3Codec).</summary>
public static partial class McoV3
{
    internal const int MaximumDimension = 256;
    private const int TransparentFlag = 0x80;
    private const int ImplicitWhiteFlag = 0x40;
    private const int ContextMask = 31;
    private const int ContainerShift = 5;

    private enum Container { Block, CompactBlock, BoundsBlock, CompactBoundsBlock, Regions, CompactRegions, Solid, SolidRects }

    private enum Algorithm
    {
        RawGlobal, RawLocal, Rle, Sparse, BiColor, RowRepeat, Lz, Quadtree, Bitplanes, AdaptiveBitplanes, DirectBitplanes,
        CompactRowDelta, DirectRowDelta, RowDelta, VarRle, VarSparse,
    }

    private static bool IsCompact(Algorithm a) => a is Algorithm.RawGlobal or Algorithm.RawLocal or Algorithm.BiColor;
    private static bool UsesBackground(Algorithm a) => a is Algorithm.Sparse or Algorithm.VarSparse or Algorithm.BiColor;

    private readonly record struct Bounds(int X, int Y, int Width, int Height);

    /// <summary>Decodes a body that starts with the packet nonce.</summary>
    public static McoRaster DecodeBody(byte[] body) => Decode(body, 1);

    /// <summary>Decodes a body that starts at the header (a picture inside a version 4 drawing).</summary>
    public static McoRaster DecodeBodyWithoutNonce(byte[] body) => Decode(body, 0);

    private static McoRaster Decode(byte[] body, int offset)
    {
        if (body.Length < offset + 3) throw McoImageException.Damaged();
        try { return DecodeCore(body, offset); }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or OverflowException) { throw McoImageException.Damaged(); }
    }

    private static McoRaster DecodeCore(byte[] body, int offset)
    {
        int header = body[offset];
        var profile = header & 0x0F;
        var scan = (header >> 4) & 3;
        var implicitWhite = (header & ImplicitWhiteFlag) != 0;
        var reader = new McoBitReader(body, offset + 1);
        var (width, height) = ReadDimensions(reader);
        var containerByte = reader.Read(8);
        var container = (Container)(containerByte >> ContainerShift);
        var context = containerByte & ContextMask;
        var isBlock = container <= Container.CompactBoundsBlock;
        if (isBlock && context > (int)Algorithm.VarSparse) throw McoImageException.Unsupported();
        var algorithm = (Algorithm)(isBlock ? context : 0);
        if ((container == Container.Block && IsCompact(algorithm)) || (container == Container.CompactBlock && !IsCompact(algorithm)))
            throw McoImageException.Damaged();
        var requiresHorizontal = container == Container.CompactBlock || container >= Container.Regions
            || (container == Container.CompactBoundsBlock && IsCompact(algorithm)) || algorithm == Algorithm.Quadtree;
        if (requiresHorizontal && scan != 0) throw McoImageException.Damaged();
        if (implicitWhite && container < Container.BoundsBlock && !UsesBackground(algorithm)) throw McoImageException.Damaged();
        var d = new Decoder(reader, width, height, profile, implicitWhite);
        int? transparent = (header & TransparentFlag) != 0 ? d.Color() : null;
        var pixels = d.Pixels(container, algorithm, scan, context);
        reader.Finish();
        return new McoRaster(width, height, profile, pixels, transparent);
    }

    private static (int, int) ReadDimensions(McoBitReader r)
    {
        int w, h;
        switch (r.Read(2))
        {
            case 0:
                w = r.Read(6) + 1;
                return (w, w);
            case 1:
                w = r.Read(5) + 1;
                h = r.Read(5) + 1;
                return w != h ? (w, h) : throw McoImageException.Damaged();
            case 2:
                w = r.Read(6) + 1;
                h = r.Read(6) + 1;
                return w != h && (w > 32 || h > 32) ? (w, h) : throw McoImageException.Damaged();
            default:
                var rectangle = r.Bit();
                w = r.Read(8) + 1;
                h = rectangle ? r.Read(8) + 1 : w;
                return (rectangle ? w != h && (w > 64 || h > 64) : w > 64) ? (w, h) : throw McoImageException.Damaged();
        }
    }

    /// <summary>The order pixels are stored in: rows (0), columns (1), and both back-and-forth (2 rows, 3 columns).</summary>
    private static int[] ScanIndexes(int width, int height, int scan)
    {
        var o = new int[width * height];
        if (scan == 0) { for (var i = 0; i < o.Length; i++) o[i] = i; return o; }
        var vertical = scan is 1 or 3;
        int outer = vertical ? width : height, inner = vertical ? height : width, n = 0;
        for (var major = 0; major < outer; major++)
            for (var minor = 0; minor < inner; minor++)
            {
                var c = scan >= 2 && major % 2 != 0 ? inner - minor - 1 : minor;
                o[n++] = vertical ? c * width + major : major * width + c;
            }
        return o;
    }

    private static int[] FromScan(int[] linear, int width, int height, int scan)
    {
        if (scan == 0) return linear;
        var o = new int[linear.Length];
        var order = ScanIndexes(width, height, scan);
        for (var i = 0; i < order.Length; i++) o[order[i]] = linear[i];
        return o;
    }

    private sealed class Decoder(McoBitReader reader, int width, int height, int profile, bool implicitWhite)
    {
        public int Color() => McoPalette.FromStored(reader.Read(McoPalette.Bits(profile)), profile);
        private int Background() => implicitWhite ? McoPalette.White(profile) : Color();

        // MARK: Containers

        public int[] Pixels(Container container, Algorithm algorithm, int scan, int context)
        {
            switch (container)
            {
                case Container.Block:
                case Container.CompactBlock:
                    return FromScan(Block(width, height, algorithm, scan), width, height, scan);
                case Container.BoundsBlock:
                case Container.CompactBoundsBlock:
                {
                    var background = Background();
                    var b = Geometry(container == Container.CompactBoundsBlock);
                    var linear = Block(b.Width, b.Height, algorithm, scan, background);
                    var result = Filled(background);
                    Place(linear, b, scan, result);
                    return result;
                }
                case Container.Regions:
                case Container.CompactRegions:
                    return Regions(context + 1, container == Container.CompactRegions);
                case Container.Solid:
                {
                    if (implicitWhite)
                    {
                        if (context != 0) throw McoImageException.Damaged();
                        return Filled(McoPalette.White(profile));
                    }
                    var bits = McoPalette.Bits(profile);
                    var low = Math.Min(bits, ContainerShift);
                    if (context >= 1 << low) throw McoImageException.Damaged();
                    return Filled(McoPalette.FromStored(context | (reader.Read(bits - low) << low), profile));
                }
                default:
                {
                    var background = Background();
                    var palette = LocalPalette();
                    var bits = McoBitReader.Width(palette.Length - 1);
                    var count = context + (reader.Read(1) << ContainerShift) + 1;
                    var result = Filled(background);
                    for (var i = 0; i < count; i++)
                    {
                        var b = Geometry(true);
                        var color = Pick(palette, reader.Read(bits));
                        for (var y = 0; y < b.Height; y++) Array.Fill(result, color, (b.Y + y) * width + b.X, b.Width);
                    }
                    return result;
                }
            }
        }

        private int[] Filled(int color)
        {
            var o = new int[width * height];
            Array.Fill(o, color);
            return o;
        }

        private int[] Regions(int count, bool compact)
        {
            var background = Background();
            var common = compact && reader.Bit();
            var delta = compact && reader.Bit();
            var shared = compact && reader.Bit();
            var commonAlgorithm = Algorithm.RawGlobal;
            var commonScan = 0;
            var hybrid = false;
            if (common)
            {
                var id = reader.Read(5);
                hybrid = id == ContextMask;
                commonAlgorithm = ReadAlgorithm(hybrid ? reader.Read(5) : id);
                commonScan = IsCompact(commonAlgorithm) ? 0 : reader.Read(2);
            }
            var palette = shared ? LocalPalette() : null;
            var result = Filled(background);
            Bounds? previous = null;
            for (var i = 0; i < count; i++)
            {
                var b = delta && previous is { } p ? DeltaGeometry(p) : Geometry(compact);
                previous = b;
                var individual = hybrid ? reader.Bit() : !common;
                var algorithm = individual ? ReadAlgorithm(reader.Read(5)) : commonAlgorithm;
                var scan = individual ? (IsCompact(algorithm) ? 0 : reader.Read(2)) : commonScan;
                Place(Block(b.Width, b.Height, algorithm, scan, background, palette), b, scan, result);
            }
            return result;
        }

        private static Algorithm ReadAlgorithm(int value) =>
            value <= (int)Algorithm.VarSparse ? (Algorithm)value : throw McoImageException.Unsupported();

        private Bounds Geometry(bool compact)
        {
            var x = reader.Read(compact ? McoBitReader.Width(width - 1) : 8);
            var y = reader.Read(compact ? McoBitReader.Width(height - 1) : 8);
            if (x >= width || y >= height) throw McoImageException.Damaged();
            var w = reader.Read(compact ? McoBitReader.Width(width - x - 1) : 8) + 1;
            var h = reader.Read(compact ? McoBitReader.Width(height - y - 1) : 8) + 1;
            return x + w <= width && y + h <= height ? new Bounds(x, y, w, h) : throw McoImageException.Damaged();
        }

        private Bounds DeltaGeometry(Bounds p)
        {
            long x = (long)p.X + reader.Signed(), y = (long)p.Y + reader.Signed(), w = (long)p.Width + reader.Signed(), h = (long)p.Height + reader.Signed();
            if (x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > width || y + h > height) throw McoImageException.Damaged();
            return new Bounds((int)x, (int)y, (int)w, (int)h);
        }

        private void Place(int[] linear, Bounds b, int scan, int[] result)
        {
            var pixels = FromScan(linear, b.Width, b.Height, scan);
            for (var row = 0; row < b.Height; row++) Array.Copy(pixels, row * b.Width, result, (b.Y + row) * width + b.X, b.Width);
        }

        // MARK: Palettes

        private int[] LocalPalette()
        {
            var size = McoPalette.Count(profile);
            var count = 0;
            int? descriptor = null;
            if (size <= 64)
            {
                if (reader.Bit()) descriptor = reader.Read(2);
                else count = reader.Read(McoPalette.Bits(profile)) + 1;
            }
            else
            {
                switch (reader.Prefix(4))
                {
                    case 0: count = reader.Read(6) + 1; break;
                    case 1: count = reader.Read(6) + 65; break;
                    case 2: count = reader.Read(8) + 129; break;
                    case 3: count = reader.Read(7) + 385; break;
                    default: descriptor = reader.Read(2); break;
                }
            }
            List<int> refs;
            if (descriptor is { } d) refs = PaletteDescriptor(d, size);
            else
            {
                if (count > size) throw McoImageException.Damaged();
                refs = new List<int>(count);
                for (var i = 0; i < count; i++) refs.Add(reader.Read(McoPalette.Bits(profile)));
            }
            if (refs.Count == 0 || refs.Count > size || refs.Distinct().Count() != refs.Count) throw McoImageException.Damaged();
            return refs.Select(r => McoPalette.FromStored(r, profile)).ToArray();
        }

        private int PaletteLength()
        {
            var size = McoPalette.Count(profile);
            if (size <= 64) return reader.Read(McoPalette.Bits(profile)) + 1;
            switch (reader.Prefix(2))
            {
                case 0: return reader.Read(6) + 1;
                case 1: return reader.Read(6) + 65;
            }
            if (size <= 128) throw McoImageException.Damaged();
            var count = reader.Read(McoBitReader.Width(size - 129)) + 129;
            return count <= size ? count : throw McoImageException.Damaged();
        }

        private List<int> PaletteDescriptor(int descriptor, int size)
        {
            var refs = new List<int>();
            switch (descriptor)
            {
                case 0:
                    for (var r = 0; r < size; r++) if (reader.Bit()) refs.Add(r);
                    return refs;
                case 1:
                    var count = PaletteLength();
                    refs.Add(reader.Read(McoPalette.Bits(profile)));
                    while (refs.Count < count)
                    {
                        var next = (long)refs[^1] + reader.Compact() + 1;
                        if (next >= size) throw McoImageException.Damaged();
                        refs.Add((int)next);
                    }
                    return refs;
                case 2:
                    var runs = reader.Range(size - 1) + 1;
                    var previousEnd = -1;
                    for (var i = 0; i < runs; i++)
                    {
                        var start = reader.Read(McoPalette.Bits(profile));
                        var length = (long)reader.Compact() + 1;
                        var end = start + length - 1;
                        if (start <= previousEnd || end >= size || refs.Count + length > size) throw McoImageException.Damaged();
                        for (var r = start; r <= end; r++) refs.Add(r);
                        previousEnd = (int)end;
                    }
                    return refs;
                default:
                    if (profile != McoPalette.Dynamic512Profile) throw McoImageException.Damaged();
                    return reader.Bit() ? OrderedBanks() : BankBitmap();
            }
        }

        private List<int> BankBitmap()
        {
            var mask = reader.Read(8);
            if (mask == 0) throw McoImageException.Damaged();
            var refs = new List<int>();
            for (var bank = 0; bank < 8; bank++)
            {
                if ((mask & (1 << bank)) == 0) continue;
                var before = refs.Count;
                for (var offset = 0; offset < 64; offset++) if (reader.Bit()) refs.Add((bank << 6) | offset);
                if (refs.Count == before) throw McoImageException.Damaged();
            }
            return refs;
        }

        private List<int> OrderedBanks()
        {
            var count = PaletteLength();
            var refs = new List<int>(count);
            if (!reader.Bit())
            {
                if (count > 64) throw McoImageException.Damaged();
                var bank = reader.Read(3);
                for (var i = 0; i < count; i++) refs.Add((bank << 6) | reader.Read(6));
                return refs;
            }
            var mask = reader.Read(8);
            var banks = Enumerable.Range(0, 8).Where(b => (mask & (1 << b)) != 0).ToArray();
            if (banks.Length <= 1 || count > banks.Length * 64) throw McoImageException.Damaged();
            var used = new HashSet<int>();
            for (var i = 0; i < count; i++)
            {
                var index = reader.Read(McoBitReader.Width(banks.Length - 1));
                if (index >= banks.Length) throw McoImageException.Damaged();
                used.Add(index);
                refs.Add((banks[index] << 6) | reader.Read(6));
            }
            return used.Count == banks.Length ? refs : throw McoImageException.Damaged();
        }

        // MARK: Blocks

        private int[] Block(int w, int h, Algorithm algorithm, int scan, int? inherited = null, int[]? sharedPalette = null)
        {
            var count = w * h;
            var rowLength = scan is 1 or 3 ? h : w;
            if (sharedPalette is not null && (algorithm is Algorithm.RawGlobal or Algorithm.DirectBitplanes or Algorithm.DirectRowDelta))
                throw McoImageException.Damaged();
            var o = new int[count];
            switch (algorithm)
            {
                case Algorithm.RawGlobal:
                    for (var i = 0; i < count; i++) o[i] = Color();
                    return o;
                case Algorithm.BiColor:
                {
                    var bg = inherited ?? Background();
                    int fg;
                    if (sharedPalette is not null)
                    {
                        fg = Pick(sharedPalette, reader.Read(McoBitReader.Width(sharedPalette.Length - 1)));
                        if (fg == bg) throw McoImageException.Damaged();
                    }
                    else fg = Color();
                    for (var i = 0; i < count; i++) o[i] = reader.Bit() ? fg : bg;
                    return o;
                }
                case Algorithm.DirectBitplanes:
                case Algorithm.DirectRowDelta:
                {
                    var grayscale = profile is 6 or 7 or 8;
                    if (!grayscale && profile < McoPalette.FirstDynamicProfile) throw McoImageException.Damaged();
                    var refs = McoPalette.ProfileReferences(profile);
                    return algorithm == Algorithm.DirectBitplanes ? Bitplanes(count, refs, true)
                        : MapLocal(CompactRows(count, rowLength, McoPalette.Bits(profile), refs.Length - 1, grayscale), refs);
                }
            }
            int? background = algorithm is Algorithm.Sparse or Algorithm.VarSparse ? inherited ?? Background() : null;
            var palette = sharedPalette ?? LocalPalette();
            var bits = McoBitReader.Width(palette.Length - 1);
            switch (algorithm)
            {
                case Algorithm.RawLocal:
                    for (var i = 0; i < count; i++) o[i] = Pick(palette, reader.Read(bits));
                    return o;
                case Algorithm.Rle:
                case Algorithm.VarRle:
                    return Rle(count, palette, algorithm == Algorithm.VarRle);
                case Algorithm.Sparse:
                case Algorithm.VarSparse:
                    if (sharedPalette is null && palette.Contains(background!.Value)) throw McoImageException.Damaged();
                    return Sparse(count, palette, background!.Value, algorithm == Algorithm.VarSparse);
                case Algorithm.Lz:
                    return Lz(count, palette);
                case Algorithm.Quadtree:
                    if (scan != 0) throw McoImageException.Damaged();
                    Array.Fill(o, palette[0]);
                    Quadtree(o, w, new Bounds(0, 0, w, h), palette);
                    return o;
                case Algorithm.Bitplanes:
                case Algorithm.AdaptiveBitplanes:
                    return Bitplanes(count, palette, algorithm == Algorithm.AdaptiveBitplanes);
                case Algorithm.RowRepeat:
                    return MapLocal(RepeatRows(count, rowLength, bits), palette);
                case Algorithm.RowDelta:
                    return MapLocal(LegacyRows(count, rowLength, bits, palette.Length - 1), palette);
                case Algorithm.CompactRowDelta:
                    return MapLocal(CompactRows(count, rowLength, bits, palette.Length - 1, false), palette);
                default:
                    throw McoImageException.Damaged();
            }
        }

        private static int Pick(int[] palette, int index) => index < palette.Length ? palette[index] : throw McoImageException.Damaged();

        private static int[] MapLocal(int[] indexes, int[] palette)
        {
            for (var i = 0; i < indexes.Length; i++) indexes[i] = Pick(palette, indexes[i]);
            return indexes;
        }

        private int[] Rle(int count, int[] palette, bool variable)
        {
            var bits = McoBitReader.Width(palette.Length - 1);
            var o = new int[count];
            var n = 0;
            while (n < count)
            {
                var color = Pick(palette, reader.Read(bits));
                var length = variable ? reader.VarUint() : reader.Bounded(count - n - 1) + 1;
                if (length <= 0 || length > count - n) throw McoImageException.Damaged();
                Array.Fill(o, color, n, length);
                n += length;
            }
            return o;
        }

        private int[] Sparse(int count, int[] palette, int background, bool variable)
        {
            var bits = McoBitReader.Width(palette.Length - 1);
            var segments = variable ? reader.VarUint() : reader.Bounded(count - 1) + 1;
            if (segments <= 0 || segments > count) throw McoImageException.Damaged();
            var o = new int[count];
            Array.Fill(o, background);
            var position = 0;
            for (var i = 0; i < segments; i++)
            {
                if (position >= count) throw McoImageException.Damaged();
                var skip = variable ? reader.VarUint() : reader.Bounded(count - position - 1);
                if (skip >= count - position) throw McoImageException.Damaged();
                position += skip;
                var color = Pick(palette, reader.Read(bits));
                var length = variable ? reader.VarUint() : reader.Bounded(count - position - 1) + 1;
                if (color == background || length <= 0 || length > count - position) throw McoImageException.Damaged();
                Array.Fill(o, color, position, length);
                position += length;
            }
            return o;
        }

        private int[] Lz(int count, int[] palette)
        {
            const int minimumMatch = 3;
            var bits = McoBitReader.Width(palette.Length - 1);
            var o = new int[count];
            var n = 0;
            while (n < count)
            {
                if (reader.Bit())
                {
                    var remaining = count - n;
                    if (n == 0 || remaining < minimumMatch) throw McoImageException.Damaged();
                    var distance = reader.Range(n - 1) + 1;
                    var length = reader.Range(remaining - minimumMatch) + minimumMatch;
                    for (var i = 0; i < length; i++, n++) o[n] = o[n - distance];
                }
                else
                {
                    var length = reader.Range(count - n - 1) + 1;
                    for (var i = 0; i < length; i++) o[n++] = Pick(palette, reader.Read(bits));
                }
            }
            return o;
        }

        private void Quadtree(int[] pixels, int stride, Bounds b, int[] palette)
        {
            if (reader.Bit())
            {
                var color = Pick(palette, reader.Read(McoBitReader.Width(palette.Length - 1)));
                for (var row = 0; row < b.Height; row++) Array.Fill(pixels, color, (b.Y + row) * stride + b.X, b.Width);
                return;
            }
            if (b is { Width: <= 1, Height: <= 1 }) throw McoImageException.Damaged();
            int[] widths = b.Width == 1 ? [1] : [b.Width / 2, b.Width - b.Width / 2];
            int[] heights = b.Height == 1 ? [1] : [b.Height / 2, b.Height - b.Height / 2];
            var y = b.Y;
            foreach (var h in heights)
            {
                var x = b.X;
                foreach (var w in widths)
                {
                    Quadtree(pixels, stride, new Bounds(x, y, w, h), palette);
                    x += w;
                }
                y += h;
            }
        }

        // MARK: Bit planes

        private int[] Bitplanes(int count, int[] palette, bool adaptive)
        {
            var o = new int[count];
            for (var bit = 0; bit < McoBitReader.Width(palette.Length - 1); bit++)
            {
                if (!reader.Bit())
                {
                    for (var i = 0; i < count; i++) o[i] |= reader.Read(1) << bit;
                    continue;
                }
                if (!adaptive) { BitplaneRuns(o, bit, false); continue; }
                var prefix = reader.Prefix(2);
                if (prefix < 2) { BitplaneRuns(o, bit, prefix == 1); continue; }
                var mode = reader.Read(2);
                if (mode is 1 or 3) for (var i = 0; i < count; i++) o[i] |= 1 << bit;
                if (mode is 2 or 3) SparseBitplane(o, bit, mode == 2);
            }
            return MapLocal(o, palette);
        }

        private void BitplaneRuns(int[] o, int bit, bool isShort)
        {
            var value = reader.Read(1);
            var position = 0;
            while (position < o.Length)
            {
                var remaining = o.Length - position;
                var length = isShort ? ShortRun(remaining) : reader.Range(remaining - 1) + 1;
                if (value != 0) for (var i = 0; i < length; i++) o[position + i] |= 1 << bit;
                position += length;
                value ^= 1;
            }
        }

        private int ShortRun(int remaining)
        {
            for (var length = 1; length <= 3; length++)
            {
                if (remaining < length) throw McoImageException.Damaged();
                if (!reader.Bit()) return length;
            }
            return remaining >= 4 ? reader.Range(remaining - 4) + 4 : throw McoImageException.Damaged();
        }

        private void SparseBitplane(int[] o, int bit, bool value)
        {
            var count = reader.Range(o.Length - 1) + 1;
            var previous = -1;
            for (var i = 0; i < count; i++)
            {
                var position = previous + reader.Range(o.Length - previous - (count - i - 1) - 2) + 1;
                if (value) o[position] |= 1 << bit; else o[position] &= ~(1 << bit);
                previous = position;
            }
        }

        // MARK: Rows

        private int RowValue(int bits, int maximum)
        {
            var v = reader.Read(bits);
            return v <= maximum ? v : throw McoImageException.Damaged();
        }

        private int Predictor(int row, bool isVirtual, bool enabled = true)
        {
            var v = !enabled || !reader.Bit() ? 0 : reader.Read(1) + 1;
            return row != 0 || !isVirtual || v == 0 ? v : throw McoImageException.Damaged();
        }

        private static int Predicted(int[] pixels, int row, int x, int rowLength, int predictor, bool isVirtual)
        {
            if (row == 0 && isVirtual) return 0;
            var px = predictor == 1 ? (x + rowLength - 1) % rowLength : predictor == 2 ? (x + 1) % rowLength : x;
            return pixels[(row - 1) * rowLength + px];
        }

        private static void CopyRow(int[] pixels, int row, int rowLength, bool isVirtual, int predictor = 0)
        {
            for (var x = 0; x < rowLength; x++) pixels[row * rowLength + x] = Predicted(pixels, row, x, rowLength, predictor, isVirtual);
        }

        private int[] RepeatRows(int count, int rowLength, int bits)
        {
            var o = new int[count];
            for (var x = 0; x < rowLength; x++) o[x] = reader.Read(bits);
            for (var row = 1; row < count / rowLength; row++)
            {
                if (reader.Bit()) CopyRow(o, row, rowLength, false);
                else for (var x = 0; x < rowLength; x++) o[row * rowLength + x] = reader.Read(bits);
            }
            return o;
        }

        private int[] LegacyRows(int count, int rowLength, int valueBits, int maximum)
        {
            var isVirtual = reader.Bit();
            var shifted = reader.Bit();
            var o = new int[count];
            if (!isVirtual) for (var x = 0; x < rowLength; x++) o[x] = RowValue(valueBits, maximum);
            var rows = count / rowLength;
            var row = isVirtual ? 0 : 1;
            while (row < rows)
            {
                var start = row * rowLength;
                switch (reader.Read(2))
                {
                    case 0:
                        for (var x = 0; x < rowLength; x++) o[start + x] = RowValue(valueBits, maximum);
                        break;
                    case 1:
                        CopyRow(o, row, rowLength, isVirtual);
                        break;
                    case 2:
                    {
                        CopyRow(o, row, rowLength, isVirtual, Predictor(row, isVirtual, shifted));
                        var changes = reader.Read(McoBitReader.Width(rowLength));
                        if (changes > rowLength) throw McoImageException.Damaged();
                        var previous = -1;
                        for (var i = 0; i < changes; i++)
                        {
                            var x = reader.Read(McoBitReader.Width(rowLength - 1));
                            if (x >= rowLength || x <= previous) throw McoImageException.Damaged();
                            o[start + x] = RowValue(valueBits, maximum);
                            previous = x;
                        }
                        break;
                    }
                    default:
                    {
                        var extended = reader.Read(2);
                        if (extended == 3)
                        {
                            var repeats = reader.Range(rows - row - 2) + 2;
                            for (var i = row; i < row + repeats; i++) CopyRow(o, i, rowLength, isVirtual);
                            row += repeats;
                            continue;
                        }
                        CopyRow(o, row, rowLength, isVirtual, Predictor(row, isVirtual, shifted));
                        if (extended == 1)
                        {
                            LegacySegments(o, start, rowLength, valueBits, maximum);
                            break;
                        }
                        var positions = new List<int>();
                        for (var x = 0; x < rowLength; x++) if (reader.Bit()) positions.Add(x);
                        if (positions.Count == 0) throw McoImageException.Damaged();
                        if (extended == 2)
                        {
                            var value = RowValue(valueBits, maximum);
                            foreach (var x in positions) o[start + x] = value;
                        }
                        else foreach (var x in positions) o[start + x] = RowValue(valueBits, maximum);
                        break;
                    }
                }
                row++;
            }
            return o;
        }

        private void LegacySegments(int[] o, int start, int rowLength, int bits, int maximum)
        {
            var positionBits = McoBitReader.Width(rowLength - 1);
            var segments = reader.Read(positionBits) + 1;
            var previousEnd = -1;
            for (var i = 0; i < segments; i++)
            {
                var x = reader.Read(positionBits);
                var length = reader.Read(positionBits) + 1;
                if (x <= previousEnd || x + length > rowLength) throw McoImageException.Damaged();
                for (var k = x; k < x + length; k++) o[start + k] = RowValue(bits, maximum);
                previousEnd = x + length - 1;
            }
        }

        private int[] CompactRows(int count, int rowLength, int valueBits, int maximum, bool residuals)
        {
            var isVirtual = reader.Bit();
            var o = new int[count];
            if (!isVirtual) for (var x = 0; x < rowLength; x++) o[x] = RowValue(valueBits, maximum);
            var rows = count / rowLength;
            var row = isVirtual ? 0 : 1;
            while (row < rows)
            {
                var start = row * rowLength;
                var op = reader.Read(3);
                if (op is 0 or 6)
                {
                    var repeats = op == 0 ? 1 : reader.Range(rows - row - 2) + 2;
                    for (var i = row; i < row + repeats; i++) CopyRow(o, i, rowLength, isVirtual);
                    row += repeats;
                    continue;
                }
                if (op == 1)
                {
                    for (var x = 0; x < rowLength; x++) o[start + x] = RowValue(valueBits, maximum);
                    row++;
                    continue;
                }
                var prediction = Predictor(row, isVirtual);
                CopyRow(o, row, rowLength, isVirtual, prediction);
                if (op == 7) { row++; continue; }
                var residual = residuals && reader.Bit();
                var positions = CompactPositions(op, rowLength);
                int Base(int x) => Predicted(o, row, x, rowLength, prediction, isVirtual);
                if (op == 3)
                {
                    if (positions.Count == 0) throw McoImageException.Damaged();
                    var value = CompactValue(valueBits, maximum, Base(positions[0]), residual);
                    foreach (var x in positions) o[start + x] = value;
                }
                else foreach (var x in positions) o[start + x] = CompactValue(valueBits, maximum, Base(x), residual);
                row++;
            }
            return o;
        }

        private List<int> CompactPositions(int op, int rowLength)
        {
            var positions = new List<int>();
            if (op is 2 or 3)
            {
                var count = reader.Range(rowLength - 1) + 1;
                var previous = -1;
                for (var i = 0; i < count; i++)
                {
                    var x = previous + reader.Range(rowLength - previous - (count - i - 1) - 2) + 1;
                    positions.Add(x);
                    previous = x;
                }
            }
            else if (op == 4)
            {
                var count = reader.Range(rowLength - 1) + 1;
                var previousEnd = 0;
                for (var i = 0; i < count; i++)
                {
                    var remaining = count - i - 1;
                    var start = previousEnd + reader.Range(rowLength - previousEnd - remaining - 1);
                    var length = reader.Range(rowLength - start - remaining - 1) + 1;
                    for (var k = 0; k < length; k++) positions.Add(start + k);
                    previousEnd = start + length;
                }
            }
            else if (op == 5)
            {
                var start = reader.Range(rowLength - 1);
                var span = reader.Range(rowLength - start - 1) + 1;
                for (var k = 0; k < span; k++) if (reader.Bit()) positions.Add(start + k);
                if (positions.Count == 0) throw McoImageException.Damaged();
            }
            else throw McoImageException.Damaged();
            return positions;
        }

        private int CompactValue(int bits, int maximum, int @base, bool residual)
        {
            if (!residual) return RowValue(bits, maximum);
            var code = (long)reader.Compact() + 1;
            var value = @base + ((code & 1) == 1 ? (code + 1) / 2 : -(code / 2));
            return value >= 0 && value <= maximum ? (int)value : throw McoImageException.Damaged();
        }
    }
}
