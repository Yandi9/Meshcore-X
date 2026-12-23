using System.Collections.Concurrent;

namespace MC1.Core.Meshseq;

internal enum SeqWaveform { Sine, Triangle, Sawtooth, Square, Harmonics }

internal readonly record struct SeqExtraOscillator(float Ratio, float Level, float DetuneCents);

/// <summary>How one instrument sounds.</summary>
internal sealed class SeqRecipe
{
    public SeqWaveform Waveform { get; init; } = SeqWaveform.Sawtooth;
    public float[] Harmonics { get; init; } = [];
    public SeqExtraOscillator[] Extra { get; init; } = [];
    public float Attack { get; init; } = 0.005f;
    public float Decay { get; init; } = 0.3f;
    public float Sustain { get; init; } = 0.8f;
    public float Release { get; init; } = 0.1f;
    public float LowpassMultiplier { get; init; }
    public bool IsBandpass { get; init; }
    public float? Resonance { get; init; }
    public float FilterEnvAmount { get; init; }
    public float FilterEnvTime { get; init; } = 0.2f;
    public float VibratoRateHz { get; init; }
    public float VibratoDepthCents { get; init; }
    public float VibratoDelay { get; init; }
    public float TremoloRateHz { get; init; }
    public float TremoloDepth { get; init; }
    public float BendSemitones { get; init; }
    public float BendTime { get; init; }
    public float NoiseLevel { get; init; }
    public float NoiseDecay { get; init; }
    public float NoiseFilterMultiplier { get; init; }
    public float FmRatio { get; init; }
    public float FmIndex { get; init; }
    public float FmDecay { get; init; }
    public float PartialRatio { get; init; }
    public float PartialLevel { get; init; }
    public float PartialDecay { get; init; }
    public float Drive { get; init; }
    public float EchoDelay { get; init; }
    public float EchoFeedback { get; init; }
    public bool IsReverse { get; init; }
    public bool IsPitchedNoise { get; init; }

    public double Q => Resonance ?? (IsBandpass ? 1.0 : 0.7f);
    public bool UsesFadeSweep => FilterEnvTime < 0.4f && (Resonance ?? (IsBandpass ? 1.0f : 0.7f)) <= 1.0f && FilterEnvAmount > 0;
    public bool HasVibrato => VibratoRateHz > 0 && VibratoDepthCents != 0;
    public bool HasTremolo => TremoloRateHz > 0 && TremoloDepth > 0;
    public bool HasBend => BendSemitones != 0 && BendTime > 0;
    public bool HasFm => FmRatio > 0 && FmIndex > 0;
    public bool HasPartial => PartialRatio > 0 && PartialLevel > 0;
    public bool HasEcho => EchoDelay > 0 && EchoFeedback > 0;
}

internal static partial class SeqInstruments
{
    public const int Count = 128;
    private const int Default = 81;
    public static readonly double[] PhaseOffsets = [0, 0.5, 0.25, 0.75, 0.125, 0.625, 0.375, 0.875, 0.0625, 0.5625];
    public static int Clamp(int instrument) => instrument is >= 0 and < Count ? instrument : Default;
    public static float Level(int instrument) => Levels[Clamp(instrument)];
    public static SeqRecipe Recipe(int instrument) => Recipes[Clamp(instrument)];
}

internal static class SeqDsp
{
    public const double SampleRate = 44100;
    public const double LowpassCeilingHz = 16000, OpenedCeilingHz = 18000, LowpassOffsetHz = 300, MinimumCutoffHz = 20;
    public const float OutputGain = 1.4f, DrumLevel = 0.5f;
    public static readonly float SoftHitGain = (float)Math.Pow(10, -0.5);
    public const int TableSize = 2048;

    public static int Round(double v) => (int)Math.Round(v, MidpointRounding.AwayFromZero);
    public static double Coefficient(double timeConstant, double sampleRate) => timeConstant > 0 && sampleRate > 0 ? 1 - Math.Exp(-1 / (timeConstant * sampleRate)) : 1;

    private static readonly ConcurrentDictionary<int, float[]> Tables = new();

