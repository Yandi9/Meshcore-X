using System.Numerics;

namespace MC1.Core.Meshseq;

/// <summary>Reads the binary form of a tune (codec revision 4; port of MeshCore One's MeshSeqV4Decoder).</summary>
public static class SeqDecoder
{
    /// <summary>Tunes shown in chats unpack at most this many events.</summary>
    internal const int ChatEventCap = 65535;
    private const int MaxEventsPerVoice = 65535;
    private const int MaxLowestNote = 99;
    private static readonly int[] Durations = [1, 2, 3, 4, 6, 8, 12, 16];
    private static readonly (int Low, int Instrument)[] CoreVoices = [(60, 81), (31, 38)];
    private static readonly (int Low, int Instrument)[] ExtraVoices = [(60, 4), (48, 89), (60, 11), (60, 73), (48, 48), (60, 56), (28, 33), (48, 24)];

    private sealed class Reader(byte[] bytes, int cap)
    {
        public readonly byte[] Bytes = bytes;
        public int At;
        private int _events;

        public byte Next(int limit) => At < limit ? Bytes[At++] : throw new SeqException();

        public int VarInt(int limit)
        {
            int first = Next(limit);
            if ((first & 0x80) == 0) return first;
            int second = Next(limit);
            return (second & 0x80) == 0 ? (first & 0x7F) | (second << 7) : throw new SeqException();
        }

        public void Count(int events)
        {
            _events += events;
            if (cap > 0 && _events > cap) throw new SeqEventCapException();
        }
    }

    /// <param name="eventCap">Most note events to unpack (0: only the format's own limits).</param>
    public static SeqSong Decode(byte[] payload, int eventCap = 0)
    {
        var (song, parts, start) = ParseHeader(payload);
        var r = new Reader(payload, eventCap) { At = start };
        for (var v = 0; v < 2; v++) if ((parts & (1 << v)) != 0) song.Voices[v] = ReadVoice(r, payload.Length);
        if ((parts & 4) != 0) song.Drums.Patterns[0] = ReadDrums(r, payload.Length, song.PatternSteps);
        if ((parts & 0x10) != 0) ReadExtensions(r, song);
        else if (r.At < payload.Length) throw new SeqException();
        if (song.TotalSteps <= 0 || song.TotalSteps * 60.0 / song.Bpm / song.StepsPerQuarter > SeqSong.MaxSeconds) throw new SeqException();
        return song;
    }

    private static (SeqSong Song, int Parts, int BodyStart) ParseHeader(byte[] b)
    {
        if (b.Length < 3) throw new SeqException();
        int revision = b[0] >> 4, spq = b[0] & 15, parts = b[2], at = 3;
        if (spq == 0) throw new SeqException();
        if (revision != 4) throw new SeqException(unsupported: revision > 4);
        int? bar = null;
        if ((parts & 8) != 0)
        {
            if (b.Length < 4 || b[3] == 0) throw new SeqException();
            bar = b[3];
            at = 4;
        }
        return (new SeqSong
        {
            StepsPerQuarter = spq,
            Bpm = b[1] + 40,
            CustomBarSteps = bar,
            HasLoopFlag = (parts & 0x80) != 0,
            Voices = CoreVoices.Select(v => new SeqVoice(v.Low, v.Instrument)).ToList(),
            Drums = new SeqDrums { Bars = ((parts >> 5) & 3) + 1 },
        }, parts, at);
    }

