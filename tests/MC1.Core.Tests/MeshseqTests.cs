using System.Text;
using System.Text.Json.Nodes;
using MC1.Core.Mcoimg;
using MC1.Core.Meshseq;
using Xunit;

namespace MC1.Core.Tests;

/// <summary>meshseq tunes: the format's 55 official test vectors, and sound compared with measurements of the format's own web player.</summary>
public class MeshseqTests
{
    private const string Ringtone = "sq1:#fKAyc7W0pXd1Em&+\"uJPY\"";
    private static readonly string[] Kit = ["kick", "snare", "closed hat", "open hat", "clap", "low block", "high block", "crash"];

    private static void Same(JsonNode? expected, JsonNode? actual, string what)
    {
        actual = actual is null ? null : JsonNode.Parse(actual.ToJsonString());
        Assert.True(JsonNode.DeepEquals(expected, actual), $"{what}: expected {expected?.ToJsonString() ?? "null"}, got {actual?.ToJsonString() ?? "null"}");
    }

    private static JsonArray A(IEnumerable<int> v) => new(v.Select(x => (JsonNode)x!).ToArray());
    private static JsonArray A(IEnumerable<JsonNode> v) => new(v.ToArray());

    [Fact]
    public void DecodesTheOfficialVectors()
    {
        var vectors = McoimgTests.Fixture("meshseq-test-vectors.json")["vectors"]!.AsArray();
        Assert.Equal(55, vectors.Count);
        foreach (var v in vectors)
        {
            var name = (string)v!["name"]!;
            var expect = v["expect"]!;
            var failing = expect["error"] is not null;
            byte[]? payload;
            if ((string?)v["text"] is { } text)
            {
                var body = SeqText.Clean(text)[4..];
                payload = Base91.Decode(body);
                if (failing && (payload is null || Base91.Encode(payload) != body)) continue;
            }
            else payload = Convert.FromHexString(((string)v["hex"]!).Replace(" ", ""));
            if (failing) { Assert.Throws<SeqException>(() => SeqDecoder.Decode(payload!)); continue; }
            Check(SeqDecoder.Decode(payload!), expect, name);
            if ((string?)v["text"] is not null) Assert.Equal((string?)expect["message"], SeqDecoder.Title(payload!));
        }
    }

    private static void Check(SeqSong s, JsonNode e, string name)
    {
        Assert.Equal((int)e["grid"]!, s.StepsPerQuarter);
        Assert.Equal((int)e["bpm"]!, s.Bpm);
        Assert.Equal((int)e["bar_steps"]!, s.BarSteps);
        Assert.True((int)e["length_steps"]! == s.TotalSteps, name);
        Assert.Equal((bool?)e["loop"] ?? false, s.HasLoopFlag);
        Assert.Equal((int?)e["pickup"], s.LeadSteps > 0 ? s.PickupSteps : null);
        Assert.Equal((string?)e["message"], s.Message);
        Assert.Equal((int?)e["swing"], s.SwingAmount > 0 ? s.SwingAmount : null);
        Assert.Equal((bool?)e["swing16"] ?? false, s.SwingSixteenths);
        Same(e["groups"], s.VoiceGroups.Count == 0 ? null : A(s.VoiceGroups.Select(g => (JsonNode)A(g.Select(i => i + 1)))), name);
        var arps = s.VoiceGroups.Where(g => s.Voices[g[0]].FastArpMs is not null).Select(g => (JsonNode)new JsonObject
        {
            ["group"] = g[0] + 1, ["ms"] = s.Voices[g[0]].FastArpMs,
            ["held"] = A(SeqSong.HeldSegments(s.NotesOf(g)).Select(h => (JsonNode)new JsonArray(h.Start, h.Length, A(h.Pitches)))),
        }).ToList();
        Same(e["fast_arp"], arps.Count == 0 ? null : A(arps), name);

        var active = s.Voices.Select((v, i) => (v, i)).Where(x => x.v.Notes.Count > 0 || x.v.EndStep > 0).ToList();
        var voices = e["voices"]?.AsArray() ?? [];
        Assert.Equal(voices.Count, active.Count);
        foreach (var ((v, i), x) in active.Zip(voices))
        {
            Assert.Equal((int)x!["voice"]!, i + 1);
            Assert.Equal((int)x["instrument"]!, v.Instrument);
            Assert.Equal((int)x["lowest"]!, v.LowestNote);
            Assert.Equal((int?)x["level"], v.Level);
            Assert.Equal((int?)x["ends_at"] ?? 0, v.EndStep);
            Same(x["notes"], A(v.Notes.OrderBy(n => n.Start).ThenBy(n => n.Length).ThenBy(n => n.Pitch).Select(n => (JsonNode)A([n.Start, n.Length, n.Pitch]))), name);
            if (x["swung_starts"] is JsonArray swung)
                foreach (var (n, at) in v.Notes.Zip(swung)) Assert.Equal((double)at!, s.SwungStep(n.Start), 1e-9);
            if (x["glides_from"] is { } glides)
            {
                Same(glides, new JsonArray(s.GlidesFrom(i).Select(g => (JsonNode?)g).ToArray()), name);
                Assert.Equal((bool?)x["glide"] ?? false, v.Glide);
            }
        }

        var hits = s.DrumHits(0, s.TotalSteps).OrderBy(h => h.Step).ThenBy(h => h.Sound).ToList();
        if (e["drums"] is not { } d) { Assert.Empty(hits); return; }
        Assert.Equal((int)d["bars"]!, s.Drums.Bars);
        Assert.Equal((int)d["pattern_steps"]!, s.PatternSteps);
        Assert.Equal((int?)d["level"], s.Drums.Level);
        Same(d["hits"], A(hits.Select(h => (JsonNode)A([h.Step, h.Sound, h.IsSoft ? 1 : 0]))), name);
        var order = s.Drums.Order.Count == 0 ? [0] : s.Drums.Order;
        var used = new List<int> { 0 };
        used.AddRange(order.Where(o => o > 0 && o < s.Drums.Patterns.Count).Distinct().Order());
        Assert.Equal((string)d["order"]!, string.Concat(order.Select(o => (char)('A' + Math.Max(0, used.IndexOf(o))))));
        JsonNode Map(SeqDrumPattern p)
        {
            var o = new JsonObject();
            for (var k = 0; k < Kit.Length; k++) if (p.Hits[k].Length > 0) o[Kit[k]] = A(p.Hits[k].Where(h => h < s.PatternSteps));
            return o;
        }
        Same(d["patterns"], A(used.Select(u => Map(s.Drums.Patterns[u]))), name);
        Same(d["soft"], A(used.Select(u => Map(s.Drums.SoftPatterns[u]))), name);
    }

