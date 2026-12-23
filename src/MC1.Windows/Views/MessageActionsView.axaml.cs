using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using MC1.Windows.Services;
using MC1.Windows.ViewModels;

namespace MC1.Windows.Views;

public partial class MessageActionsView : UserControl
{
    public MessageActionsView()
    {
        InitializeComponent();
        // Up and down move through the actions like in a menu.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is not (Key.Down or Key.Up) || TopLevel.GetTopLevel(this)?.FocusManager is not { } focus) return;
            if (KeyboardNavigationHandler.GetNext(focus.GetFocusedElement() ?? this, e.Key == Key.Down ? NavigationDirection.Next : NavigationDirection.Previous) is { } next)
                next.Focus(NavigationMethod.Directional);
            e.Handled = true;
        });
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is not MessageActionsViewModel vm) return;
        // The full emoji list takes a moment to build, so only when it's asked for.
        vm.PropertyChanged += (_, p) => { if (p.PropertyName == nameof(vm.ShowAllEmoji) && vm.ShowAllEmoji) AllEmoji.Content ??= EmojiList(emoji => vm.ReactCommand.Execute(emoji)); };
    }

    /// <summary>Every emoji by group, each a button.</summary>
    public static Control EmojiList(Action<string> pick)
    {
        var groups = new StackPanel { Spacing = 2 };
        foreach (var g in EmojiCatalog.Groups)
        {
            var title = new TextBlock { Text = g.Name, Margin = new Thickness(4, 6, 0, 2) };
            title.Classes.Add("caption");
            groups.Children.Add(title);
            groups.Children.Add(new ItemsControl
            {
                ItemsSource = g.Emoji,
                ItemsPanel = new FuncTemplate<Panel?>(() => new WrapPanel { Width = 330 }),
                ItemTemplate = new FuncDataTemplate<string>((emoji, _) =>
                {
                    var b = new Button { Content = emoji };
                    b.Classes.Add("emoji");
                    b.Click += (_, _) => pick(emoji);
                    return b;
                }),
            });
        }
        return new ScrollViewer { MaxHeight = 260, Content = groups };
    }
}
