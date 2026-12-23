using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace MC1.Windows.Controls;

/// <summary>A tune's loudness as bars; the part already heard is solid. Click or drag to jump.</summary>
public sealed class TuneBars : Control
{
    public static readonly StyledProperty<float[]?> BarsProperty = AvaloniaProperty.Register<TuneBars, float[]?>(nameof(Bars));
    public static readonly StyledProperty<double> ProgressProperty = AvaloniaProperty.Register<TuneBars, double>(nameof(Progress));
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextBlock.ForegroundProperty.AddOwner<TuneBars>();

    public float[]? Bars { get => GetValue(BarsProperty); set => SetValue(BarsProperty, value); }
    public double Progress { get => GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    /// <summary>The user picked a place in the tune (0 to 1).</summary>
    public event Action<double>? Seek;

    static TuneBars() => AffectsRender<TuneBars>(BarsProperty, ProgressProperty, ForegroundProperty);

    public TuneBars() => Cursor = new Cursor(StandardCursorType.Hand);

    public override void Render(DrawingContext ctx)
    {
        ctx.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        if (Bars is not { Length: > 0 } bars || Foreground is not { } brush) return;
        var step = Bounds.Width / bars.Length;
        var width = Math.Max(1.5, step * 0.62);
        for (var i = 0; i < bars.Length; i++)
        {
            var h = Math.Max(2, bars[i] * Bounds.Height);
            var bar = new Rect(i * step + (step - width) / 2, (Bounds.Height - h) / 2, width, h);
            var heard = Math.Clamp(Progress * bars.Length - i, 0, 1);
            using (ctx.PushOpacity(0.35 + 0.65 * heard)) ctx.DrawRectangle(brush, null, bar, width / 2, width / 2);
        }
    }

    private void Pick(PointerEventArgs e) => Seek?.Invoke(Math.Clamp(e.GetPosition(this).X / Math.Max(1, Bounds.Width), 0, 1));

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Pointer.Capture(this);
        Pick(e);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (ReferenceEquals(e.Pointer.Captured, this)) { e.Pointer.Capture(null); e.Handled = true; }
    }
}