    /// <summary>One cycle of an instrument's harmonics, scaled to full level.</summary>
    public static float[]? HarmonicTable(int instrument)
    {
        var recipe = SeqInstruments.Recipe(instrument);
        if (recipe.Waveform != SeqWaveform.Harmonics) return null;
        return Tables.GetOrAdd(SeqInstruments.Clamp(instrument), _ =>
        {
            var t = new float[TableSize + 1];
            var peak = 0f;
            for (var i = 0; i < TableSize; i++)
            {
                var angle = i * (2 * MathF.PI / TableSize);
                var sum = 0f;
                for (var h = 0; h < recipe.Harmonics.Length; h++)
                    if (recipe.Harmonics[h] != 0) sum += recipe.Harmonics[h] * MathF.Sin((h + 1) * angle);
                t[i] = sum;
                peak = Math.Max(peak, Math.Abs(sum));
            }
            if (peak > 0) for (var i = 0; i < TableSize; i++) t[i] /= peak;
            t[TableSize] = t[0];
            return t;
        });
    }

    public static float Oscillator(double phase, double step, SeqWaveform waveform, float[]? table)
    {
        switch (waveform)
        {
            case SeqWaveform.Sine: return (float)Math.Sin(2 * Math.PI * phase);
            case SeqWaveform.Triangle: return (float)(phase < 0.5 ? 4 * phase - 1 : 3 - 4 * phase);
            case SeqWaveform.Sawtooth:
            {
                var p = phase + 0.5;
                if (p >= 1) p -= 1;
                return (float)(2 * p - 1 - PolyBlep(p, step));
            }
            case SeqWaveform.Square:
            {
                var half = phase + 0.5;
                if (half >= 1) half -= 1;
                return (float)((phase < 0.5 ? 1.0 : -1.0) + PolyBlep(phase, step) - PolyBlep(half, step));
            }
            default:
            {
                if (table is null) return (float)Math.Sin(2 * Math.PI * phase);
                var scaled = phase * TableSize;
                var i = (int)scaled;
                var frac = (float)(scaled - i);
                i &= TableSize - 1;
                return table[i] + (table[i + 1] - table[i]) * frac;
            }
        }
    }

    /// <summary>Rounds the corners of saw and square waves, so they don't alias.</summary>
    private static double PolyBlep(double phase, double dt)
    {
        if (dt is <= 0 or >= 0.5) return 0;
        if (phase < dt)
        {
            var x = phase / dt;
            return x + x - x * x - 1;
        }
        if (phase > 1 - dt)
        {
            var x = (phase - 1) / dt;
            return x * x + x + x + 1;
        }
        return 0;
    }

    private static readonly ConcurrentDictionary<int, float[]> NoiseTables = new();

    public static float[] Noise(double sampleRate) => NoiseTables.GetOrAdd(Math.Max(1, Round(sampleRate * 2)), length =>
    {
        var o = new float[length];
        ulong seed = 12345;
        for (var i = 0; i < length; i++)
        {
            seed = unchecked(seed * 1_103_515_245 + 12345) & 0x7FFF_FFFF;
            o[i] = (float)(seed / (double)0x3FFF_FFFF - 1.0);
        }
        return o;
    });

    public static float SoftClip(float s)
    {
        s = Math.Clamp(s, -2f, 2f);
        var magnitude = Math.Abs(s);
        if (magnitude <= 0.8f) return s;
        var shaped = 0.8f + 0.12f * MathF.Tanh((magnitude - 0.8f) / 0.12f);
        return s < 0 ? -shaped : shaped;
    }
}

internal enum SeqFilterKind { Lowpass, Bandpass, Highpass }

/// <summary>A resonant filter with Web Audio's rules (Q in decibels for low- and high-pass).</summary>
internal sealed class SeqBiquad
{
    private double _b0, _b1, _b2, _a1, _a2, _x1, _x2, _y1, _y2;

    public SeqBiquad(SeqFilterKind kind, double frequency, double q, double sampleRate) => Configure(kind, frequency, q, sampleRate);

    public void Configure(SeqFilterKind kind, double frequency, double q, double sampleRate)
    {
        var f = Math.Min(Math.Max(frequency, 20), Math.Max(20, sampleRate * 0.45));
        var w = 2 * Math.PI * f / sampleRate;
        double cos = Math.Cos(w), sin = Math.Sin(w);
        var alpha = kind == SeqFilterKind.Bandpass ? sin / (2 * Math.Max(q, 0.05)) : sin / (2 * Math.Pow(10, Math.Clamp(q, -40, 40) / 20));
        var a0 = 1 + alpha;
        switch (kind)
        {
            case SeqFilterKind.Lowpass: _b0 = (1 - cos) * 0.5 / a0; _b1 = (1 - cos) / a0; _b2 = _b0; break;
            case SeqFilterKind.Highpass: _b0 = (1 + cos) * 0.5 / a0; _b1 = -(1 + cos) / a0; _b2 = _b0; break;
            default: _b0 = alpha / a0; _b1 = 0; _b2 = -alpha / a0; break;
        }
        _a1 = -2 * cos / a0;
        _a2 = (1 - alpha) / a0;
    }

