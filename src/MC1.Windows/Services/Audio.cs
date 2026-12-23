using Avalonia.Threading;
using MC1.Core.Meshseq;

namespace MC1.Windows.Services;

/// <summary>A sound that is playing.</summary>
public interface IPlayingSound : IDisposable
{
    /// <summary>Seconds heard so far.</summary>
    double Position { get; }
    bool IsFinished { get; }
}

/// <summary>Plays generated sound on this PC's speakers (null where there's no sound output).</summary>
public interface IAudioOutput
{
    /// <param name="render">Fills the buffer with samples between -1 and 1 (interleaved when stereo) and returns how many it wrote; 0 ends the sound. Called on a background thread.</param>
    /// <param name="bufferMs">Length of each of the four buffers played after each other: short ones answer sooner.</param>
    IPlayingSound Play(int sampleRate, int channels, Func<float[], int> render, int bufferMs = 40);
}

public static class Audio
{
    public static IAudioOutput? Output { get; set; }
}

/// <summary>Plays the tunes in chats, one at a time.</summary>
public sealed class TunePlayer
{
    private const int Rate = 44100;
    /// <summary>A looping tune stops by itself after this long.</summary>
    private const double MaxLoopSeconds = 300;
    public static TunePlayer Instance { get; } = new();

    private readonly DispatcherTimer _timer;
    private IPlayingSound? _sound;
    private double _start;
    private SeqPlan? _plan;
    private float _trim = 1;
    private bool _loop;
    private int _generation;

    private TunePlayer()
    {
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick += (_, _) => Tick();
    }

    /// <summary>The message whose tune plays (null: silence).</summary>
    public string? PlayingId { get; private set; }

    /// <summary>Where the tune is, 0 to 1.</summary>
    public double Progress { get; private set; }

    /// <summary>What plays, or how far it is, changed (on the UI thread).</summary>
    public event Action? Changed;

    /// <summary>A tune couldn't be played.</summary>
    public event Action<string>? Failed;

    public void Toggle(string id, SeqSong song, bool loop)
    {
        if (PlayingId == id) Stop();
        else _ = PlayAsync(id, song, loop, 0);
    }

    public void Seek(string id, SeqSong song, bool loop, double progress)
    {
        if (PlayingId == id && _plan is { } plan) Start(plan, Math.Clamp(progress, 0, 1) * plan.PassSeconds);
        else _ = PlayAsync(id, song, loop, progress);
    }

    public void SetLoop(string id, bool loop)
    {
        if (PlayingId != id || _loop == loop) return;
        _loop = loop;
        if (_plan is { } plan) Start(plan, Progress * plan.PassSeconds);
    }

    private async Task PlayAsync(string id, SeqSong song, bool loop, double from)
    {
        // The tune before ends without a pause in between, so its player and the new one hear of the change together.
        Silence();
        var generation = _generation;
        (PlayingId, _loop, Progress) = (id, loop, from);
        Changed?.Invoke();
        try
        {
            // Long tunes take a moment to prepare.
            var (plan, trim) = await Task.Run(() => { var p = new SeqPlan(song); return (p, p.HeadroomGain()); });
            if (generation != _generation) return;
            (_plan, _trim) = (plan, trim);
            Start(plan, from * plan.PassSeconds);
        }
        catch (Exception ex)
        {
            if (generation != _generation) return;
            Stop();
            Failed?.Invoke(ex.Message);
        }
    }

    private void Start(SeqPlan plan, double at)
    {
        _sound?.Dispose();
        var output = Audio.Output ?? throw new InvalidOperationException(L.T("No sound output on this PC."));
        var stream = new SeqStream(plan, Rate, _loop, _trim, startSeconds: at, maxSeconds: _loop ? MaxLoopSeconds : null);
        _start = at;
        _sound = output.Play(Rate, 1, stream.Render);
        _timer.Start();
        Tick();
    }

    private void Tick()
    {
        if (_sound is not { } sound || _plan is not { } plan) return;
        if (sound.IsFinished) { Stop(); return; }
        var at = _start + sound.Position;
        Progress = plan.PassSeconds <= 0 ? 0 : _loop ? at % plan.PassSeconds / plan.PassSeconds : Math.Min(1, at / plan.PassSeconds);
        Changed?.Invoke();
    }

    private void Silence()
    {
        _generation++;
        _timer.Stop();
        _sound?.Dispose();
        (_sound, _plan) = (null, null);
    }

    public void Stop()
    {
        Silence();
        if (PlayingId is null) return;
        (PlayingId, Progress) = (null, 0);
        Changed?.Invoke();
    }
}
