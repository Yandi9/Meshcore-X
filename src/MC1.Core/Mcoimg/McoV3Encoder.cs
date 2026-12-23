namespace MC1.Core.Mcoimg;

public static partial class McoV3
{
    /// <summary>
    /// Compresses a pixel image: tries several containers and algorithms and keeps the smallest result. The nonce makes
    /// two sends of the same picture different packets.
    /// </summary>
    public static byte[] Encode(McoRaster image, byte nonce)
    {
        if (image.Width is < 1 or > MaximumDimension || image.Height is < 1 or > MaximumDimension
            || image.Profile is < 0 or >= McoPalette.ProfileCount || image.Pixels.Length != image.Width * image.Height)
            throw McoImageException.Damaged();
        var palette = image.Pixels.Distinct().Order().ToArray();
        foreach (var p in palette) McoPalette.ToStored(p, image.Profile);
        if (image.TransparentColor is { } t) McoPalette.ToStored(t, image.Profile);
        var white = McoPalette.White(image.Profile);
        if (palette.Length == 1)
        {
            var color = McoPalette.ToStored(palette[0], image.Profile);
            var isWhite = palette[0] == white;
            var w = Preamble(image, nonce, 0, isWhite, Container.Solid, isWhite ? 0 : color & ContextMask);
            if (!isWhite) w.Write(color >> ContainerShift, Math.Max(0, McoPalette.Bits(image.Profile) - ContainerShift));
            return w.ToArray();
        }
        var candidates = new List<byte[]>();
        AddBlockCandidates(image, nonce, image.Pixels, new Bounds(0, 0, image.Width, image.Height), null, candidates);
        var counts = image.Pixels.GroupBy(p => p).ToDictionary(g => g.Key, g => g.Count());
        foreach (var background in palette.OrderByDescending(p => counts[p]).Take(4))
        {
            var isWhite = background == white;
            for (var scan = 0; scan < 4; scan++)
            {
                var w = Preamble(image, nonce, scan, isWhite, Container.Block, (int)Algorithm.Sparse);
                if (!isWhite) WriteColor(w, background, image.Profile);
                WriteSparse(w, Scan(image.Pixels, image.Width, image.Height, scan), background, image.Profile);
                candidates.Add(w.ToArray());
            }
            int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
            for (var i = 0; i < image.Pixels.Length; i++)
            {
                if (image.Pixels[i] == background) continue;
                int x = i % image.Width, y = i / image.Width;
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            }
            var b = new Bounds(minX, minY, maxX - minX + 1, maxY - minY + 1);
            if (b.Width * b.Height == image.Pixels.Length) continue;
            var cropped = new int[b.Width * b.Height];
            for (var y = 0; y < b.Height; y++) Array.Copy(image.Pixels, (minY + y) * image.Width + minX, cropped, y * b.Width, b.Width);
            AddBlockCandidates(image, nonce, cropped, b, background, candidates);
        }
        return candidates.OrderBy(c => c.Length).ThenBy(c => Base91.Encode(c).Length).First();
    }

    private static int[] Scan(int[] pixels, int width, int height, int scan) =>
        scan == 0 ? pixels : ScanIndexes(width, height, scan).Select(i => pixels[i]).ToArray();

    private static void AddBlockCandidates(McoRaster image, byte nonce, int[] pixels, Bounds b, int? background, List<byte[]> candidates)
    {
        foreach (var algorithm in new[] { Algorithm.RawGlobal, Algorithm.RawLocal, Algorithm.Rle, Algorithm.RowRepeat })
            for (var scan = 0; scan < (IsCompact(algorithm) ? 1 : 4); scan++)
            {
                var isWhite = background is { } bg && bg == McoPalette.White(image.Profile);
                var container = background is not null ? Container.CompactBoundsBlock : IsCompact(algorithm) ? Container.CompactBlock : Container.Block;
                var w = Preamble(image, nonce, scan, isWhite, container, (int)algorithm);
                if (background is { } color)
                {
                    if (!isWhite) WriteColor(w, color, image.Profile);
                    w.Write(b.X, McoBitReader.Width(image.Width - 1));
                    w.Write(b.Y, McoBitReader.Width(image.Height - 1));
                    w.Write(b.Width - 1, McoBitReader.Width(image.Width - b.X - 1));
                    w.Write(b.Height - 1, McoBitReader.Width(image.Height - b.Y - 1));
                }
                WriteBlock(w, Scan(pixels, b.Width, b.Height, scan), image.Profile, algorithm, scan is 1 or 3 ? b.Height : b.Width);
                candidates.Add(w.ToArray());
            }
    }

