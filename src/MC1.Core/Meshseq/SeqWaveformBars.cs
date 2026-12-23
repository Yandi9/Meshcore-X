namespace MC1.Core.Meshseq;

/// <summary>The little loudness picture of a tune in its bubble: how loud each 48th of it sounds to the ear.</summary>
internal static class SeqWaveformBars
{
    public const int Count = 48;

    public static SeqSummary Summarize(SeqSong song, int payloadBytes, string canonicalText) => new(canonicalText, payloadBytes,
        song.DurationSeconds, song.IsPlayable, song.Bpm, song.Meter, song.Voices.Count(v => v.Notes.Count > 0), song.DrumOrder is not null,
        song.LoopsByDefault, song.Message, Build(song));

    private static float[] Build(SeqSong song)
    {
        var swungTotal = song.SwungStep(song.TotalSteps);
        var stepSeconds = song.StepSeconds;
        if (song.TotalSteps <= 0 || swungTotal <= 0 || stepSeconds <= 0) return [];
        var (bus, shares) = song.MixFactors();
        var (leaders, suppressed) = song.FastArpGroups();
        var bucket = swungTotal / Count;
        var power = new double[Count];
        for (var v = 0; v < song.Voices.Count; v++)
        {
            if (suppressed.Contains(v)) continue;
            var voice = song.Voices[v];
            var notes = leaders.TryGetValue(v, out var g)
                ? SeqSong.HeldSegments(song.NotesOf(g.Members)).Select(s => new SeqNote(s.Start, s.Length, s.Pitches[0])).ToList()
                : voice.Notes;
            if (notes.Count == 0) continue;
            var recipe = SeqInstruments.Recipe(voice.Instrument);
            var gain = bus * shares[v] * SeqSong.LevelGain(voice.Level) * SeqInstruments.Level(voice.Instrument);
            var decay = Math.Max(0.08, recipe.Decay) * 0.45 / stepSeconds;
            AddVoice(notes, song, gain, voice.Instrument, Math.Min(recipe.Sustain, 0.35), decay, bucket, power);
        }
        var drumGain = SeqSong.LevelGain(song.Drums.Level) * SeqDsp.DrumLevel;
        foreach (var hit in song.DrumHits(0, song.TotalSteps))
        {
            var b = Math.Clamp((int)(song.SwungStep(hit.Step) / swungTotal * Count), 0, Count - 1);
            var a = drumGain * Loudness.Drum(hit.Sound) * (hit.IsSoft ? SeqDsp.SoftHitGain : 1);
            power[b] += a * a;
        }
        var energy = power.Select(Math.Sqrt).ToArray();
        var top = energy.Max();
        return energy.Select(e => top > 0 ? (float)(e / top) : 0f).ToArray();
    }

    private static void AddVoice(List<SeqNote> notes, SeqSong song, double gain, int instrument, double sustain, double decaySteps, double bucket, double[] power)
    {
        foreach (var n in notes)
        {
            double start = song.SwungStep(n.Start), end = song.SwungStep(n.Start + n.Length);
            var first = Math.Clamp((int)Math.Floor(start / bucket), 0, Count - 1);
            var last = Math.Min(Count - 1, Math.Max(first, (int)Math.Floor(Math.Max(start, end - 0.0001) / bucket)));
            double onset = Loudness.Weight(instrument, n.Pitch, true), body = Loudness.Weight(instrument, n.Pitch, false);
            for (var b = first; b <= last; b++)
            {
                double from = Math.Max(b * bucket, start), to = Math.Min((b + 1) * bucket, end), overlap = Math.Max(0, to - from) / bucket;
                if (overlap <= 0) continue;
                var elapsed = Math.Max(0, (from + to) * 0.5 - start);
                var envelope = b == first ? 1 : 0.55 * (sustain + (1 - sustain) * Math.Exp(-elapsed / decaySteps));
                var a = gain * (b == first ? onset : body) * envelope;
                power[b] += a * a * overlap;
            }
        }
    }

    /// <summary>A-weighted loudness of instruments and drums.</summary>
    private static class Loudness
    {
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int, int, bool), double> Weights = new();
        private static readonly Lazy<double[]> Drums = new(() => Enumerable.Range(0, SeqDrumPattern.SoundCount).Select(Measure).ToArray());

        public static double Drum(int sound) => Drums.Value[Math.Clamp(sound, 0, SeqDrumPattern.SoundCount - 1)];

        public static double Weight(int instrument, int pitch, bool attack)
        {
            instrument = SeqInstruments.Clamp(instrument);
            var reference = Weights.GetOrAdd((instrument, 69, false), k => Ratio(k.Item1, k.Item2, k.Item3));
            var raw = Weights.GetOrAdd((instrument, pitch, attack), k => Ratio(k.Item1, k.Item2, k.Item3));
            return reference > 0.000001 ? raw / reference : raw;
        }

