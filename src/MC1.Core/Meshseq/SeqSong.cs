namespace MC1.Core.Meshseq;

/// <summary>A tune that can't be read: a newer revision, or damaged data.</summary>
public sealed class SeqException(bool unsupported = false) : Exception(unsupported ? "Unsupported meshseq revision" : "Damaged meshseq data")
{
    public bool IsUnsupported { get; } = unsupported;
}

/// <summary>Decoding stopped because the tune expands to more events than a chat bubble should ever unpack.</summary>
internal sealed class SeqEventCapException : Exception;

public readonly record struct SeqNote(int Start, int Length, int Pitch);
public sealed record SeqHeldSegment(int Start, int Length, int[] Pitches);
public readonly record struct SeqDrumHit(int Step, int Sound, bool IsSoft);

public sealed class SeqVoice(int lowestNote, int instrument)
{
    public int LowestNote { get; init; } = lowestNote;
    public int Instrument { get; init; } = instrument;
    public List<SeqNote> Notes { get; init; } = [];
    public int EndStep { get; init; }
    public int? Level { get; set; }
    public bool Glide { get; set; }
    public int? FastArpMs { get; set; }
    public int TotalSteps => Math.Max(Notes.Count == 0 ? 0 : Notes.Max(n => n.Start + n.Length), EndStep);
}

/// <summary>One drum pattern: the steps each of the eight kit sounds is hit on.</summary>
public sealed class SeqDrumPattern
{
    public const int SoundCount = 8;
    public int[][] Hits { get; init; } = Enumerable.Repeat(Array.Empty<int>(), SoundCount).ToArray();
    public bool HasHits(int patternSteps) => Hits.Any(s => s.Any(h => h < patternSteps));
}

public sealed class SeqDrums
{
    public int Bars { get; set; } = 2;
    public List<SeqDrumPattern> Patterns { get; set; } = [new()];
    public List<SeqDrumPattern> SoftPatterns { get; set; } = [new()];
    public List<int> Order { get; set; } = [];
    public int? Level { get; set; }
}

/// <summary>A decoded meshseq tune (port of MeshCore One's MeshSeqSong).</summary>
public sealed class SeqSong
{
    internal const int FullLevel = 15;
    internal const int MaxVoices = 10;
    internal const int MaxPatterns = 8;
    internal const int MaxSwing = 100;
    internal const double MaxSeconds = 600;
    internal const double MinLoopSeconds = 1;

    public int StepsPerQuarter { get; init; }
    public int Bpm { get; init; }
    public int? CustomBarSteps { get; init; }
    public bool HasLoopFlag { get; init; }
    public int? PickupSteps { get; set; }
    public int SwingAmount { get; set; }
    public bool SwingSixteenths { get; set; }
    public string? Message { get; set; }
    public List<SeqVoice> Voices { get; init; } = [];
    public List<int[]> VoiceGroups { get; set; } = [];
    public SeqDrums Drums { get; init; } = new();

    public int BarSteps => CustomBarSteps is > 0 ? CustomBarSteps.Value : 4 * StepsPerQuarter;
    public int PatternSteps => Drums.Bars * BarSteps;
    public int LeadSteps => PickupSteps is { } p && p > 0 && p < BarSteps ? BarSteps - p : 0;

    private int[]? _order;
    private bool _orderKnown;

    /// <summary>The order drum patterns play in; null when there are no drums.</summary>
    public int[]? DrumOrder
    {
        get
        {
            if (_orderKnown) return _order;
            var raw = Drums.Order.Count == 0 ? [0] : Drums.Order.Select(o => o >= 0 && o < Drums.Patterns.Count ? o : 0).ToArray();
            _order = raw.Distinct().Any(o => Drums.Patterns[o].HasHits(PatternSteps)) ? raw : null;
            _orderKnown = true;
            return _order;
        }
    }

    public int TotalSteps => Math.Max(DrumOrder is { } o ? PatternSteps * o.Length : 0, Voices.Count == 0 ? 0 : Voices.Max(v => v.TotalSteps));
    public double StepSeconds => Bpm > 0 && StepsPerQuarter > 0 ? 60.0 / Bpm / StepsPerQuarter : 0;
    public double DurationSeconds => TotalSteps * StepSeconds;
    public bool IsPlayable => TotalSteps > 0 && DurationSeconds > 0;
    public bool LoopsByDefault => HasLoopFlag && DurationSeconds >= MinLoopSeconds;

    public string Meter
    {
        get
        {
            var whole = 4 * StepsPerQuarter;
            foreach (var d in new[] { 4, 8, 16, 32 })
                if (whole > 0 && BarSteps * d % whole == 0) return $"{BarSteps * d / whole}/{d}";
            return $"{BarSteps}st";
        }
    }

    // MARK: Swing

    internal int SwingUnit
    {
        get
        {
            if (SwingAmount <= 0 || StepsPerQuarter % 3 == 0) return 0;
            var divisor = SwingSixteenths ? 4 : 2;
            return StepsPerQuarter % divisor == 0 ? StepsPerQuarter / divisor : 0;
        }
    }

    internal double SwingOffsetSteps => SwingUnit is var u && u > 0 ? u * (double)Math.Min(SwingAmount, MaxSwing) / 300.0 : 0;

    /// <summary>Where a step sounds, in steps, with the tune's swing.</summary>
    public double SwungStep(int step)
    {
        var unit = SwingUnit;
        if (unit <= 0) return step;
        var period = 2 * unit;
        var offset = SwingOffsetSteps;
        double u = unit, pos = ((step + LeadSteps) % period + period) % period;
        var delta = pos <= u ? pos * (u + offset) / u : u + offset + (pos - u) * (u - offset) / u;
        return step + delta - pos;
    }