    private static SeqVoice ReadVoice(Reader r, int limit)
    {
        if (r.At + 3 > limit) throw new SeqException();
        int lowest = r.Next(limit), instrument = r.Next(limit) & 0x7F;
        if (lowest > MaxLowestNote) throw new SeqException();
        var length = r.VarInt(limit);
        var end = r.At + length;
        if (end > limit) throw new SeqException();
        var events = new List<(int Code, int Steps)>();
        while (r.At < end)
        {
            int b = r.Next(end), code = b >> 3, d = b & 7;
            if (code != 30)
            {
                if (events.Count >= MaxEventsPerVoice) throw new SeqException();
                r.Count(1);
                events.Add((code, Durations[d]));
                continue;
            }
            // A repeat of earlier events: a short form, and a long one with another byte.
            int y = r.Next(end), count, distance;
            if ((y & 0x80) != 0)
            {
                int z = r.Next(end);
                count = ((d << 6) | ((y >> 1) & 63)) + 2;
                distance = (((y & 1) << 8) | z) + 1;
            }
            else
            {
                count = ((d << 1) | ((y >> 6) & 1)) + 2;
                distance = (y & 63) + 1;
            }
            var from = events.Count - distance;
            if (from < 0 || events.Count + count > MaxEventsPerVoice) throw new SeqException();
            r.Count(count);
            for (var q = 0; q < count; q++) events.Add(events[from + q]);
        }
        var notes = new List<SeqNote>();
        var step = 0;
        var sounding = false;
        foreach (var (code, steps) in events)
        {
            if (code == 31)
            {
                if (sounding) notes[^1] = notes[^1] with { Length = notes[^1].Length + steps };
            }
            else if (code > 0)
            {
                notes.Add(new SeqNote(step, steps, lowest + code - 1));
                sounding = true;
            }
            else sounding = false;
            step += steps;
        }
        var lastEnd = notes.Count == 0 ? 0 : notes.Max(n => n.Start + n.Length);
        return new SeqVoice(lowest, instrument) { Notes = notes, EndStep = step > lastEnd ? step : 0 };
    }

    private static SeqDrumPattern ReadDrums(Reader r, int limit, int patternSteps)
    {
        int mask = r.Next(limit), size = (patternSteps + 7) / 8;
        var hits = new int[SeqDrumPattern.SoundCount][];
        for (var sound = 0; sound < hits.Length; sound++)
        {
            hits[sound] = [];
            if ((mask & (1 << sound)) == 0) continue;
            if (r.At + size > limit) throw new SeqException();
            hits[sound] = Enumerable.Range(0, patternSteps).Where(s => (r.Bytes[r.At + (s >> 3)] & (1 << (s & 7))) != 0).ToArray();
            r.At += size;
        }
        return new SeqDrumPattern { Hits = hits };
    }