    public float Process(float input)
    {
        double x = input, y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
        _x2 = _x1;
        _x1 = x;
        _y2 = _y1;
        _y1 = double.IsFinite(y) ? y : 0;
        return (float)_y1;
    }
}

internal sealed record SeqFastArp(double StepSeconds, int[] Semitones);

internal sealed record SeqPlannedNote(double Start, double Duration, int Pitch, int? FromPitch, int Instrument, double PhaseOffset, float Gain, SeqFastArp? Arp);

/// <summary>One sounding note.</summary>
internal sealed class SeqActiveVoice
{
    private struct Layer { public double Ratio, Detune, Phase, FmPhase; public float Level; }

    private const double ReverseFloor = 0.0001;
    private readonly SeqRecipe _r;
    private readonly float[]? _table;
    private readonly double _baseFreq, _rate, _peak, _sustain, _decayC, _releaseC, _partialC, _bendC, _fmC, _sweepC, _targetCutoff, _burstC, _glideCents;
    private readonly int _end, _stop, _attack, _glideSamples;
    private readonly float _gain;
    private readonly Layer[] _layers;
    private readonly SeqFastArp? _arp;
    private readonly SeqBiquad? _filter, _bright, _burst;
    private readonly float[] _echo = [];
    private readonly SeqFilterKind _filterKind;
    private readonly float _driveNorm;
    private int _elapsed, _burstCursor, _echoCursor;
    private double _env, _tremolo, _vibrato, _partialPhase, _partialEnv, _bend, _fmDepth, _brightWeight = 1, _cutoff, _burstEnv, _noisePhase;

