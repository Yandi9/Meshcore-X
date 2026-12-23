using MC1.Core.Maps;
using MeshCore;

namespace MC1.Windows.Services;

/// <summary>
/// The Live Map's sounds, made here (no sound files): a soft tick as a packet passes a repeater and two notes when it reaches
/// this radio, different for each kind of packet. Left and right follow the place on the map.
/// </summary>
public sealed class LiveMapSounds : IDisposable
{
    private const int Rate = 44100;
    /// <summary>With more packets on their way than this, only arrivals sound.</summary>
    private const int MaxSoundingPackets = 4;
    private const int MaxSoundsPerSecond = 8;

    private readonly object _lock = new();
    private readonly List<Voice> _voices = [];
    private readonly List<double> _played = [];
    private IPlayingSound? _output;
    private bool _on;

    private sealed class Voice(float[] samples, float left, float right)
    {
        public readonly float[] Samples = samples;
        public readonly float Left = left, Right = right;
        public int At;
    }

    public static bool IsAvailable => Audio.Output is not null;

    /// <summary>Opens the sound output while the map is watched, and closes it afterwards.</summary>
    public void SetOn(bool on)
    {
        if (_on == on) return;
        _on = on;
        if (!on) { _output?.Dispose(); _output = null; lock (_lock) _voices.Clear(); return; }
        try { _output = Audio.Output?.Play(Rate, 2, Mix, bufferMs: 20); }
        catch (Exception ex) { ViewModels.AppHost.Core.Log.Warn("Sound", "Live Map: " + ex.Message); _on = false; }
    }

    /// <param name="pan">-1 (left) to 1 (right) for a place.</param>
    public void Play(IEnumerable<LiveMapAnimations.Crossing> crossings, int packetsOnTheirWay, double now, Func<GeoPoint, double> pan)
    {
        if (_output is null) return;
        _played.RemoveAll(t => now - t >= 1);
        var all = crossings.ToList();
        var chosen = all.Where(c => c.Hop is null && c.IsFirstCopy).ToList();
        if (packetsOnTheirWay <= MaxSoundingPackets) chosen.AddRange(all.Where(c => c.Hop is not null));
        foreach (var c in chosen)
        {
            if (_played.Count >= MaxSoundsPerSecond) return;
            _played.Add(now);
            var p = Math.Clamp(pan(c.At), -1, 1) * 0.7;
            var angle = (p + 1) * Math.PI / 4;
            var samples = c.Hop is not null ? Tick(c.IsUncertain) : Arrival(c.Type);
            lock (_lock) _voices.Add(new Voice(samples, (float)Math.Cos(angle), (float)Math.Sin(angle)));
        }
    }

    private int Mix(float[] buffer)
    {
        if (!_on) return 0;
        Array.Clear(buffer);
        lock (_lock)
        {
            foreach (var v in _voices)
                for (var i = 0; i < buffer.Length / 2 && v.At < v.Samples.Length; i++, v.At++)
                {
                    buffer[i * 2] += v.Samples[v.At] * v.Left;
                    buffer[i * 2 + 1] += v.Samples[v.At] * v.Right;
                }
            _voices.RemoveAll(v => v.At >= v.Samples.Length);
        }
        for (var i = 0; i < buffer.Length; i++) buffer[i] = MathF.Tanh(buffer[i]);
        return buffer.Length;
    }

    private static readonly Dictionary<string, float[]> Made = [];

    private static float[] Tick(bool uncertain) => Get(uncertain ? "tick?" : "tick", () => Notes(uncertain ? [(392, 0)] : [(784, 0)], 0.09, uncertain ? 0.10 : 0.14));

    private static float[] Arrival(PayloadType type) => Get("arrival" + type, () => Notes(type switch
    {
        PayloadType.GroupText => [(587.33, 0), (880, 0.09)],
        PayloadType.TextMessage => [(659.26, 0), (987.77, 0.09), (1318.5, 0.18)],
        PayloadType.GroupData => [(587.33, 0), (739.99, 0.07), (880, 0.14)],
        PayloadType.Advert => [(440, 0), (554.37, 0.1)],
        PayloadType.Ack => [(1174.7, 0)],
        PayloadType.Trace => [(880, 0), (659.26, 0.08), (880, 0.16)],
        PayloadType.Path => [(493.88, 0), (659.26, 0.08)],
        PayloadType.Request or PayloadType.AnonRequest => [(698.46, 0), (587.33, 0.08)],
        PayloadType.Response => [(587.33, 0), (698.46, 0.08)],
        _ => [(523.25, 0)],
    }, 0.32, 0.2));

    private static float[] Get(string key, Func<float[]> make)
    {
        if (!Made.TryGetValue(key, out var s)) Made[key] = s = make();
        return s;
    }

    /// <summary>Soft bell-like notes: a sine with a quieter octave, a quick start and an even fade.</summary>
    private static float[] Notes((double Hz, double At)[] notes, double seconds, double level)
    {
        var samples = new float[(int)((notes[^1].At + seconds) * Rate)];
        foreach (var (hz, at) in notes)
            for (int i = 0, k = (int)(at * Rate); i < seconds * Rate && k < samples.Length; i++, k++)
            {
                var t = i / (double)Rate;
                var envelope = Math.Min(1, t / 0.004) * Math.Exp(-t * 5.5 / seconds) * Math.Min(1, (seconds - t) / 0.01);
                samples[k] += (float)(level * envelope * (Math.Sin(2 * Math.PI * hz * t) + 0.25 * Math.Sin(4 * Math.PI * hz * t)));
            }
        return samples;
    }

    public void Dispose() => SetOn(false);
}
