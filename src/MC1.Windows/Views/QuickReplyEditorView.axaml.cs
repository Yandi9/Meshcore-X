using Avalonia.Controls;
using Avalonia.Interactivity;
using MC1.Windows.ViewModels;

namespace MC1.Windows.Views;

public partial class QuickReplyEditorView : UserControl
{
    public QuickReplyEditorView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => Input.Focus();
    }

    private void Variable_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: QuickReplyVariable v }) return;
        var text = Input.Text ?? "";
        var (a, b) = (Math.Min(Input.SelectionStart, Input.SelectionEnd), Math.Max(Input.SelectionStart, Input.SelectionEnd));
        (a, b) = (Math.Clamp(a, 0, text.Length), Math.Clamp(b, 0, text.Length));
        if (a == b) a = b = Math.Clamp(Input.CaretIndex, 0, text.Length);
        Input.Text = text[..a] + v.Placeholder + text[b..];
        Input.CaretIndex = a + v.Placeholder.Length;
        Input.Focus();
    }
}