    [Fact]
    public void OnlyRealTunesAreRecognised()
    {
        Assert.True(SeqCodec.IsTune(Ringtone));
        Assert.True(SeqCodec.IsTune("\uFEFF\u2060" + Ringtone + "\u200C"));
        foreach (var t in new[] { "sq1: check this out!", "sq1:hello", "sq1:invalid!", "sq1:invalid\\", "sq1:", "sq1:.", "sq1:\u200B", Ringtone + ".", "x" + Ringtone, "", "hi" })
            Assert.False(SeqCodec.IsTune(t), t);
        // A newer revision, and a tune with nothing in it, stay text.
        Assert.False(SeqCodec.IsTune("sq1:" + Base91.Encode([0x54, 0x50, 1, 60, 4, 1, 8])));
        Assert.True(Assert.Throws<SeqException>(() => SeqCodec.DecodeSong("sq1:" + Base91.Encode([0x54, 0x50, 1, 60, 4, 1, 8]))).IsUnsupported);
        Assert.False(SeqCodec.IsTune("sq1:" + Base91.Encode([0x44, 0x50, 0x80])));
    }

    [Fact]
    public void FindsTunesBetweenWords()
    {
        var one = SeqCodec.ParseMessage(Ringtone + ".")!;
        Assert.True(one.IsOnlyTunes);
        Assert.Equal(Ringtone, one.Matches[0].CanonicalText);
        var mixed = SeqCodec.ParseMessage($"check {Ringtone}! nice")!;
        Assert.Equal("check ! nice", mixed.Prose);
        var two = SeqCodec.ParseMessage($"{Ringtone}\u00A0and\n{Ringtone}")!;
        Assert.Equal(2, two.Matches.Count);
        Assert.Equal("and", two.Prose);
        Assert.Null(SeqCodec.ParseMessage("foo sq1:hello"));
        Assert.Equal("listen ♪ Tune", SeqCodec.DisplayText("listen " + Ringtone, "Tune"));
        var raw = SeqCodec.RawPayload(Ringtone)!;
        raw[2] |= 0x10;
        var titled = "sq1:" + Base91.Encode([.. raw, 7, 8, .. "Traveler"u8]);
        Assert.Equal("♪ Traveler", SeqCodec.DisplayText(titled, "Tune"));
        Assert.Equal("Traveler", SeqCodec.ParseMessage(titled)!.Matches[0].Summary().Message);
    }

