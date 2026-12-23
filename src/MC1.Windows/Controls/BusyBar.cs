using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace MC1.Windows.Controls;

/// <summary>
/// A progress bar that only animates while it can be seen. Avalonia 11 keeps animating a hidden one, and once it has been
/// shown every step of that redraws the window: high CPU use with nothing going on (issue #1). Use this instead of
/// ProgressBar wherever <c>IsIndeterminate</c> is set.
/// </summary>
public sealed class BusyBar : ProgressBar
{
    private readonly List<Visual> _watched = [];

    protected override Type StyleKeyOverride => typeof(ProgressBar);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // A page is hidden by its own IsVisible, not the bar's, so everything around the bar counts.
        for (Visual? v = this; v is not null; v = v.GetVisualParent())
        {
            v.PropertyChanged += OnAnyPropertyChanged;
            _watched.Add(v);
        }
        Refresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        foreach (var v in _watched) v.PropertyChanged -= OnAnyPropertyChanged;
        _watched.Clear();
        Refresh();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsIndeterminateProperty) Refresh();
    }

    private void OnAnyPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty) Refresh();
    }

    /// <summary>The pseudo-class starts and stops the theme's animation.</summary>
    private void Refresh() => PseudoClasses.Set(":indeterminate", IsIndeterminate && _watched is { Count: > 0 } && _watched.TrueForAll(v => v.IsVisible));
}