    // MARK: Mixing

    internal static double LevelGain(int? level) => level is { } l && l < FullLevel ? Math.Pow(10, -(FullLevel - Math.Max(0, l)) * 2.0 / 20.0) : 1;

    /// <summary>The stretches a group of notes is held together (what a fast arpeggio cycles through).</summary>
    internal static List<SeqHeldSegment> HeldSegments(IEnumerable<SeqNote> notes)
    {
        var events = new List<(int Step, int Delta, int Pitch)>();
        foreach (var n in notes)
        {
            events.Add((n.Start, 1, n.Pitch));
            events.Add((n.Start + n.Length, -1, n.Pitch));
        }
        var sorted = events.OrderBy(e => e.Step).ToList();
        var held = new SortedDictionary<int, int>();
        var bounds = new List<(int Step, int[] Pitches)>();
        for (var i = 0; i < sorted.Count;)
        {
            var step = sorted[i].Step;
            var struck = false;
            for (; i < sorted.Count && sorted[i].Step == step; i++)
            {
                held[sorted[i].Pitch] = held.GetValueOrDefault(sorted[i].Pitch) + sorted[i].Delta;
                struck |= sorted[i].Delta > 0;
            }
            var pitches = held.Where(h => h.Value > 0).Select(h => h.Key).ToArray();
            if (bounds.Count > 0 && !struck && bounds[^1].Pitches.AsSpan().SequenceEqual(pitches)) continue;
            bounds.Add((step, pitches));
        }
        var segments = new List<SeqHeldSegment>();
        for (var i = 0; i + 1 < bounds.Count; i++)
            if (bounds[i].Pitches.Length > 0 && bounds[i + 1].Step > bounds[i].Step)
                segments.Add(new SeqHeldSegment(bounds[i].Step, bounds[i + 1].Step - bounds[i].Step, bounds[i].Pitches));
        return segments;
    }

    /// <summary>Fast-arpeggio groups: the voice that plays each (with its speed and members), and the voices it replaces.</summary>
    internal (Dictionary<int, (int StepMs, int[] Members)> Leaders, HashSet<int> Suppressed) FastArpGroups()
    {
        var leaders = new Dictionary<int, (int, int[])>();
        var suppressed = new HashSet<int>();
        foreach (var g in VoiceGroups)
        {
            if (g.Length == 0 || g[0] >= Voices.Count || Voices[g[0]].FastArpMs is not { } ms) continue;
            leaders[g[0]] = (ms, g);
            foreach (var m in g.Skip(1)) if (m < Voices.Count) suppressed.Add(m);
        }
        return (leaders, suppressed);
    }

    internal IEnumerable<SeqNote> NotesOf(IEnumerable<int> members) => members.Where(m => m >= 0 && m < Voices.Count).SelectMany(m => Voices[m].Notes);

    /// <summary>How loud the whole mix and each voice play, so many parts together don't overload.</summary>
    internal (double Bus, double[] Shares) MixFactors()
    {
        var share = new double[Voices.Count];
        Array.Fill(share, 1);
        var grouped = new HashSet<int>();
        var parts = 0;
        foreach (var g in VoiceGroups)
        {
            var active = g.Where(v => v >= 0 && v < Voices.Count && Voices[v].Notes.Count > 0).ToArray();
            if (active.Length < 2) continue;
            parts++;
            var fast = g[0] < Voices.Count && Voices[g[0]].FastArpMs is not null;
            foreach (var v in active)
            {
                share[v] = fast ? (v == g[0] ? 1 : 0) : 1 / Math.Sqrt(active.Length);
                grouped.Add(v);
            }
        }
        for (var i = 0; i < Voices.Count; i++) if (!grouped.Contains(i) && Voices[i].Notes.Count > 0) parts++;
        return (parts > 2 ? Math.Sqrt(2.0 / parts) : 1, share);
    }

    /// <summary>For each note of a voice, the pitch it slides in from (null: it doesn't).</summary>
    public int?[] GlidesFrom(int voice)
    {
        var v = Voices[voice];
        var o = new int?[v.Notes.Count];
        if (!v.Glide) return o;
        for (var i = 1; i < o.Length; i++)
        {
            var p = v.Notes[i - 1];
            if (p.Start + p.Length >= v.Notes[i].Start && p.Pitch != v.Notes[i].Pitch) o[i] = p.Pitch;
        }
        return o;
    }

    /// <summary>The drum hits on steps <paramref name="from"/> up to (not including) <paramref name="to"/>.</summary>
    public IEnumerable<SeqDrumHit> DrumHits(int from, int to)
    {
        to = Math.Min(to, TotalSteps);
        from = Math.Max(0, from);
        if (from >= to || DrumOrder is not { } order || PatternSteps <= 0) yield break;
        for (var slot = from / PatternSteps; slot <= (to - 1) / PatternSteps; slot++)
        {
            var index = order[slot % order.Length];
            var pattern = Drums.Patterns[index];
            var soft = index < Drums.SoftPatterns.Count ? Drums.SoftPatterns[index] : null;
            for (var sound = 0; sound < SeqDrumPattern.SoundCount; sound++)
                foreach (var local in pattern.Hits[sound])
                {
                    if (local >= PatternSteps) continue;
                    var step = slot * PatternSteps + local;
                    if (step >= from && step < to) yield return new SeqDrumHit(step, sound, soft is not null && soft.Hits[sound].Contains(local));
                }
        }
    }
}
