using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using MC1.Core.Data;

namespace MC1.Windows.Controls;

/// <summary>Text with the searched words in bold.</summary>
public sealed class MarkedText : TextBlock
{
    public static readonly StyledProperty<string?> ValueProperty = AvaloniaProperty.Register<MarkedText, string?>(nameof(Value));
    public static readonly StyledProperty<MessageSearchQuery?> FindProperty = AvaloniaProperty.Register<MarkedText, MessageSearchQuery?>(nameof(Find));

    public string? Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public MessageSearchQuery? Find { get => GetValue(FindProperty); set => SetValue(FindProperty, value); }

    protected override Type StyleKeyOverride => typeof(TextBlock);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != ValueProperty && change.Property != FindProperty) return;
        var text = Value ?? "";
        var inlines = new InlineCollection();
        var at = 0;
        foreach (var (start, length) in Find?.Highlights(text) ?? [])
        {
            if (start > at) inlines.Add(new Run(text[at..start]));
            inlines.Add(new Run(text.Substring(start, length)) { FontWeight = FontWeight.Bold });
            at = start + length;
        }
        if (at < text.Length) inlines.Add(new Run(text[at..]));
        Inlines = inlines;
    }
}