    public SeqActiveVoice(SeqPlannedNote n, double rate, int noiseOffset)
    {
        _r = SeqInstruments.Recipe(n.Instrument);
        _table = SeqDsp.HarmonicTable(n.Instrument);
        _rate = rate;
        _baseFreq = 440 * Math.Pow(2, (n.Pitch - 69) / 12.0);
        _gain = n.Gain * SeqInstruments.Level(n.Instrument);
        _burstCursor = noiseOffset;
        _arp = n.Arp;

        var duration = Math.Max(0.001, n.Duration);
        var endSec = _r.IsReverse ? duration : Math.Max(0.03, duration - Math.Min(0.02, duration * 0.1));
        double release = _r.Release, attack = _r.Attack;
        var stopSec = endSec + release * 4 + 0.05 + (_r.HasEcho ? _r.EchoDelay * 6.0 : 0);
        _end = Math.Max(1, SeqDsp.Round(endSec * rate));
        _stop = Math.Max(_end + 1, SeqDsp.Round(stopSec * rate));
        _sustain = _r.Sustain;
        var top = Math.Min(attack, endSec);
        _attack = Math.Max(0, SeqDsp.Round(top * rate));
        _peak = attack > 0 ? Math.Min(1, top / attack) : 1;
        _env = _r.IsReverse ? ReverseFloor : _attack == 0 ? _peak : 0;
        _decayC = SeqDsp.Coefficient(_r.Decay / 3.0, rate);
        _releaseC = SeqDsp.Coefficient(_r.IsReverse ? 0.01 : Math.Max(0.0005, release / 3), rate);

        var total = Math.Max(1e-6f, 1 + _r.Extra.Sum(e => e.Level));
        var phase = n.PhaseOffset % 1;
        _layers = new Layer[1 + _r.Extra.Length];
        _layers[0] = new Layer { Ratio = 1, Level = 1 / total, Detune = 1, Phase = phase, FmPhase = phase };
        for (var i = 0; i < _r.Extra.Length; i++)
        {
            var e = _r.Extra[i];
            _layers[i + 1] = new Layer { Ratio = e.Ratio, Level = e.Level / total, Detune = Math.Pow(2, e.DetuneCents / 1200.0), Phase = phase, FmPhase = phase };
        }

        if (_arp is null && n.FromPitch is { } from && from != n.Pitch)
        {
            var semitones = from - n.Pitch;
            _glideCents = semitones * 100.0;
            _glideSamples = Math.Max(1, SeqDsp.Round(Math.Min(Math.Min(0.16, 0.072 + 0.008 * Math.Abs(semitones)), duration * 0.5) * rate));
        }
        else if (_arp is null && _r.HasBend)
        {
            _bend = _r.BendSemitones * 100.0;
            _bendC = SeqDsp.Coefficient(_r.BendTime / 3.0, rate);
        }
        if (_r.HasFm) _fmC = SeqDsp.Coefficient(_r.FmDecay / 3.0, rate);
        _fmDepth = _r.FmIndex;
        if (_r.HasPartial)
        {
            _partialEnv = _r.PartialLevel;
            _partialC = SeqDsp.Coefficient(_r.PartialDecay / 3.0, rate);
        }

        _targetCutoff = Math.Min(SeqDsp.LowpassCeilingHz, _baseFreq * _r.LowpassMultiplier + (_r.IsBandpass ? 0 : SeqDsp.LowpassOffsetHz));
        _sweepC = SeqDsp.Coefficient(_r.FilterEnvTime / 3.0, rate);
        _filterKind = _r.IsBandpass ? SeqFilterKind.Bandpass : SeqFilterKind.Lowpass;
        if (_r.LowpassMultiplier > 0)
        {
            var opened = Math.Min(SeqDsp.OpenedCeilingHz, Math.Max(SeqDsp.MinimumCutoffHz, _targetCutoff * (1 + _r.FilterEnvAmount)));
            if (_r.FilterEnvAmount != 0 && _r.UsesFadeSweep)
            {
                _bright = new SeqBiquad(_filterKind, opened, _r.Q, rate);
                _filter = new SeqBiquad(_filterKind, _targetCutoff, _r.Q, rate);
            }
            else
            {
                _cutoff = _r.FilterEnvAmount != 0 ? opened : _targetCutoff;
                _filter = new SeqBiquad(_filterKind, _cutoff, _r.Q, rate);
            }
        }
        if (_r.NoiseLevel > 0)
        {
            _burst = new SeqBiquad(SeqFilterKind.Bandpass, Math.Min(15000, _baseFreq * _r.NoiseFilterMultiplier), 0.8, rate);
            _burstEnv = _r.NoiseLevel;
            _burstC = SeqDsp.Coefficient(_r.NoiseDecay / 3.0, rate);
        }
        if (_r.HasEcho) _echo = new float[Math.Max(1, SeqDsp.Round(_r.EchoDelay * (double)rate))];
        _driveNorm = _r.Drive > 0 ? MathF.Tanh(_r.Drive) : 0;
    }

    public bool IsFinished => _elapsed >= _stop;
    public float Activity => (float)_env * _gain;

    public float Next(float[] noise)
    {
        if (IsFinished) return 0;
        var i = _elapsed++;
        var signal = Source(PitchRatio(i), noise);

        if (_burst is not null && _burstEnv > 1e-6)
        {
            signal += _burst.Process(noise[_burstCursor++ % noise.Length]) * (float)_burstEnv;
            _burstEnv += ((i < _end ? _r.NoiseLevel * 0.35 : 0) - _burstEnv) * (i < _end ? _burstC : _releaseC);
        }
        if (_bright is not null)
        {
            var w = (float)_brightWeight;
            signal = _bright.Process(signal) * w + _filter!.Process(signal) * (1 - w);
            _brightWeight -= _brightWeight * _sweepC;
        }
        else if (_filter is not null)
        {
            if (_r.FilterEnvAmount != 0)
            {
                _cutoff += (_targetCutoff - _cutoff) * _sweepC;
                if ((i & 31) == 0) _filter.Configure(_filterKind, _cutoff, _r.Q, _rate);
            }
            signal = _filter.Process(signal);
        }
        if (_driveNorm > 1e-6f) signal = MathF.Tanh(_r.Drive * signal) / _driveNorm;
        if (_r.HasTremolo)
        {
            _tremolo = (_tremolo + _r.TremoloRateHz / _rate) % 1;
            var half = _r.TremoloDepth * 0.5f;
            signal *= 1 - half + half * (float)Math.Sin(2 * Math.PI * _tremolo);
        }
        var o = signal * (float)Envelope(i) * _gain;
        if (_echo.Length > 0)
        {
            o += _echo[_echoCursor] * _r.EchoFeedback;
            _echo[_echoCursor] = o;
            _echoCursor = (_echoCursor + 1) % _echo.Length;
        }
        return o;
    }

