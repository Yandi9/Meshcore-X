using System.Text.Json;
using System.Text.Json.Nodes;
using MC1.Core.Mcoimg;
using Xunit;

namespace MC1.Core.Tests;

/// <summary>MCOimg pictures, checked against the reference data of the format's own decoder (via MeshCore One).</summary>
public class McoimgTests
{
    private static readonly string[] Profiles =
    [
        "mono", "master4", "master8", "master16", "master32", "master64", "grayscale16", "grayscale32", "grayscale8",
        "dynamicGlobal8", "dynamicGlobal16", "dynamicGlobal32", "dynamicGlobal64", "dynamicGlobal128", "dynamicGlobal256", "dynamicGlobal512",
    ];

    internal static JsonNode Fixture(string name) => JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)))!;

    private static IEnumerable<(string Name, byte[] Body, string Text, McoRaster Image)> V3Fixtures()
    {
        foreach (var f in Fixture("mcoimg-v3.json")["fixtures"]!.AsArray())
            yield return ((string)f!["name"]!, Convert.FromBase64String((string)f["bodyBase64"]!), (string)f["text"]!,
                new McoRaster((int)f["width"]!, (int)f["height"]!, Array.IndexOf(Profiles, (string)f["paletteProfile"]!),
                    f["pixels"]!.AsArray().Select(p => (int)p!).ToArray(), (int?)f["transparentColor"]));
    }

    [Fact]
    public void V3_DecodesEveryReferencePicture()
    {
        var all = V3Fixtures().ToList();
        Assert.Equal(39, all.Count);
        foreach (var (name, body, text, image) in all)
        {
            Assert.True(McoV3.DecodeBody(body) == image, name);
            Assert.True(McoV3.DecodeBodyWithoutNonce(body[1..]) == image, name);
            Assert.Equal([0x13, .. body], Base91.Decode(text[4..])!);
            Assert.Equal(image, Assert.IsType<McoImageContent.Raster>(McoCodec.Content(text)).Image);
        }
    }

    [Fact]
    public void V3_CutOffOrExtendedDataNeverShowsAPartialPicture()
    {
        foreach (var (_, body, _, _) in V3Fixtures())
        {
            for (var n = 0; n < body.Length; n++) Assert.Throws<McoImageException>(() => McoV3.DecodeBody(body[..n]));
            Assert.Throws<McoImageException>(() => McoV3.DecodeBody([.. body, 0]));
        }
    }

    [Fact]
    public void V3_RandomDamageThrowsOnlyFormatErrors()
    {
        var random = new Random(7);
        foreach (var (_, body, _, _) in V3Fixtures())
            for (var i = 0; i < 300; i++)
            {
                var b = (byte[])body.Clone();
                b[random.Next(b.Length)] ^= (byte)(1 << random.Next(8));
                try { McoV3.DecodeBody(b); } catch (McoImageException) { }
                try { McoV4.DecodeBody(b); } catch (McoImageException) { }
            }
    }

    [Fact]
    public void V3_EncodingKeepsThePixelsInEveryPalette()
    {
        for (var profile = 0; profile < McoPalette.ProfileCount; profile++)
        {
            var refs = McoPalette.ProfileReferences(profile);
            var image = new McoRaster(16, 16, profile, Enumerable.Range(0, 256).Select(i => refs[(i % 16 + i / 16) % refs.Length]).ToArray(), refs[0]);
            foreach (var nonce in new byte[] { 0, 255 })
            {
                var body = McoV3.Encode(image, nonce);
                Assert.Equal(nonce, body[0]);
                Assert.Equal(image, McoV3.DecodeBody(body));
                // The same picture inside a version 4 drawing (how channels send it).
                var figure = Assert.Single(McoV4.DecodeBody(McoV4.WrapV3Body(body)).Figures);
                Assert.Equal(image, Assert.IsType<McoFigure.Pixels>(figure).Image);
            }
        }
    }

    [Fact]
    public void V3_EncodingOddSizesAndSolidPicturesRoundTrips()
    {
        var random = new Random(3);
        foreach (var (w, h) in new[] { (1, 1), (5, 31), (33, 7), (64, 64), (65, 2), (100, 100) })
        {
            var solid = new McoRaster(w, h, 5, Enumerable.Repeat(40, w * h).ToArray());
            Assert.Equal(solid, McoV3.DecodeBody(McoV3.Encode(solid, 1)));
            var noisy = new McoRaster(w, h, 5, Enumerable.Range(0, w * h).Select(_ => random.Next(3) == 0 ? random.Next(64) : 0).ToArray());
            Assert.Equal(noisy, McoV3.DecodeBody(McoV3.Encode(noisy, 1)));
        }
    }

    [Fact]
    public void V4_DecodesEveryReferenceDrawing()
    {
        var all = Fixture("mcoimg-v4.json")["fixtures"]!.AsArray();
        Assert.True(all.Count > 50);
        foreach (var f in all)
        {
            var body = Convert.FromBase64String((string)f!["bodyBase64"]!);
            if ((string?)f["error"] is { } error)
            {
                var ex = Assert.Throws<McoImageException>(() => McoV4.DecodeBody(body));
                Assert.Equal(error == "unsupported", ex.IsUnsupported);
                continue;
            }
            var actual = Dump(McoV4.DecodeBody(body));
            Assert.True(JsonNode.DeepEquals(f["document"], JsonNode.Parse(actual.ToJsonString())), $"{f["bodyBase64"]}: {actual.ToJsonString()}");
        }
    }

    [Fact]
    public void V4_BoundsRepeatsAndNesting()
    {
        Assert.Empty(McoV4.DecodeBody([0, 0, 0, 0]).Figures);
        Assert.True(Assert.Throws<McoImageException>(() => McoV4.DecodeBody([0, 2, 0])).IsUnsupported);
        Assert.False(Assert.Throws<McoImageException>(() => McoV4.DecodeBody([0])).IsUnsupported);
        Assert.Equal(4096, McoV4.DecodeBody(RepeatedDots(4095)).Figures.Count);
        Assert.True(Assert.Throws<McoImageException>(() => McoV4.DecodeBody(RepeatedDots(1 << 30))).IsUnsupported);
        Assert.Single(McoV4.DecodeBody(NestedGroups(64)).Figures);
        Assert.True(Assert.Throws<McoImageException>(() => McoV4.DecodeBody(NestedGroups(65))).IsUnsupported);
    }

    [Fact]
    public void Text_DecodesEveryReferenceText()
    {
        var all = Fixture("mcotext.json")["fixtures"]!.AsArray();
        Assert.Equal(17, all.Count);
        foreach (var f in all)
            Assert.Equal((string)f!["text"]!, McoText.Decode(Convert.FromBase64String((string)f["dataBase64"]!), (int)f["bitLength"]!));
    }

    [Fact]
    public void Codec_RecognisesImageTextOnly()
    {
        Assert.Null(McoCodec.Content("im here: ok"));
        Assert.Null(McoCodec.Content("im4:"));
        Assert.Null(McoCodec.Content("im4:not encoded text"));
        Assert.IsType<McoImageContent.Unsupported>(McoCodec.Content("im9:abcd"));
        Assert.IsType<McoImageContent.Damaged>(McoCodec.Content("im4:A"));
    }

    [Fact]
    public void Drawing_FitsAMessageAndSurvivesANewNonce()
    {
        var pixels = new int[256];
        for (var i = 0; i < 16; i++) pixels[i * 17] = 3;
        var image = new McoRaster(16, 16, 2, pixels);
        var direct = McoCodec.EncodeDrawing(image, asChannelData: false);
        var channel = McoCodec.EncodeDrawing(image, asChannelData: true);
        Assert.StartsWith("im3:", direct);
        Assert.StartsWith("im4:", channel);
        Assert.True(direct.Length <= 150);
        var again = McoCodec.RefreshNonce(channel);
        Assert.NotEqual(channel, again);
        Assert.Equal(channel.Length, again.Length, 2.0);
        var document = Assert.IsType<McoImageContent.Document>(McoCodec.Content(again)).Value;
        Assert.Equal(image, Assert.IsType<McoFigure.Pixels>(document.Figures[0]).Image);
    }

    private static JsonObject Dump(McoDocument d) => new()
    {
        ["width"] = d.Width, ["height"] = d.Height, ["profile"] = d.Profile, ["backgroundColor"] = d.BackgroundColor,
        ["figures"] = new JsonArray(d.Figures.Select(f => (JsonNode)Dump(f, d.Width)).ToArray()),
        ["targetName"] = d.TargetName, ["replyTimestamp"] = d.ReplyTimestamp,
    };

    private static JsonArray P(McoPoint p) => [p.X, p.Y];

    private static JsonObject Dump(McoFigure f, int canvas)
    {
        var o = new JsonObject { ["style"] = new JsonObject { ["fillColor"] = f.Style.FillColor, ["strokeColor"] = f.Style.StrokeColor, ["strokeWidth"] = f.Style.StrokeWidth } };
        void Add(string kind, params (string, JsonNode?)[] values)
        {
            o["kind"] = kind;
            foreach (var (k, v) in values) o[k] = v;
        }
        switch (f)
        {
            case McoFigure.Dot x: Add("dot", ("point", P(x.Point))); break;
            case McoFigure.Line x: Add("line", ("start", P(x.Start)), ("end", P(x.End))); break;
            case McoFigure.Rectangle x: Add("rectangle", ("first", P(x.First)), ("second", P(x.Second)), ("third", P(x.Third))); break;
            case McoFigure.Ellipse x: Add("ellipse", ("first", P(x.First)), ("second", P(x.Second)), ("third", P(x.Third))); break;
            case McoFigure.Path x: Add("path", ("points", new JsonArray(x.Points.Select(p => (JsonNode)P(p)).ToArray())), ("closed", x.Closed)); break;
            case McoFigure.Wave x: Add("wave", ("start", P(x.Start)), ("end", P(x.End)), ("depth", x.Depth), ("closed", x.Closed)); break;
            case McoFigure.Text x:
                Add("text", ("origin", P(x.Origin)), ("width", x.Width ?? Math.Max(1, Math.Min(canvas, canvas - x.Origin.X))),
                    ("alignment", x.Alignment), ("fontSize", x.FontSize), ("text", x.Value));
                break;
            case McoFigure.Group x: Add("group", ("figures", new JsonArray(x.Figures.Select(c => (JsonNode)Dump(c, canvas)).ToArray()))); break;
            case McoFigure.Pixels x:
                Add("raster", ("origin", P(x.Origin)), ("width", x.Image.Width), ("height", x.Image.Height), ("profile", x.Image.Profile),
                    ("pixels", new JsonArray(x.Image.Pixels.Select(p => (JsonNode)p!).ToArray())), ("transparentColor", x.Image.TransparentColor));
                break;
        }
        return o;
    }

    private static McoBitWriter Start()
    {
        var w = new McoBitWriter();
        w.Write(0, 8);
        w.Write(0, 15);
        return w;
    }

    private static void Dot(McoBitWriter w) { w.Write(4, 4); w.Write(1, 2); w.Write(1, 2); }

    private static byte[] RepeatedDots(int count)
    {
        var w = Start();
        Dot(w);
        w.Write(15, 4); w.Write(12, 4); w.Write(1, 1); w.Write(1, 1); w.Write(0, 2); w.Write(0, 3); w.Write(0, 3);
        w.Compact(count - 2);
        w.Write(0, 1);
        w.Write(0, 4);
        return w.ToArray();
    }

    private static byte[] NestedGroups(int depth)
    {
        var w = Start();
        for (var i = 0; i < depth; i++) { w.Write(15, 4); w.Write(13, 4); w.Compact(0); }
        Dot(w);
        w.Write(0, 4);
        return w.ToArray();
    }
}