    [Fact]
    public void HugeRepeatsStayText()
    {
        // 9 voices that each unpack to over 10,000 notes.
        byte[] events = [8, .. Enumerable.Repeat(new byte[] { 0xF7, 0xFE, 0 }, 20).SelectMany(x => x)];
        byte[] voice = [60, 81, (byte)events.Length, .. events];
        byte[] ext = [0xFF, .. Enumerable.Repeat(voice, 8).SelectMany(x => x)];
        byte[] bomb = [0x44, 0x50, 0x11, .. voice, 2, (byte)(0x80 | (ext.Length & 0x7F)), (byte)(ext.Length >> 7), .. ext];
        Assert.Null(SeqCodec.DecodeForChat(bomb));
    }

    [Fact]
    public void NamesAndTitlesAreCleaned()
    {
        Assert.Equal("\"sq1:...#fKAyc\"\"", SeqText.Clean(" \u201Csq1:\u2026#fKA\u00A0\u200B\n\uFEFFyc\u02BA\u201D "));
        Assert.Null(SeqText.CleanMessage(Encoding.UTF8.GetBytes("\uFEFF\u00A0\u3000")));
        Assert.Equal(new string('A', 39), SeqText.CleanMessage(Encoding.UTF8.GetBytes(new string('A', 39) + "\u00A0BCDE")));
        var name = SeqText.CleanName("  \u202EAlice   " + new string('B', 40));
        Assert.Equal(32, name.Length);
        Assert.StartsWith("Alice B", name);
    }

    [Fact]
    public void SummaryDescribesTheTune()
    {
        var s = SeqCodec.ParseMessage("sq1:*t8\"zcpZQh1X81[S.J_o,xURd)c@c#YqemzKyC;ClB;7?B")!.Matches[0].Summary();
        Assert.Equal((120, "4/4", 2, true), (s.Bpm, s.Meter, s.VoiceCount, s.HasDrums));
        Assert.Equal("0:08", s.DurationText);
        Assert.Equal(48, s.Waveform.Length);
        Assert.Equal(1f, s.Waveform.Max());
        Assert.True(s.Waveform.Min() < 0.4f);
        // A low sine is much quieter to the ear than a higher one, and than a bass with overtones.
        var bars = SeqWaveformBars.Summarize(SeqDecoder.Decode([0x44, 0x50, 3, 36, 8, 3, 0x0F, 7, 0xEF, 36, 0, 3, 7, 0x0F, 7]), 0, "").Waveform;
        Assert.True(bars[32] > bars[16] && bars[16] > bars[0] && bars[0] < bars[32] * 0.35);
        var drums = SeqWaveformBars.Summarize(SeqDecoder.Decode([0x44, 0x50, 4, 3, 1, 0, 0, 1]), 0, "").Waveform;
        Assert.True(drums[24] > drums[0]);
    }

    [Fact]
    public void LoopsContinueWithoutAGapAndStopOnTime()
    {
        var plan = new SeqPlan(SeqCodec.DecodeSong(Ringtone));
        Assert.Equal(3.1304347826, plan.PassSeconds, 1e-6);
        var loop = new SeqStream(plan, loop: true, maxSeconds: 10);
        var once = new SeqStream(plan);
        long Drain(SeqStream s) { var b = new float[4410]; long n = 0; int k; while ((k = s.Render(b)) > 0) n += k; return n; }
        Assert.Equal(441000, Drain(loop));
        Assert.InRange(Drain(once) / 44100.0, plan.PassSeconds, plan.PassSeconds + 2);
    }

    // MARK: Sound, compared with the reference player

    private static readonly JsonNode Reference = McoimgTests.Fixture("meshseq-synth-reference.json");

    private static float[] Render(SeqSong song, double rate, double seconds)
    {
        var stream = new SeqStream(new SeqPlan(song), rate, softClip: false);
        var o = new float[(int)Math.Ceiling(seconds * rate)];
        var buffer = new float[8192];
        int at = 0, n;
        while (at < o.Length && (n = stream.Render(buffer)) > 0)
        {
            n = Math.Min(n, o.Length - at);
            Array.Copy(buffer, 0, o, at, n);
            at += n;
        }
        return o;
    }

    private static double Db(double a) => 20 * Math.Log10(Math.Max(a, 1e-12));
    private static double Rms(ReadOnlySpan<float> s) { var t = 0.0; foreach (var v in s) t += (double)v * v; return Math.Sqrt(t / s.Length); }

