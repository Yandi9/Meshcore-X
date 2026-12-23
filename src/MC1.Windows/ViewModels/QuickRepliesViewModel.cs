using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MC1.Core.Utilities;

namespace MC1.Windows.ViewModels;

public sealed record QuickReplyRow(QuickReply Item, string Preview)
{
    public string Text => Item.Text;
    public bool HasPreview => Preview.Length > 0 && Preview != Item.Text;
}

/// <summary>Edits the quick replies and quick messages.</summary>
public sealed partial class QuickRepliesViewModel : ViewModelBase
{
    private readonly bool _ready;

    public QuickRepliesViewModel()
    {
        var s = Core.Settings.Current.QuickReplies;
        _separator = (int)s.Separator;
        _uppercaseHex = s.UppercaseHex;
        _zeroHop = s.ZeroHopAsNumber ? 1 : 0;
        Reload();
        _ready = true;
    }

    public ObservableCollection<QuickReplyRow> Replies { get; } = [];
    public ObservableCollection<QuickReplyRow> Messages { get; } = [];
    public IReadOnlyList<string> Separators { get; } = ["A1,2B", "A1 → 2B", "A1 2B"];
    public IReadOnlyList<string> ZeroHopLabels { get; } = ["direct", "0-hop"];
    [ObservableProperty] private int _separator;
    [ObservableProperty] private bool _uppercaseHex;
    [ObservableProperty] private int _zeroHop;
    [ObservableProperty] private bool _hasReplies;
    [ObservableProperty] private bool _hasMessages;

    partial void OnSeparatorChanged(int value) => SaveFormat();
    partial void OnUppercaseHexChanged(bool value) => SaveFormat();
    partial void OnZeroHopChanged(int value) => SaveFormat();

    private void SaveFormat()
    {
        if (!_ready) return;
        Core.Settings.Update(s =>
        {
            s.QuickReplies.Separator = (HopSeparator)Math.Clamp(Separator, 0, 2);
            s.QuickReplies.UppercaseHex = UppercaseHex;
            s.QuickReplies.ZeroHopAsNumber = ZeroHop == 1;
        });
        Reload();
    }

    /// <summary>A made-up message, to show what a template becomes.</summary>
    internal static QuickReplyContext Sample { get; } = new()
    {
        HasMessage = true, Sender = "Alex", Hops = ["a1", "2b"], FirstHopName = "Hilltop", LastHopName = "Harbor", Snr = 8.5, Rssi = -92, Arrivals = 2,
        ReceivedAt = DateTimeOffset.Now, BatteryPercent = 84, BatteryVolts = 4.02, Region = "west", Latitude = 37.7749, Longitude = -122.4194, AltitudeMeters = 16,
    };

    internal static string PreviewOf(string text) => QuickReplyText.Resolve(text, Sample with { Now = DateTimeOffset.Now, Metric = Core.Settings.Current.UseMetricUnits }, Core.Settings.Current.QuickReplies, out _) ?? "";

    private void Reload()
    {
        Replies.Clear();
        Messages.Clear();
        foreach (var i in Core.Settings.Current.QuickReplies.Items) (i.IsMessage ? Messages : Replies).Add(new QuickReplyRow(i, PreviewOf(i.Text)));
        HasReplies = Replies.Count > 0;
        HasMessages = Messages.Count > 0;
    }

    private void Change(Action<List<QuickReply>> edit)
    {
        Core.Settings.Update(s => { var items = s.QuickReplies.Items.ToList(); edit(items); s.QuickReplies.Items = items; });
        Reload();
    }

    [RelayCommand] private Task AddReply() => EditAsync(new QuickReply(), true);
    [RelayCommand] private Task AddMessage() => EditAsync(new QuickReply { IsMessage = true }, true);
    [RelayCommand] private Task Edit(QuickReplyRow row) => EditAsync(row.Item, false);

    private async Task EditAsync(QuickReply item, bool isNew)
    {
        var editor = new QuickReplyEditorViewModel(item);
        await AppHost.Dialogs.ShowDialog(editor, (item.IsMessage, isNew) switch
        {
            (false, true) => L.T("New reply"), (false, false) => L.T("Edit reply"), (true, true) => L.T("New quick message"), _ => L.T("Edit quick message"),
        }, 480, 470);
        if (editor.Result is not { } text) return;
        Change(items =>
        {
            var changed = new QuickReply { Id = item.Id, IsMessage = item.IsMessage, Text = text };
            var at = items.FindIndex(i => i.Id == item.Id);
            if (at >= 0) items[at] = changed; else items.Add(changed);
        });
    }

    [RelayCommand] private void Delete(QuickReplyRow row) => Change(items => items.RemoveAll(i => i.Id == row.Item.Id));
    [RelayCommand] private void MoveUp(QuickReplyRow row) => Move(row, -1);
    [RelayCommand] private void MoveDown(QuickReplyRow row) => Move(row, 1);

    /// <summary>Swaps it with its neighbour of the same kind.</summary>
    private void Move(QuickReplyRow row, int by) => Change(items =>
    {
        var at = items.FindIndex(i => i.Id == row.Item.Id);
        for (var k = at + by; at >= 0 && k >= 0 && k < items.Count; k += by)
            if (items[k].IsMessage == items[at].IsMessage) { (items[at], items[k]) = (items[k], items[at]); return; }
    });

    [RelayCommand]
    private async Task RestoreDefaults()
    {
        if (!await AppHost.Dialogs.Confirm(L.T("Restore defaults?"), L.T("Your own quick replies and the path format are replaced with the defaults."), L.T("Restore"), true)) return;
        var d = new QuickReplySettings();
        Core.Settings.Update(s => s.QuickReplies = d);
        (Separator, UppercaseHex, ZeroHop) = ((int)d.Separator, d.UppercaseHex, d.ZeroHopAsNumber ? 1 : 0);
        Reload();
    }
}

public sealed record QuickReplyVariable(string Name, string Placeholder);

public sealed partial class QuickReplyEditorViewModel : ViewModelBase
{
    public QuickReplyEditorViewModel(QuickReply item)
    {
        _text = item.Text;
        Variables = QuickReplyText.TokensFor(item.IsMessage).Select(t => new QuickReplyVariable(QuickReplyText.Name(t), QuickReplyText.Placeholder(t))).ToList();
        Watermark = item.IsMessage ? L.T("Type a message or insert variables below") : L.T("Type a reply or insert variables below");
        Update();
    }

    public IReadOnlyList<QuickReplyVariable> Variables { get; }
    public string Watermark { get; }
    [ObservableProperty] private string _text;
    [ObservableProperty] private string _preview = "";
    [ObservableProperty] private bool _canSave;
    public string? Result { get; private set; }
    public Action? Close { get; set; }

    partial void OnTextChanged(string value) => Update();

    private void Update()
    {
        CanSave = !string.IsNullOrWhiteSpace(Text);
        Preview = CanSave ? L.F("Preview: {0}", QuickRepliesViewModel.PreviewOf(Text)) : "";
    }

    [RelayCommand]
    private void Save()
    {
        if (!CanSave) return;
        Result = Text.Trim();
        Close?.Invoke();
    }
}