    private double PitchRatio(int i)
    {
        var cents = 0.0;
        if (_arp is { Semitones.Length: > 0 })
        {
            var step = Math.Clamp((int)Math.Floor(i / _rate / _arp.StepSeconds), 0, 19999);
            cents += _arp.Semitones[step % _arp.Semitones.Length] * 100.0;
        }
        else if (_glideSamples > 0)
        {
            if (i < _glideSamples) cents += _glideCents * (1 - (double)i / _glideSamples);
        }
        else if (_bend != 0)
        {
            cents += _bend;
            _bend -= _bend * _bendC;
        }
        if (_r.HasVibrato)
        {
            _vibrato = (_vibrato + _r.VibratoRateHz / _rate) % 1;
            double t = i / _rate, ramp = _r.VibratoDelay + 0.05;
            cents += Math.Sin(2 * Math.PI * _vibrato) * _r.VibratoDepthCents * (t < ramp ? t / Math.Max(ramp, 0.001) : 1);
        }
        return cents == 0 ? 1 : Math.Pow(2, cents / 1200);
    }

    private static double Wrap(double phase)
    {
        phase %= 1;
        return phase < 0 ? phase + 1 : phase;
    }

    private float Source(double pitchRatio, float[] noise)
    {
        if (_r.IsPitchedNoise)
        {
            var i = (int)(_noisePhase % noise.Length);
            var frac = (float)(_noisePhase - Math.Floor(_noisePhase));
            float a = noise[i], b = noise[(i + 1) % noise.Length];
            _noisePhase += pitchRatio;
            return a + (b - a) * frac;
        }
        var sum = 0f;
        for (var k = 0; k < _layers.Length; k++)
        {
            ref var l = ref _layers[k];
            var frequency = _baseFreq * l.Ratio * l.Detune * pitchRatio;
            if (_r.HasFm)
            {
                l.FmPhase = Wrap(l.FmPhase + _baseFreq * l.Ratio * _r.FmRatio / _rate);
                frequency += frequency * _fmDepth * Math.Sin(2 * Math.PI * l.FmPhase);
            }
            var dt = frequency / _rate;
            l.Phase = Wrap(l.Phase + dt);
            sum += SeqDsp.Oscillator(l.Phase, Math.Abs(dt), _r.Waveform, _table) * l.Level;
        }
        if (_r.HasFm) _fmDepth += (_r.FmIndex * 0.15 - _fmDepth) * _fmC;
        if (_partialEnv > 1e-6)
        {
            _partialPhase = (_partialPhase + _baseFreq * _r.PartialRatio / _rate) % 1;
            sum += (float)(Math.Sin(2 * Math.PI * _partialPhase) * _partialEnv);
            _partialEnv -= _partialEnv * _partialC;
        }
        return sum;
    }

    private double Envelope(int i)
    {
        var current = _env;
        if (i >= _end) _env -= _env * _releaseC;
        else if (_r.IsReverse) _env = Math.Pow(ReverseFloor, 1 - (double)(i + 1) / _end);
        else if (i < _attack) _env = _peak * (i + 1) / _attack;
        else if (_sustain < 1) _env += (_sustain - _env) * _decayC;
        return current;
    }
}

/// <summary>One sounding drum hit.</summary>
internal sealed class SeqActiveDrum
{
    private const double Floor = 0.0001;
    private readonly int _sound, _total;
    private readonly float _gain;
    private readonly double _rate;
    private readonly SeqBiquad? _filter;
    private int _elapsed, _noiseCursor;
    private double _phase;

    public SeqActiveDrum(int sound, float gain, double rate, int noiseOffset)
    {
        _sound = sound;
        _gain = gain;
        _rate = rate;
        _noiseCursor = noiseOffset;
        (double body, _filter) = sound switch
        {
            0 => (0.31, null),
            1 => (0.17, new SeqBiquad(SeqFilterKind.Highpass, 1200, 1, rate)),
            2 => (0.045, new SeqBiquad(SeqFilterKind.Highpass, 7000, 1, rate)),
            3 => (0.3, new SeqBiquad(SeqFilterKind.Highpass, 7000, 1, rate)),
            4 => (0.21, new SeqBiquad(SeqFilterKind.Bandpass, 1400, 1.2, rate)),
            5 => (0.08, new SeqBiquad(SeqFilterKind.Bandpass, 392 * 1.5, 1.4, rate)),
            6 => (0.08, new SeqBiquad(SeqFilterKind.Bandpass, 587 * 1.5, 1.4, rate)),
            _ => (1.1, new SeqBiquad(SeqFilterKind.Highpass, 4500, 1, rate)),
        };
        _total = Math.Max(1, SeqDsp.Round((body + 0.05) * rate));
    }

