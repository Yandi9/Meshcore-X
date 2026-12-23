using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MC1.Core.Mcoimg;
using MC1.Core.Services;
using MC1.Core.Utilities;

namespace MC1.Windows.ViewModels;

public sealed record PaintColor(int Index, string Name, string Hex);

/// <summary>Draws a 16 × 16 picture that fits in one packet.</summary>
public sealed partial class PixelPaintViewModel : ViewModelBase
{
    private readonly ConversationViewModel _chat;
    private readonly Debouncer _measure;
    private int _run;

    public PixelPaintViewModel(ConversationViewModel chat, PixelDraft draft)
    {
        _chat = chat;
        Draft = draft;
        _measure = new Debouncer(TimeSpan.FromMilliseconds(120), () => _ = MeasureAsync());
        string[] names = [L.T("White"), L.T("Gray"), L.T("Black"), L.T("Red"), L.T("Yellow"), L.T("Green"), L.T("Blue"), L.T("Purple")];
        Colors = names.Select((n, i) => new PaintColor(i, n, $"#{McoPalette.Color(i, PixelDraft.Profile):X6}")).ToList();
        _color = Colors[draft.Color];
        Refresh();
        _ = MeasureAsync();
    }

    public PixelDraft Draft { get; }
    public IReadOnlyList<PaintColor> Colors { get; }
    public Action? Close { get; set; }

    [ObservableProperty] private PaintColor _color;
    [ObservableProperty] private bool _showGrid = true;
    [ObservableProperty] private bool _canUndo;
    [ObservableProperty] private bool _canRedo;
    [ObservableProperty] private bool _isBlank;
    [ObservableProperty] private string _sizeText = "";
    [ObservableProperty] private double _fill;
    [ObservableProperty] private bool _isTooLarge;
    [ObservableProperty] private bool _canSend;
    [ObservableProperty] private string? _error;

    public bool IsBrush { get => Draft.Tool == PixelTool.Brush; set => Pick(PixelTool.Brush, value); }
    public bool IsEraser { get => Draft.Tool == PixelTool.Eraser; set => Pick(PixelTool.Eraser, value); }
    public bool IsFill { get => Draft.Tool == PixelTool.Fill; set => Pick(PixelTool.Fill, value); }

    private void Pick(PixelTool tool, bool on)
    {
        if (on) Draft.Tool = tool;
        OnPropertyChanged(nameof(IsBrush));
        OnPropertyChanged(nameof(IsEraser));
        OnPropertyChanged(nameof(IsFill));
    }

    partial void OnColorChanged(PaintColor value)
    {
        if (value is null) return;
        Draft.Color = value.Index;
        if (Draft.Tool == PixelTool.Eraser) Pick(PixelTool.Brush, true);
    }

    /// <summary>The canvas changed the drawing.</summary>
    public void Refresh()
    {
        CanUndo = Draft.CanUndo;
        CanRedo = Draft.CanRedo;
        IsBlank = Draft.IsBlank;
        Error = null;
        _measure.Trigger();
    }

    private async Task MeasureAsync()
    {
        var run = ++_run;
        var (image, asData) = (Draft.Image, _chat.SendsPicturesAsData);
        var measured = await Task.Run(() => { try { return _chat.MeasurePicture(McoCodec.EncodeDrawing(image, asData)); } catch (McoImageException) { return null; } });
        if (run != _run) return;
        SizeText = measured is null ? L.T("Unable to encode the drawing.") : L.F("{0} of {1} bytes", measured.Bytes, measured.MaxBytes);
        Fill = measured is { MaxBytes: > 0 } ? Math.Min(1, (double)measured.Bytes / measured.MaxBytes) : 0;
        IsTooLarge = measured is { State: RichDraftState.TooLarge };
        CanSend = measured is { IsSendable: true } && !Draft.IsBlank;
    }

    [RelayCommand] private void Undo() { Draft.Undo(); Refresh(); }
    [RelayCommand] private void Redo() { Draft.Redo(); Refresh(); }
    [RelayCommand] private void Clear() { Draft.Clear(); Refresh(); }

    [RelayCommand]
    private async Task Send()
    {
        Error = null;
        if (!_chat.CanPost) { Error = _chat.Banner ?? L.T("You can't post here."); return; }
        if (!Core.IsConnected) { Error = L.T("Connect to your radio to send messages."); return; }
        try
        {
            var (image, asData) = (Draft.Image, _chat.SendsPicturesAsData);
            var text = await Task.Run(() => McoCodec.EncodeDrawing(image, asData));
            if (_chat.MeasurePicture(text) is { IsSendable: false } d) { Error = MessageService.DraftProblem(d); return; }
            _chat.Post(text);
            Draft.Clear();
            Close?.Invoke();
        }
        catch (Exception ex) { Error = ex is McoImageException ? L.T("Unable to encode the drawing.") : ex.Message; }
    }
}