    private static McoBitWriter Preamble(McoRaster image, byte nonce, int scan, bool isWhite, Container container, int context)
    {
        var w = new McoBitWriter();
        w.Write(nonce, 8);
        w.Write(image.Profile | (scan << 4) | (isWhite ? ImplicitWhiteFlag : 0) | (image.TransparentColor is null ? 0 : TransparentFlag), 8);
        WriteDimensions(w, image.Width, image.Height);
        w.Write(((int)container << ContainerShift) | context, 8);
        if (image.TransparentColor is { } t) WriteColor(w, t, image.Profile);
        return w;
    }

    internal static void WriteDimensions(McoBitWriter w, int width, int height)
    {
        if (width == height && width <= 64) { w.Write(0, 2); w.Write(width - 1, 6); }
        else if (width <= 32 && height <= 32) { w.Write(1, 2); w.Write(width - 1, 5); w.Write(height - 1, 5); }
        else if (width <= 64 && height <= 64) { w.Write(2, 2); w.Write(width - 1, 6); w.Write(height - 1, 6); }
        else
        {
            w.Write(3, 2);
            w.Write(width == height ? 0 : 1, 1);
            w.Write(width - 1, 8);
            if (width != height) w.Write(height - 1, 8);
        }
    }

    private static void WriteColor(McoBitWriter w, int color, int profile) => w.Write(McoPalette.ToStored(color, profile), McoPalette.Bits(profile));

    private static void WritePalette(McoBitWriter w, int[] palette, int profile)
    {
        if (McoPalette.Count(profile) <= 64) { w.Write(0, 1); w.Write(palette.Length - 1, McoPalette.Bits(profile)); }
        else if (palette.Length <= 64) { w.Write(0, 1); w.Write(palette.Length - 1, 6); }
        else if (palette.Length <= 128) { w.Write(1, 2); w.Write(palette.Length - 65, 6); }
        else if (palette.Length <= 384) { w.Write(3, 3); w.Write(palette.Length - 129, 8); }
        else { w.Write(7, 4); w.Write(palette.Length - 385, 7); }
        foreach (var c in palette) WriteColor(w, c, profile);
    }

    private static Dictionary<int, int> IndexOf(int[] palette) => palette.Select((c, i) => (c, i)).ToDictionary(x => x.c, x => x.i);

    private static void WriteBlock(McoBitWriter w, int[] pixels, int profile, Algorithm algorithm, int rowLength)
    {
        if (algorithm == Algorithm.RawGlobal)
        {
            foreach (var c in pixels) WriteColor(w, c, profile);
            return;
        }
        var palette = pixels.Distinct().Order().ToArray();
        WritePalette(w, palette, profile);
        var local = IndexOf(palette);
        var bits = McoBitReader.Width(palette.Length - 1);
        if (algorithm == Algorithm.Rle)
        {
            for (var position = 0; position < pixels.Length;)
            {
                var end = RunEnd(pixels, position);
                w.Write(local[pixels[position]], bits);
                w.Bounded(end - position - 1, pixels.Length - position - 1);
                position = end;
            }
        }
        else if (algorithm == Algorithm.RowRepeat)
        {
            for (var start = 0; start < pixels.Length; start += rowLength)
            {
                var same = start > 0 && pixels.AsSpan(start, rowLength).SequenceEqual(pixels.AsSpan(start - rowLength, rowLength));
                if (start > 0) w.Write(same ? 1 : 0, 1);
                if (!same) for (var x = 0; x < rowLength; x++) w.Write(local[pixels[start + x]], bits);
            }
        }
        else foreach (var c in pixels) w.Write(local[c], bits);
    }

    private static int RunEnd(int[] pixels, int start)
    {
        var end = start + 1;
        while (end < pixels.Length && pixels[end] == pixels[start]) end++;
        return end;
    }

    private static void WriteSparse(McoBitWriter w, int[] pixels, int background, int profile)
    {
        var palette = pixels.Distinct().Where(p => p != background).Order().ToArray();
        WritePalette(w, palette, profile);
        var local = IndexOf(palette);
        var runs = new List<(int Start, int Length, int Color)>();
        for (var position = 0; position < pixels.Length;)
        {
            if (pixels[position] == background) { position++; continue; }
            var end = RunEnd(pixels, position);
            runs.Add((position, end - position, pixels[position]));
            position = end;
        }
        w.Bounded(runs.Count - 1, pixels.Length - 1);
        var at = 0;
        foreach (var r in runs)
        {
            w.Bounded(r.Start - at, pixels.Length - at - 1);
            w.Write(local[r.Color], McoBitReader.Width(palette.Length - 1));
            w.Bounded(r.Length - 1, pixels.Length - r.Start - 1);
            at = r.Start + r.Length;
        }
    }
}