    public bool IsFinished => _elapsed >= _total;
    public float Activity => _gain * (float)Math.Max(0, 1 - (double)_elapsed / _total);

    public float Next(float[] noise)
    {
        if (IsFinished) return 0;
        var t = _elapsed++ / _rate;
        double Filtered() => _filter!.Process(noise[_noiseCursor++ % noise.Length]);
        double raw;
        switch (_sound)
        {
            case 0:
                _phase = (_phase + Ramp(150, 45, t, 0.12) / _rate) % 1;
                raw = Math.Sin(2 * Math.PI * _phase) * Envelope(t, 0.001, 0.9, 0.3);
                break;
            case 1:
                raw = Filtered() * Envelope(t, 0.001, 0.42, 0.16);
                _phase = (_phase + Ramp(220, 160, t, 0.05) / _rate) % 1;
                raw += (_phase < 0.5 ? 4 * _phase - 1 : 3 - 4 * _phase) * Envelope(t, 0.001, 0.32, 0.07);
                break;
            case 2: raw = Filtered() * Envelope(t, 0.001, 0.26, 0.045); break;
            case 3: raw = Filtered() * Envelope(t, 0.001, 0.26, 0.3); break;
            case 4:
                raw = Filtered() * (t < 0.011 ? Ramp(0.5, 0.06, t, 0.009) : t < 0.022 ? Ramp(0.5, 0.06, t - 0.011, 0.009)
                    : t < 0.031 ? Ramp(0.5, 0.06, t - 0.022, 0.009) : t < 0.2 ? Ramp(0.4, Floor, t - 0.031, 0.169) : 0);
                break;
            case 5:
            case 6:
            {
                var f = _sound == 5 ? 392.0 : 587.0;
                var dt = Ramp(f * 1.06, f, t, 0.012) / _rate;
                _phase = (_phase + dt) % 1;
                raw = _filter!.Process(SeqDsp.Oscillator(_phase, dt, SeqWaveform.Square, null)) * Envelope(t, 0.001, 0.55, 0.07);
                break;
            }
            default: raw = Filtered() * Envelope(t, 0.003, 0.28, 1.1); break;
        }
        return (float)raw * _gain;
    }

    private static double Envelope(double t, double attack, double peak, double decay) =>
        t < attack ? Ramp(Floor, peak, t, attack) : t - attack >= decay ? 0 : Ramp(peak, Floor, t - attack, decay);

    private static double Ramp(double from, double to, double t, double duration) => from * Math.Pow(to / from, Math.Clamp(t / duration, 0, 1));
}

/// <summary>A tune laid out in seconds, ready to be rendered.</summary>
public sealed class SeqPlan
{
    internal SeqSong Song { get; }
    internal List<SeqPlannedNote> Notes { get; } = [];
    internal double Origin { get; }
    internal float DrumGain { get; }
    /// <summary>Length of one pass, in seconds.</summary>
    public double PassSeconds { get; }

    public SeqPlan(SeqSong song)
    {
        Song = song;
        var step = song.StepSeconds;
        Origin = song.SwungStep(0);
        PassSeconds = song.TotalSteps > 0 ? (song.SwungStep(song.TotalSteps) - Origin) * step : 0;
        DrumGain = SeqDsp.DrumLevel * (float)SeqSong.LevelGain(song.Drums.Level);
        var (bus, shares) = song.MixFactors();
        var (leaders, suppressed) = song.FastArpGroups();
        double Duration(int start, int length) => Math.Max(0.001,
            song.SwingUnit > 0 ? (song.SwungStep(start + length) - song.SwungStep(start)) * step : length * step);
        for (var v = 0; v < song.Voices.Count; v++)
        {
            if (suppressed.Contains(v)) continue;
            var voice = song.Voices[v];
            var gain = (float)(bus * SeqSong.LevelGain(voice.Level) * shares[v]);
            var phase = v < SeqInstruments.PhaseOffsets.Length ? SeqInstruments.PhaseOffsets[v] : 0;
            if (leaders.TryGetValue(v, out var group))
            {
                foreach (var s in SeqSong.HeldSegments(song.NotesOf(group.Members)))
                    Notes.Add(new SeqPlannedNote((song.SwungStep(s.Start) - Origin) * step, Duration(s.Start, s.Length), s.Pitches[0], null, voice.Instrument, phase, gain,
                        new SeqFastArp(Math.Max(0.001, group.StepMs / 1000.0), s.Pitches.Select(p => p - s.Pitches[0]).ToArray())));
                continue;
            }
            var glides = song.GlidesFrom(v);
            for (var i = 0; i < voice.Notes.Count; i++)
            {
                var n = voice.Notes[i];
                Notes.Add(new SeqPlannedNote((song.SwungStep(n.Start) - Origin) * step, Duration(n.Start, n.Length), n.Pitch, glides[i], voice.Instrument, phase, gain, null));
            }
        }
        Notes = Notes.OrderBy(n => n.Start).ThenBy(n => n.Pitch).ToList();
    }

