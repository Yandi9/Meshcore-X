namespace MC1.Core.Mcoimg;

public enum PixelTool { Brush, Eraser, Fill }

/// <summary>A pixel drawing being made: 16 × 16 squares in 8 colours, with undo.</summary>
public sealed class PixelDraft
{
    public const int Side = 16;
    public const int Profile = 2;
    public const int Background = 0;
    public const int Colors = 8;
    private const int History = 100;

    private readonly List<int[]> _undo = [];
    private readonly List<int[]> _redo = [];
    private int[] _pixels = new int[Side * Side];
    private int[]? _strokeStart;
    private (int X, int Y)? _previous;

    public event Action? Changed;

    public PixelTool Tool { get; set; } = PixelTool.Brush;
    public int Color { get; set; } = 2;
    public IReadOnlyList<int> Pixels => _pixels;
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public bool IsBlank => _pixels.All(p => p == Background);
    public McoRaster Image => new(Side, Side, Profile, [.. _pixels]);

    /// <summary>The pointer is on this square with the button down: paints it, and the line from the last one.</summary>
    public void Touch(int x, int y)
    {
        if (x is < 0 or >= Side || y is < 0 or >= Side) { _previous = null; return; }
        if (Tool == PixelTool.Fill) { if (_strokeStart is null) Fill(x, y); return; }
        _strokeStart ??= [.. _pixels];
        var color = Tool == PixelTool.Eraser ? Background : Color;
        var from = _previous ?? (x, y);
        var steps = Math.Max(Math.Abs(x - from.X), Math.Abs(y - from.Y));
        for (var i = 0; i <= steps; i++)
        {
            var t = steps == 0 ? 0 : (double)i / steps;
            _pixels[(from.Y + (int)Math.Round((y - from.Y) * t)) * Side + from.X + (int)Math.Round((x - from.X) * t)] = color;
        }
        _previous = (x, y);
        Changed?.Invoke();
    }

    /// <summary>The button was released: what was painted since is one step for undo.</summary>
    public void EndStroke()
    {
        if (_strokeStart is { } before && !before.AsSpan().SequenceEqual(_pixels)) Record(before);
        _strokeStart = null;
        _previous = null;
        Changed?.Invoke();
    }

    private void Fill(int x, int y)
    {
        var target = _pixels[y * Side + x];
        if (target == Color) return;
        var filled = (int[])_pixels.Clone();
        var pending = new Stack<(int X, int Y)>([(x, y)]);
        while (pending.TryPop(out var p))
        {
            if (p.X is < 0 or >= Side || p.Y is < 0 or >= Side || filled[p.Y * Side + p.X] != target) continue;
            filled[p.Y * Side + p.X] = Color;
            foreach (var (dx, dy) in new[] { (0, -1), (0, 1), (-1, 0), (1, 0) }) pending.Push((p.X + dx, p.Y + dy));
        }
        Replace(filled);
    }

    public void Clear() { if (!IsBlank) Replace(new int[Side * Side]); }

    private void Replace(int[] pixels)
    {
        Record(_pixels);
        _pixels = pixels;
        Changed?.Invoke();
    }

    private void Record(int[] before)
    {
        _undo.Add(before);
        if (_undo.Count > History) _undo.RemoveAt(0);
        _redo.Clear();
    }

    public void Undo() => Step(_undo, _redo);
    public void Redo() => Step(_redo, _undo);

    private void Step(List<int[]> from, List<int[]> to)
    {
        EndStroke();
        if (from.Count == 0) return;
        to.Add(_pixels);
        _pixels = from[^1];
        from.RemoveAt(from.Count - 1);
        Changed?.Invoke();
    }
}