    private static void ReadExtensions(Reader r, SeqSong song)
    {
        var bytes = r.Bytes;
        var seen = new HashSet<int>();
        var levels = new Dictionary<int, int>();
        var soft = new Dictionary<int, SeqDrumPattern>();
        var groupMasks = new List<int>();
        var fast = new List<(int Voice, int Ms)>();
        var glide = 0;
        while (r.At < bytes.Length)
        {
            if (r.At + 2 > bytes.Length) throw new SeqException();
            int type = r.Next(bytes.Length);
            if (type is >= 1 and <= 10 && !seen.Add(type)) throw new SeqException();
            var length = r.VarInt(bytes.Length);
            int start = r.At, end = start + length;
            if (end > bytes.Length) throw new SeqException();
            if (length > 0)
                switch (type)
                {
                    case 1: ReadArrangement(r, end, song); break;
                    case 2:
                    {
                        int mask = r.Next(end);
                        for (var k = 0; k < 8; k++)
                        {
                            if ((mask & (1 << k)) == 0) continue;
                            while (song.Voices.Count <= k + 2)
                            {
                                var (low, instrument) = ExtraVoices[(song.Voices.Count - 2) % ExtraVoices.Length];
                                song.Voices.Add(new SeqVoice(low, instrument));
                            }
                            song.Voices[k + 2] = ReadVoice(r, end);
                        }
                        break;
                    }
                    case 3: for (var i = start; i < end; i++) levels[bytes[i] >> 4] = bytes[i] & 15; break;
                    case 4:
                        while (r.At < end)
                        {
                            int pattern = r.Next(end);
                            soft[pattern] = ReadDrums(r, end, song.PatternSteps);
                        }
                        break;
                    case 5: if (bytes[start] >= 1 && bytes[start] < song.BarSteps) song.PickupSteps = bytes[start]; break;
                    case 6: for (var i = start; i + 1 < end; i += 2) groupMasks.Add(bytes[i] | (bytes[i + 1] << 8)); break;
                    case 7: song.Message = SeqText.CleanMessage(bytes[start..end]); break;
                    case 8:
                        if (bytes[start] > 0)
                        {
                            song.SwingAmount = Math.Min((int)bytes[start], SeqSong.MaxSwing);
                            if (length >= 2 && bytes[start + 1] == 1) song.SwingSixteenths = true;
                        }
                        break;
                    case 9: if (length >= 2) glide |= bytes[start] | (bytes[start + 1] << 8); break;
                    case 10: for (var i = start; i + 1 < end; i += 2) fast.Add((bytes[i], bytes[i + 1])); break;
                }
            r.At = end;
        }

        foreach (var (part, level) in levels)
        {
            if (level >= SeqSong.FullLevel) continue;
            if (part == 15) song.Drums.Level = level;
            else if (part < song.Voices.Count) song.Voices[part].Level = level;
        }
        var inGroup = new HashSet<int>();
        var groups = new List<int[]>();
        foreach (var mask in groupMasks)
        {
            var members = Enumerable.Range(0, SeqSong.MaxVoices)
                .Where(k => (mask & (1 << k)) != 0 && k < song.Voices.Count && song.Voices[k].Notes.Count > 0 && !inGroup.Contains(k)).ToArray();
            if (members.Length < 2) continue;
            inGroup.UnionWith(members);
            groups.Add(members);
        }
        song.VoiceGroups = groups;
        for (var k = 0; k < song.Voices.Count; k++)
            if ((glide & (1 << k)) != 0 && song.Voices[k].Notes.Count > 0) song.Voices[k].Glide = true;
        foreach (var (voice, ms) in fast)
            if (groups.FirstOrDefault(g => g.Contains(voice)) is { } group && song.Voices[group[0]].FastArpMs is null)
                song.Voices[group[0]].FastArpMs = ms == 0 ? 20 : Math.Max(10, ms);
        song.Drums.SoftPatterns = song.Drums.Patterns.Select((p, i) => soft.TryGetValue(i, out var s)
            ? new SeqDrumPattern { Hits = s.Hits.Select((h, sound) => h.Where(p.Hits[sound].Contains).ToArray()).ToArray() }
            : new SeqDrumPattern()).ToList();
    }

    private static void ReadArrangement(Reader r, int end, SeqSong song)
    {
        int extra = r.Next(end);
        if (extra > SeqSong.MaxPatterns - 1) throw new SeqException();
        var patterns = new List<SeqDrumPattern> { song.Drums.Patterns[0] };
        for (var i = 0; i < extra; i++) patterns.Add(ReadDrums(r, end, song.PatternSteps));
        var order = new List<int>();
        while (r.At < end)
        {
            int run = r.Next(end);
            var pattern = run >> 5;
            order.AddRange(Enumerable.Repeat(pattern <= extra ? pattern : 0, (run & 31) + 1));
        }
        song.Drums.Patterns = patterns;
        song.Drums.Order = order;
    }

    /// <summary>The tune's title, read without unpacking its notes.</summary>
    internal static string? Title(byte[] payload)
    {
        try
        {
            var (song, parts, start) = ParseHeader(payload);
            if ((parts & 0x10) == 0) return null;
            var r = new Reader(payload, 0) { At = start };
            for (var v = 0; v < 2; v++)
            {
                if ((parts & (1 << v)) == 0) continue;
                r.At += 2;
                var count = r.VarInt(payload.Length);
                r.At += count;
            }
            if ((parts & 4) != 0)
            {
                var sounds = BitOperations.PopCount(r.Next(payload.Length));
                r.At += sounds * ((song.PatternSteps + 7) / 8);
            }
            while (r.At + 2 <= payload.Length)
            {
                int type = r.Next(payload.Length), length = r.VarInt(payload.Length);
                if (r.At + length > payload.Length) return null;
                if (type == 7 && length > 0) return SeqText.CleanMessage(payload[r.At..(r.At + length)]);
                r.At += length;
            }
            return null;
        }
        catch (SeqException) { return null; }
    }
}