    internal (int From, int To) DrumSteps(double start, double end)
    {
        var step = Song.StepSeconds;
        if (Song.TotalSteps <= 0 || step <= 0) return (0, 0);
        return (Math.Max(0, (int)Math.Floor(start / step + Origin - Song.SwingOffsetSteps) - 1), Math.Min(Song.TotalSteps, (int)Math.Ceiling(end / step + Origin) + 1));
    }

    /// <summary>The gain that keeps the loudest moment of the tune from clipping (1 = as is).</summary>
    public float HeadroomGain(CancellationToken ct = default)
    {
        if (PassSeconds <= 0) return 1;
        const double rate = 16000;
        var stream = new SeqStream(this, rate, softClip: false, maxSeconds: Math.Min(PassSeconds + 2, 30));
        var buffer = new float[(int)rate];
        var peak = 0f;
        int n;
        while ((n = stream.Render(buffer)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < n; i++) peak = Math.Max(peak, Math.Abs(buffer[i]));
        }
        var adjusted = peak * 1.12f;
        return adjusted > 0.8f ? 0.8f / adjusted : 1;
    }
}

/// <summary>Renders a tune in pieces (mono, −1…1), so long tunes start playing at once.</summary>
public sealed class SeqStream
{
    private const int MaxVoices = 48, MaxDrums = 16;
    private readonly SeqPlan _plan;
    private readonly double _rate;
    private readonly float _trim;
    private readonly bool _loop, _softClip;
    private readonly long? _maxFrames;
    private readonly int _fade;
    private readonly float[] _noise;
    private readonly List<SeqActiveVoice> _voices = [];
    private readonly List<SeqActiveDrum> _drums = [];
    private long _at, _rendered;
    private int _noiseSeed;

    public SeqStream(SeqPlan plan, double sampleRate = SeqDsp.SampleRate, bool loop = false, float trim = 1, bool softClip = true, double startSeconds = 0, double? maxSeconds = null)
    {
        _plan = plan;
        _rate = Math.Max(8000, sampleRate);
        _loop = loop;
        _trim = trim;
        _softClip = softClip;
        _noise = SeqDsp.Noise(_rate);
        _fade = Math.Max(1, SeqDsp.Round(0.005 * _rate));
        _maxFrames = maxSeconds is { } m ? (long)Math.Round(m * _rate) : null;
        IsFinished = plan.PassSeconds <= 0 || _maxFrames == 0;
        _at = (long)Math.Round(Math.Clamp(startSeconds, 0, Math.Max(0, plan.PassSeconds)) * _rate, MidpointRounding.AwayFromZero);
    }

    public bool IsFinished { get; private set; }

