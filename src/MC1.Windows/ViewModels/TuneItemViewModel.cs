using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MC1.Core.Meshseq;
using MC1.Windows.Services;

namespace MC1.Windows.ViewModels;

/// <summary>A tune (meshseq) with its play button, bars and loop switch.</summary>
public sealed partial class TuneItemViewModel(string id, SeqSong song, SeqSummary summary) : ObservableObject
{
    private bool _listening;

    public SeqSummary Summary { get; } = summary;
    public string Title => string.IsNullOrWhiteSpace(Summary.Message) ? L.T("Music sequence") : Summary.Message;
    public string Info => Summary.IsPlayable ? L.F("{0} · {1} BPM", Summary.DurationText, Summary.Bpm) : L.T("Unsupported sequence format");
    public bool IsPlayable => Summary.IsPlayable;
    public float[] Bars => Summary.Waveform;

    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private bool _loop = summary.LoopByDefault;
    [ObservableProperty] private string? _problem;

    public string LoopTip => Loop ? L.T("Looping enabled") : L.T("Looping disabled");

    partial void OnLoopChanged(bool value)
    {
        OnPropertyChanged(nameof(LoopTip));
        TunePlayer.Instance.SetLoop(id, value);
    }

    [RelayCommand]
    private void Toggle()
    {
        Listen();
        TunePlayer.Instance.Toggle(id, song, Loop);
    }

    public void Seek(double at)
    {
        if (!IsPlayable) return;
        Listen();
        TunePlayer.Instance.Seek(id, song, Loop, at);
    }

    public void StopIfPlaying() { if (IsPlaying) TunePlayer.Instance.Stop(); }

    /// <summary>The chat was loaded again while this tune plays: show it playing.</summary>
    public void Follow()
    {
        if (TunePlayer.Instance.PlayingId != id) return;
        Listen();
        OnPlayer();
    }

    /// <summary>Follows the player from the first click until this tune's sound ends.</summary>
    private void Listen()
    {
        Problem = null;
        if (_listening) return;
        _listening = true;
        TunePlayer.Instance.Changed += OnPlayer;
        TunePlayer.Instance.Failed += OnFailed;
    }

    private void OnPlayer()
    {
        IsPlaying = TunePlayer.Instance.PlayingId == id;
        Progress = IsPlaying ? TunePlayer.Instance.Progress : 0;
        if (IsPlaying) return;
        _listening = false;
        TunePlayer.Instance.Changed -= OnPlayer;
        // "Failed" follows right after the stop.
        Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (!_listening) TunePlayer.Instance.Failed -= OnFailed; });
    }

    private void OnFailed(string reason) => Problem = L.T("Unable to play sequence.") + " " + reason;
}