    private static double[] Bands(float[] s)
    {
        const int size = 4096;
        double[] edges = [500, 2000, 6000];
        var re = new double[size];
        var im = new double[size];
        for (var i = 0; i < size; i++) re[i] = s[882 + i] * 0.5 * (1 - Math.Cos(2 * Math.PI * i / (size - 1)));
        for (int i = 1, j = 0; i < size; i++)
        {
            var bit = size >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (re[i], re[j]) = (re[j], re[i]);
        }
        for (var n = 2; n <= size; n <<= 1)
            for (var k = 0; k < n / 2; k++)
            {
                double c = Math.Cos(-2 * Math.PI * k / n), d = Math.Sin(-2 * Math.PI * k / n);
                for (var i = k; i < size; i += n)
                {
                    var o = i + n / 2;
                    double a = re[o] * c - im[o] * d, b = re[o] * d + im[o] * c;
                    (re[o], im[o]) = (re[i] - a, im[i] - b);
                    re[i] += a;
                    im[i] += b;
                }
            }
        var e = new double[4];
        for (var b = 1; b < size / 2; b++) e[edges.Count(x => b * 44100.0 / size >= x)] += re[b] * re[b] + im[b] * im[b];
        return e.Select(x => x / e.Sum()).ToArray();
    }

    private static void Compare(List<string> misses, string label, float[] s, JsonNode r, (double Rms, double Peak, double Band) limit)
    {
        void Within(string what, double actual, double expected, double max)
        {
            if (Math.Abs(actual - expected) > max) misses.Add($"{label} {what}: {actual:0.###} instead of {expected:0.###}");
        }
        Within("level", Db(Rms(s)), (double)r["rmsDB"]!, limit.Rms);
        Within("peak", Db(s.Max(Math.Abs)), (double)r["peakDB"]!, limit.Peak);
        foreach (var (a, b) in Bands(s).Zip(r["bands"]!.AsArray())) Within("band", a, (double)b!, limit.Band);
    }

    [Fact]
    public void InstrumentsAndDrumsSoundLikeTheReferencePlayer()
    {
        var misses = new List<string>();
        foreach (var r in Reference["instruments"]!.AsArray())
        {
            var i = (int)r!["index"]!;
            var song = new SeqSong { StepsPerQuarter = 4, Bpm = 120, Voices = [new SeqVoice(60, i) { Notes = [new SeqNote(0, 4, 60)] }], Drums = new SeqDrums { Bars = 1 } };
            var recipe = SeqInstruments.Recipe(i);
            Assert.Equal((bool)r["noise"]!, recipe.IsPitchedNoise);
            Compare(misses, $"instrument {i}", Render(song, 44100, 1.5), r,
                recipe.IsPitchedNoise ? (4, 6, 0.15) : recipe.Waveform is SeqWaveform.Sawtooth or SeqWaveform.Square ? (2, 2.5, 0.08) : (1.5, 2.5, 0.08));
        }
        foreach (var r in Reference["drums"]!.AsArray())
        {
            var i = (int)r!["index"]!;
            var hits = Enumerable.Range(0, 8).Select(k => k == i ? new[] { 0 } : []).ToArray();
            var song = new SeqSong { StepsPerQuarter = 4, Bpm = 120, Drums = new SeqDrums { Bars = 1, Patterns = [new SeqDrumPattern { Hits = hits }] } };
            Compare(misses, $"drum {i}", Render(song, 44100, 1.5), r, i is 0 or 5 or 6 ? (1.5, 2.5, 0.08) : (4, 6, 0.15));
        }
        Assert.True(misses.Count == 0, string.Join("\n", misses));
    }

    [Fact]
    public void SongsSoundLikeTheReferencePlayer()
    {
        var misses = new List<string>();
        foreach (var r in Reference["songs"]!.AsArray())
        {
            var name = (string)r!["name"]!;
            var song = SeqCodec.DecodeSong((string)r["text"]!);
            var plan = new SeqPlan(song);
            Assert.Equal((double)r["passSeconds"]!, plan.PassSeconds, 0.001);
            if (Math.Abs(Db(plan.HeadroomGain() / (double)r["headroom"]!)) > 3) misses.Add($"{name} headroom {plan.HeadroomGain()} instead of {r["headroom"]}");
            var s = Render(song, 16000, 4);
            Assert.Equal((double)r["onsetSeconds"]!, Array.FindIndex(s, v => Math.Abs(v) >= 0.001) / 16000.0, 0.02);
            var windows = r["windowRMSDB"]!.AsArray();
            for (var i = 0; i < windows.Count; i++)
            {
                double a = Db(Rms(s.AsSpan(i * 1600, 1600))), b = (double)windows[i]!;
                if (a < -55 && b < -55) continue;
                if (Math.Abs(a - b) > (Math.Min(a, b) < -40 ? 8 : 3.5)) misses.Add($"{name} at {i / 10.0} s: {a:0.0} dB instead of {b:0.0} dB");
            }
        }
        Assert.True(misses.Count == 0, string.Join("\n", misses));
    }
}