    /// <summary>Fills the buffer with what comes next; returns how much (0 at the end).</summary>
    public int Render(float[] buffer)
    {
        if (IsFinished) return 0;
        var pass = Math.Max(1, (long)Math.Round(_plan.PassSeconds * _rate, MidpointRounding.AwayFromZero));
        long? hardEnd = _loop ? null : pass + (long)(2 * _rate);
        long frames = buffer.Length;
        if (hardEnd is { } h) frames = Math.Min(frames, h - _at);
        if (_maxFrames is { } m) frames = Math.Min(frames, m - _rendered);
        if (frames <= 0) { IsFinished = true; return 0; }

        var (voices, drums) = Triggers(_at, _at + frames);
        int nextVoice = 0, nextDrum = 0;
        for (var i = 0; i < frames; i++)
        {
            var now = _at + i;
            while (nextVoice < voices.Count && voices[nextVoice].At <= now) Start(voices[nextVoice++].Note);
            while (nextDrum < drums.Count && drums[nextDrum].At <= now) Start(drums[nextDrum++].Hit);
            float voiceSum = 0, drumSum = 0;
            for (var k = _voices.Count - 1; k >= 0; k--)
            {
                voiceSum += _voices[k].Next(_noise);
                if (_voices[k].IsFinished) _voices.RemoveAt(k);
            }
            for (var k = _drums.Count - 1; k >= 0; k--)
            {
                drumSum += _drums[k].Next(_noise);
                if (_drums[k].IsFinished) _drums.RemoveAt(k);
            }
            var mixed = (voiceSum + drumSum * _plan.DrumGain) * SeqDsp.OutputGain * _trim;
            if (_softClip) mixed = SeqDsp.SoftClip(mixed);
            if (!float.IsFinite(mixed)) mixed = 0;
            // A short fade where the sound is cut off, so it doesn't click.
            var left = Math.Min(hardEnd - now ?? long.MaxValue, _maxFrames - (_rendered + i) ?? long.MaxValue);
            if (left <= _fade) mixed *= (float)Math.Max(0, left - 1) / _fade;
            buffer[i] = mixed;
        }
        _at += frames;
        _rendered += frames;
        if ((_maxFrames is { } cap && _rendered >= cap) || (hardEnd is { } end && _at >= end) || (!_loop && _at >= pass && _voices.Count == 0 && _drums.Count == 0))
            IsFinished = true;
        return (int)frames;
    }

    private (List<(long At, SeqPlannedNote Note)>, List<(long At, SeqDrumHit Hit)>) Triggers(long from, long to)
    {
        var voices = new List<(long At, SeqPlannedNote Note)>();
        var drums = new List<(long At, SeqDrumHit Hit)>();
        double start = from / _rate, end = to / _rate, pass = _plan.PassSeconds;
        var first = Math.Max(0, (int)Math.Floor(start / pass));
        var last = _loop ? Math.Max(first, (int)Math.Floor(Math.Max(0, end - 1e-9) / pass)) : 0;
        for (var p = first; p <= last; p++)
        {
            double origin = p * pass, localStart = start - origin, localEnd = end - origin;
            for (var i = LowerBound(Math.Max(0, localStart - 1e-6)); i < _plan.Notes.Count; i++)
            {
                var n = _plan.Notes[i];
                if (n.Start >= localEnd + 1e-6) break;
                var at = (long)Math.Round((origin + n.Start) * _rate, MidpointRounding.AwayFromZero);
                if (at >= from && at < to) voices.Add((at, n));
            }
            var (a, b) = _plan.DrumSteps(localStart, localEnd);
            foreach (var hit in _plan.Song.DrumHits(a, b))
            {
                var at = (long)Math.Round((origin + (_plan.Song.SwungStep(hit.Step) - _plan.Origin) * _plan.Song.StepSeconds) * _rate, MidpointRounding.AwayFromZero);
                if (at >= from && at < to) drums.Add((at, hit));
            }
        }
        return (voices.OrderBy(v => v.At).ToList(), drums.OrderBy(d => d.At).ThenBy(d => d.Hit.Sound).ToList());
    }

    private int LowerBound(double target)
    {
        int low = 0, high = _plan.Notes.Count;
        while (low < high)
        {
            var mid = (low + high) / 2;
            if (_plan.Notes[mid].Start < target) low = mid + 1; else high = mid;
        }
        return low;
    }

    private void Start(SeqPlannedNote n)
    {
        if (_voices.Count >= MaxVoices) _voices.Remove(_voices.MinBy(v => v.Activity)!);
        _noiseSeed = (_noiseSeed + 997) & 0xFFFF;
        _voices.Add(new SeqActiveVoice(n, _rate, _noiseSeed));
    }

    private void Start(SeqDrumHit hit)
    {
        if (_drums.Count >= MaxDrums) _drums.Remove(_drums.MinBy(d => d.Activity)!);
        _noiseSeed = (_noiseSeed + 613) & 0xFFFF;
        _drums.Add(new SeqActiveDrum(hit.Sound, hit.IsSoft ? SeqDsp.SoftHitGain : 1, _rate, _noiseSeed));
    }
}