        private static double Ratio(int instrument, int pitch, bool attack)
        {
            var r = SeqInstruments.Recipe(instrument);
            var f = 440 * Math.Pow(2, (pitch - 69) / 12.0);
            double? cutoff = null;
            if (r.LowpassMultiplier > 0)
            {
                var cut = Math.Min(SeqDsp.LowpassCeilingHz, f * r.LowpassMultiplier + (r.IsBandpass ? 0 : SeqDsp.LowpassOffsetHz));
                cutoff = attack && r.FilterEnvAmount != 0 ? Math.Min(SeqDsp.OpenedCeilingHz, Math.Max(SeqDsp.MinimumCutoffHz, cut * (1 + r.FilterEnvAmount))) : cut;
            }
            if (r.IsPitchedNoise) return AWeight(cutoff ?? f);
            var total = 1 + r.Extra.Sum(e => (double)e.Level);
            double weighted = 0, plain = 0;
            void Partial(double frequency, double amplitude)
            {
                if (amplitude <= 0 || frequency >= SeqDsp.SampleRate * 0.45) return;
                var p = amplitude * amplitude;
                var a = AWeight(frequency);
                plain += p;
                weighted += p * a * a * (cutoff is { } c ? FilterPower(frequency / c, r.IsBandpass) : 1);
            }
            void Wave(double fundamental, double level)
            {
                if (level <= 0 || fundamental <= 0) return;
                switch (r.Waveform)
                {
                    case SeqWaveform.Sine: Partial(fundamental, level); break;
                    case SeqWaveform.Harmonics: for (var h = 0; h < r.Harmonics.Length; h++) Partial(fundamental * (h + 1), level * r.Harmonics[h]); break;
                    default:
                        for (var h = 1; h <= 8192 && fundamental * h < SeqDsp.SampleRate * 0.45; h += r.Waveform == SeqWaveform.Sawtooth ? 1 : 2)
                            Partial(fundamental * h, level / (r.Waveform == SeqWaveform.Triangle ? (double)h * h : h));
                        break;
                }
            }
            Wave(f, 1 / total);
            foreach (var e in r.Extra) Wave(f * e.Ratio, e.Level / total);
            return plain > 0 ? Math.Sqrt(weighted / plain) : 0;
        }

        private static double FilterPower(double ratio, bool bandpass)
        {
            if (!bandpass) return 1 / (1 + ratio * ratio * ratio * ratio);
            var detune = ratio - 1 / ratio;
            return 1 / (1 + detune * detune);
        }

        private const double Low = 20.598997, MidLow = 107.65265, MidHigh = 737.86223, High = 12194.217;

        private static double AWeight(double f)
        {
            if (f <= 0 || !double.IsFinite(f)) return 0;
            double f2 = f * f, h2 = High * High;
            var ratio = h2 * f2 * f2 / ((f2 + Low * Low) * Math.Sqrt((f2 + MidLow * MidLow) * (f2 + MidHigh * MidHigh)) * (f2 + h2));
            return ratio * Math.Pow(10, 2.0 / 20);
        }

        private static double Measure(int sound)
        {
            const double rate = SeqDsp.SampleRate;
            var filter = new AWeightFilter(rate);
            var drum = new SeqActiveDrum(sound, 1, rate, 0);
            var noise = SeqDsp.Noise(rate);
            var ring = new double[SeqDsp.Round(0.05 * rate)];
            double sum = 0, top = 0;
            int cursor = 0, filled = 0;
            while (!drum.IsFinished)
            {
                var s = filter.Process(drum.Next(noise));
                s *= s;
                if (filled == ring.Length) sum -= ring[cursor]; else filled++;
                ring[cursor] = s;
                sum = Math.Max(0, sum + s);
                cursor = (cursor + 1) % ring.Length;
                if (filled == ring.Length) top = Math.Max(top, sum / ring.Length);
            }
            if (filled > 0 && filled < ring.Length) top = Math.Max(top, sum / filled);
            return Math.Sqrt(top);
        }

        private sealed class AWeightFilter
        {
            private readonly double[][] _stages;
            private readonly double[,] _state = new double[3, 4];
            private readonly double _gain = 1;

            public AWeightFilter(double rate)
            {
                double k = 2 * rate, low = 2 * Math.PI * Low, midLow = 2 * Math.PI * MidLow, midHigh = 2 * Math.PI * MidHigh, high = 2 * Math.PI * High;
                _stages = [Section(1, 0, 2 * low, low * low, k), Section(1, 0, midLow + high, midLow * high, k), Section(0, 1, midHigh + high, midHigh * high, k)];
                // Scaled so a 1 kHz tone comes out at its A-weighted level.
                var n = SeqDsp.Round(0.1 * rate);
                var sum = 0.0;
                for (var i = 0; i < n; i++)
                {
                    var o = Process(Math.Sin(2 * Math.PI * 1000 / rate * i));
                    if (i >= n / 2) sum += o * o;
                }
                _gain = AWeight(1000) / Math.Sqrt(2) / Math.Sqrt(sum / (n - n / 2));
                Array.Clear(_state);
            }

            private static double[] Section(double n2, double n0, double d1, double d0, double k)
            {
                double k2 = k * k, scale = 1 / (k2 + d1 * k + d0);
                return [(n2 * k2 + n0) * scale, (-2 * n2 * k2 + 2 * n0) * scale, (n2 * k2 + n0) * scale, (-2 * k2 + 2 * d0) * scale, (k2 - d1 * k + d0) * scale];
            }

            public double Process(double x)
            {
                for (var s = 0; s < 3; s++)
                {
                    var c = _stages[s];
                    var y = c[0] * x + c[1] * _state[s, 0] + c[2] * _state[s, 1] - c[3] * _state[s, 2] - c[4] * _state[s, 3];
                    _state[s, 1] = _state[s, 0];
                    _state[s, 0] = x;
                    _state[s, 3] = _state[s, 2];
                    _state[s, 2] = y;
                    x = y;
                }
                return _gain * x;
            }
        }
    }
}
