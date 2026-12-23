using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using MC1.Core.Mcoimg;

namespace MC1.Windows.Controls;

/// <summary>The canvas of Pixel Paint: draw with the mouse, a finger or a pen, or with the arrow keys and Space.</summary>
public sealed class PixelCanvas : Control
{
    public static readonly StyledProperty<PixelDraft?> DraftProperty = AvaloniaProperty.Register<PixelCanvas, PixelDraft?>(nameof(Draft));
    public static readonly StyledProperty<bool> ShowGridProperty = AvaloniaProperty.Register<PixelCanvas, bool>(nameof(ShowGrid), true);

    public PixelDraft? Draft { get => GetValue(DraftProperty); set => SetValue(DraftProperty, value); }
    public bool ShowGrid { get => GetValue(ShowGridProperty); set => SetValue(ShowGridProperty, value); }

    /// <summary>The drawing changed.</summary>
    public event Action? Drawn;

    private (int X, int Y)? _cursor;

    static PixelCanvas()
    {
        AffectsRender<PixelCanvas>(ShowGridProperty);
        FocusableProperty.OverrideDefaultValue<PixelCanvas>(true);
    }

    public PixelCanvas() => Cursor = new Cursor(StandardCursorType.Cross);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != DraftProperty) return;
        if (change.OldValue is PixelDraft old) old.Changed -= OnChanged;
        if (change.NewValue is PixelDraft now) now.Changed += OnChanged;
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (Draft is { } d) d.Changed -= OnChanged;
    }

    private void OnChanged() => InvalidateVisual();

    protected override Size MeasureOverride(Size s)
    {
        var side = Math.Min(s.Width, s.Height);
        if (double.IsInfinity(side)) side = 352;
        side = Math.Floor(side / PixelDraft.Side) * PixelDraft.Side;
        return new Size(side, side);
    }

    public override void Render(DrawingContext ctx)
    {
        if (Draft is not { } d) return;
        var cell = Bounds.Width / PixelDraft.Side;
        PictureRenderer.Draw(ctx, new McoImageContent.Raster(d.Image), new Rect(Bounds.Size));
        if (ShowGrid)
        {
            var thin = new Pen(new SolidColorBrush(Colors.Gray, 0.35));
            var middle = new Pen(new SolidColorBrush(Colors.Gray, 0.7));
            for (var i = 0; i <= PixelDraft.Side; i++)
            {
                var at = Math.Min(Bounds.Width - 0.5, Math.Round(i * cell) + 0.5);
                var pen = i == PixelDraft.Side / 2 ? middle : thin;
                ctx.DrawLine(pen, new Point(at, 0), new Point(at, Bounds.Height));
                ctx.DrawLine(pen, new Point(0, at), new Point(Bounds.Width, at));
            }
        }
        if (IsKeyboardFocusWithin && _cursor is { } c)
        {
            var r = new Rect(c.X * cell, c.Y * cell, cell, cell);
            ctx.DrawRectangle(null, new Pen(Brushes.Black, 3), r);
            ctx.DrawRectangle(null, new Pen(Brushes.White, 1), r);
        }
    }

    private void Touch(Point at)
    {
        var cell = Bounds.Width / PixelDraft.Side;
        Draft?.Touch((int)Math.Floor(at.X / cell), (int)Math.Floor(at.Y / cell));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _cursor = null;
        e.Pointer.Capture(this);
        e.PreventGestureRecognition();
        Touch(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!ReferenceEquals(e.Pointer.Captured, this) || Draft?.Tool == PixelTool.Fill) return;
        // Every place it passed since the last event, so fast strokes keep their shape.
        foreach (var p in e.GetIntermediatePoints(this)) Touch(p.Position);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!ReferenceEquals(e.Pointer.Captured, this)) return;
        e.Pointer.Capture(null);
        End();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        End();
    }

    private void End()
    {
        Draft?.EndStroke();
        Drawn?.Invoke();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var at = _cursor ?? (PixelDraft.Side / 2, PixelDraft.Side / 2);
        const int last = PixelDraft.Side - 1;
        switch (e.Key)
        {
            case Key.Left: at.Item1 = Math.Max(0, at.Item1 - 1); break;
            case Key.Right: at.Item1 = Math.Min(last, at.Item1 + 1); break;
            case Key.Up: at.Item2 = Math.Max(0, at.Item2 - 1); break;
            case Key.Down: at.Item2 = Math.Min(last, at.Item2 + 1); break;
            case Key.Space: Draft?.Touch(at.Item1, at.Item2); End(); break;
            default: return;
        }
        _cursor = at;
        e.Handled = true;
        InvalidateVisual();
    }
}
