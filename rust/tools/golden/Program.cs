// Reference results of the C# app for the Rust tests:
//   dotnet run --project rust/tools/golden > rust/crates/meshcore/tests/golden.json
//   dotnet run --project rust/tools/golden reactions > rust/crates/core/tests/reactions.json
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MC1.Core.Utilities;
using MeshCore;
using Org.BouncyCastle.Math.EC.Rfc8032;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var rng = new Random(20261223);
byte[] Rand(int n) { var b = new byte[n]; rng.NextBytes(b); return b; }
string H(byte[]? b) => b is null ? "-" : Convert.ToHexString(b).ToLowerInvariant();
string N(double? v) => v is { } d ? Math.Round(d * 1_000_000).ToString("0") : "-";
string T(string s) => H(Encoding.UTF8.GetBytes(s));
string J(params object?[] p) => string.Join("|", p.Select(x => x switch { null => "-", bool b => b ? "1" : "0", byte[] b => H(b), double d => N(d), DateTimeOffset t => t.ToUnixTimeSeconds().ToString(), Enum e => Convert.ToInt64(e).ToString(), _ => Convert.ToString(x, CultureInfo.InvariantCulture) }));
string Contact(MeshContact c) => J(c.PublicKey, c.TypeRawValue, c.Flags, c.OutPathLength, c.OutPath, T(c.AdvertisedName), c.LastAdvertisement, c.Latitude, c.Longitude, c.LastModified);
string Status(StatusResponse s) => J(s.Battery, s.TxQueueLength, s.NoiseFloor, s.LastRssi, s.PacketsReceived, s.PacketsSent, s.Airtime, s.Uptime, s.SentFlood, s.SentDirect, s.ReceivedFlood, s.ReceivedDirect, s.FullEvents, s.LastSnr, s.DirectDuplicates, s.FloodDuplicates,
    s.Layout == StatusLayout.Repeater ? J("r", s.RxAirtime, s.ReceiveErrors) : J("room", s.RoomServerPostedCount, s.RoomServerPostPushCount));
string Lpp(byte[] d) => string.Join(";", LppDecoder.Decode(d).Select(p => J(p.Channel, p.Type, p.Type.DisplayName(), p.Type.Unit(), p.Value switch
{
    LppValue.Digital v => J("on", v.Value), LppValue.Integer v => J("whole", v.Value), LppValue.Float v => J("number", v.Value), LppValue.Vector3 v => J("vector", v.X, v.Y, v.Z),
    LppValue.Gps v => J("gps", v.Latitude, v.Longitude, v.Altitude), LppValue.Rgb v => J("colour", v.R, v.G, v.B), LppValue.Timestamp v => J("time", v.Value), _ => "?",
})));
string Canon(MeshEvent e) => e switch
{
    MeshEvent.Ok v => J("ok", v.Value), MeshEvent.Error v => J("error", v.Code),
    MeshEvent.SelfInfoEvent { Info: var s } => J("self", s.AdvertisementType, s.TxPower, s.MaxTxPower, s.PublicKey, s.Latitude, s.Longitude, s.MultiAcks, s.AdvertisementLocationPolicy, s.TelemetryModeEnvironment, s.TelemetryModeLocation, s.TelemetryModeBase, s.ManualAddContacts, s.RadioFrequency, s.RadioBandwidth, s.RadioSpreadingFactor, s.RadioCodingRate, T(s.Name)),
    MeshEvent.DeviceInfo { Info: var d } => J("device", d.FirmwareVersion, d.MaxContacts, d.MaxChannels, d.BlePin, T(d.FirmwareBuild), T(d.Model), T(d.Version), d.ClientRepeat, d.PathHashMode),
    MeshEvent.Battery { Info: var b } => J("battery", b.Level, b.UsedStorageKB is { } u ? (uint)u : null, b.TotalStorageKB is { } t ? (uint)t : null),
    MeshEvent.CurrentTime v => J("time", v.Time),
    MeshEvent.CustomVars v => J("vars", string.Join(",", v.Vars.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => T(k.Key) + "=" + T(k.Value)))),
    MeshEvent.ChannelInfoEvent { Info: var c } => J("channel", c.Index, T(c.Name), c.Secret),
    MeshEvent.StatsCore { Stats: var s } => J("core", s.BatteryMV, s.UptimeSeconds, s.Errors, s.QueueLength),
    MeshEvent.StatsRadio { Stats: var s } => J("radio", s.NoiseFloor, s.LastRssi, s.LastSnr, s.TxAirtimeSeconds, s.RxAirtimeSeconds),
    MeshEvent.StatsPackets { Stats: var s } => J("packets", s.Received, s.Sent, s.FloodTx, s.DirectTx, s.FloodRx, s.DirectRx, s.ReceiveErrors),
    MeshEvent.AutoAddConfigEvent { Config: var c } => J("autoadd", c.Bitmask, c.MaxHops),
    MeshEvent.DefaultFloodScopeEvent { Scope: var s } => s is null ? "scope|-" : J("scope", T(s.Name), s.ScopeKey),
    MeshEvent.CliReply v => J("cli", T(v.Text)),
    MeshEvent.AllowedRepeatFreq v => J("repeat", string.Join(",", v.Ranges.Select(r => r.LowerKHz + "-" + r.UpperKHz))),
    MeshEvent.ContactsStart v => J("contacts", (uint)v.Count), MeshEvent.Contact v => "contact|" + Contact(v.Value), MeshEvent.NewContact v => "new|" + Contact(v.Value),
    MeshEvent.ContactsEnd v => J("end", v.LastModified),
    MeshEvent.ContactDeleted v => J("deleted", v.PublicKey), MeshEvent.ContactsFull => "full", MeshEvent.ContactUri v => J("uri", v.Uri),
    MeshEvent.MessageSent { Info: var s } => J("sent", s.IsFlood, s.ExpectedAck, s.SuggestedTimeoutMs),
    MeshEvent.ContactMessageReceived { Message: var m } => J("dm", m.SenderPublicKeyPrefix, m.PathLength, m.TextType, m.SenderTimestamp, m.Signature, T(m.Text), m.Snr),
    MeshEvent.ChannelMessageReceived { Message: var m } => J("cm", m.ChannelIndex, m.PathLength, m.TextType, m.SenderTimestamp, T(m.Text), m.Snr),
    MeshEvent.ChannelDataReceived { Datagram: var m } => J("cd", m.ChannelIndex, m.PathLength, m.DataType, m.Data, m.Snr),
    MeshEvent.NoMoreMessages => "nomore", MeshEvent.MessagesWaiting => "waiting", MeshEvent.Advertisement v => J("advert", v.PublicKey), MeshEvent.PathUpdate v => J("pathupdate", v.PublicKey),
    MeshEvent.Acknowledgement v => J("ack", v.Code, v.TripTime),
    MeshEvent.TraceData { Info: var t } => J("trace", t.Tag, t.AuthCode, t.Flags, t.PathLength, string.Join(",", t.Path.Select(n => H(n.HashBytes) + "@" + N(n.Snr)))),
    MeshEvent.PathResponse { Info: var p } => J("path", p.PublicKeyPrefix, p.OutPathLength, p.OutPath, p.InPathLength, p.InPath),
    MeshEvent.LoginSuccess { Info: var l } => J("login", l.Permissions, l.IsAdmin, l.PublicKeyPrefix, l.ServerTime, l.FirmwareLevel), MeshEvent.LoginFailed v => J("loginfailed", v.PublicKeyPrefix),
    MeshEvent.StatusResponseEvent { Response: var s } => J("status", s.PublicKeyPrefix, Status(s)),
    MeshEvent.TelemetryResponseEvent { Response: var t } => J("telemetry", t.PublicKeyPrefix, t.RawData), MeshEvent.BinaryResponse v => J("binary", v.Tag, v.Data),
    MeshEvent.SignStart v => J("signstart", (uint)v.MaxLength), MeshEvent.Signature v => J("signature", v.Data), MeshEvent.Disabled => "disabled",
    MeshEvent.RawData { Info: var r } => J("raw", r.Snr, r.Rssi, r.Payload), MeshEvent.LogData { Info: var r } => J("heardraw", r.Payload),
    MeshEvent.RxLogData { Info: var r } => J("heard", r.Snr, r.Rssi, r.RawPayload, r.RouteType, r.PayloadType, r.PayloadVersion, r.PayloadTypeBits, r.TransportCode, r.PathLength, r.PathNodes, r.PacketPayload, r.PacketHash, r.RecipientPubkeyPrefix, r.SenderPubkeyPrefix),
    MeshEvent.ControlData { Info: var c } => J("control", c.Snr, c.Rssi, c.PathLength, c.PayloadType, c.Payload),
    MeshEvent.DiscoverResponseEvent { Response: var d } => J("discovered", d.NodeType, d.SnrIn, d.Snr, d.Rssi, d.PathLength, d.Tag, d.PublicKey),
    MeshEvent.AdvertPathResponseEvent { Response: var a } => J("advertpath", a.RecvTimestamp, a.PathLength, a.Path),
    MeshEvent.TuningParamsResponseEvent { Response: var t } => J("tuning", t.RxDelayBase, t.AirtimeFactor), MeshEvent.PrivateKey v => J("privatekey", v.Key),
    MeshEvent.ParseFailure => "unreadable", _ => throw new InvalidOperationException(e.CaseName),
};

// Frames: every code (and unknown ones) at many lengths, random bytes and likely ones.
var frames = new List<string[]>();
var unreadable = 0;
void Frame(byte[] f)
{
    if (f.Length == 1 && f[0] == 4 || f is [4, _] or [4, _, _] or [4, _, _, _]) return;
    var result = Canon(PacketParser.Parse(f));
    if (result != "unreadable" || unreadable++ % 10 == 0) frames.Add([H(f), result]); // a tenth of the unreadable ones is enough
}
Frame([]);
foreach (var code in Enumerable.Range(0, 0xA0))
    foreach (var len in !Enum.IsDefined((ResponseCode)code) ? new[] { 0, 9 } : new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 20, 24, 28, 31, 32, 33, 47, 48, 49, 56, 57, 58, 62, 63, 64, 70, 79, 80, 81, 90, 146, 147, 148, 170 })
        for (var i = 0; i < (len > 8 ? 3 : 2); i++)
        {
            var b = Rand(len);
            if (i == 1) for (var k = 0; k < len; k++) b[k] = (byte)(b[k] < 90 ? 0 : b[k] < 200 ? 32 + b[k] % 95 : b[k]); // text, gaps
            if (i == 2) for (var k = 0; k < len; k++) b[k] = (byte)(b[k] % 7); // small numbers: short paths, known types
            Frame([(byte)code, .. b]);
        }
for (var i = 0; i < 400; i++) // what's heard over the air: every header, plausible paths
{
    var path = Rand(rng.Next(0, 9));
    Frame([0x88, .. Rand(2), (byte)i, .. (i & 3) is 0 or 3 ? Rand(4) : [], (byte)(rng.Next(3) * 64 + rng.Next(5)), .. path, .. Rand(rng.Next(0, 40))]);
}
foreach (var name in new[] { "Hilltop 📡 Repeater with a name that is too long", "José", "日本語のとても長いノードの名前です", "\u0001tab\t", "" })
    Frame([3, .. Rand(32), 2, 1, 0xFF, .. new byte[64], .. Encoding.UTF8.GetBytes(name).PaddedOrTruncated(32), .. Rand(16)]);
Frame([0x15, .. Encoding.UTF8.GetBytes("gps:1,gps.interval:900,empty:,:x,gps:0,a:b:c")]);

var bodies = new List<string[]>();
for (var i = 0; i < 120; i++)
{
    var d = Rand(new[] { 0, 3, 4, 20, 40, 47, 48, 51, 52, 55, 56, 60 }[i % 12]);
    bodies.Add(["status", H(d), Parsers.ParseStatusFromBinary(d, [], StatusLayout.Repeater) is { } s ? Status(s) : "-"]);
    bodies.Add(["room", H(d), Parsers.ParseStatusFromBinary(d, [], StatusLayout.RoomServer) is { } r ? Status(r) : "-"]);
    if (d.Length > 3) { d[0] = 5; d[1] = 0; d[2] = (byte)(i % 8); d[3] = 0; }
    var nb = Parsers.ParseNeighbours(d, [], [], 4);
    bodies.Add(["neighbours", H(d), nb.TotalCount + ";" + string.Join(";", nb.Neighbours.Select(x => J(x.PublicKeyPrefix, x.SecondsAgo, x.Snr)))]);
    var acl = (byte[])[.. Rand(7), .. new byte[7], .. Rand(rng.Next(20))];
    bodies.Add(["acl", H(acl), string.Join(";", Parsers.ParseAcl(acl).Select(x => J(x.KeyPrefix, x.Permissions)))]);
    var lpp = new List<byte>();
    var types = Enum.GetValues<LppSensorType>();
    for (var k = 0; k < 6; k++) { var t = types[rng.Next(types.Length)]; lpp.Add((byte)k); lpp.Add((byte)t); lpp.AddRange(Rand(t.DataSize())); }
    if (i % 4 == 1) lpp.RemoveRange(lpp.Count - 1, 1);
    if (i % 4 == 2) lpp[rng.Next(lpp.Count)] = 77;
    bodies.Add(["lpp", H([.. lpp]), Lpp([.. lpp])]);
}
foreach (var o in new[] { "v1.16.0\nHilltop\nOwner: Club | mail\nmore", "v1\nName", "", "v1\nName\nOwner\0\0\0junk" })
    bodies.Add(["owner", T(o), Parsers.ParseOwnerInfo(Encoding.UTF8.GetBytes(o)) is var w ? J(T(w.FirmwareVersion), T(w.NodeName), T(w.OwnerInfo)) : ""]);
foreach (var o in new[] { "\0\0\0\0usa,west,*", "abcd", "1234 eu , ,de\0" })
    bodies.Add(["regions", T(o), string.Join(",", Parsers.ParseRegions(Encoding.UTF8.GetBytes(o)).Select(T))]);

// Commands with fixed inputs, rebuilt by name in the Rust test.
var k1 = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
var at = DateTimeOffset.FromUnixTimeSeconds(1_798_000_000);
var contact = new MeshContact(k1, ContactType.Repeater, 2, ContactFlags.Favorite | ContactFlags.TelemetryBase, 0x42, [1, 2, 3, 4], "Hilltop 📡 with a very long name indeed", at, 45.123456789, -200.5, at);
var commands = new Dictionary<string, byte[]>
{
    ["app_start"] = PacketBuilder.AppStart("MC1W"), ["app_start_long"] = PacketBuilder.AppStart("LongName"), ["device_query"] = PacketBuilder.DeviceQuery(), ["battery"] = PacketBuilder.GetBattery(), ["get_time"] = PacketBuilder.GetTime(),
    ["set_time"] = PacketBuilder.SetTime(at), ["set_name"] = PacketBuilder.SetName("Demo Radio"), ["set_name_long"] = PacketBuilder.SetName("A name with an emoji at the end👍🏽"), ["coordinates"] = PacketBuilder.SetCoordinates(45.1234567, -120.7654321), ["coordinates_bad"] = PacketBuilder.SetCoordinates(double.NaN, 500),
    ["tx"] = PacketBuilder.SetTxPower(-5), ["radio"] = PacketBuilder.SetRadio(910.525, 62.5, 7, 5), ["radio_repeat"] = PacketBuilder.SetRadio(869.618, 41.67, 8, 8, true), ["radio_bad"] = PacketBuilder.SetRadio(1, 9999, 12, 5),
    ["advert"] = PacketBuilder.SendAdvertisement(), ["advert_flood"] = PacketBuilder.SendAdvertisement(true), ["reboot"] = PacketBuilder.Reboot(), ["reset"] = PacketBuilder.FactoryReset(),
    ["contacts"] = PacketBuilder.GetContacts(), ["contacts_since"] = PacketBuilder.GetContacts(at), ["reset_path"] = PacketBuilder.ResetPath(k1), ["remove"] = PacketBuilder.RemoveContact(k1), ["share"] = PacketBuilder.ShareContact(k1),
    ["export_self"] = PacketBuilder.ExportContact(), ["export"] = PacketBuilder.ExportContact(k1), ["import"] = PacketBuilder.ImportContact([9, 8, 7]), ["update"] = PacketBuilder.UpdateContact(contact),
    ["get_message"] = PacketBuilder.GetMessage(), ["dm"] = PacketBuilder.SendMessage(k1, "Hello 👋", at, 2), ["command"] = PacketBuilder.SendCommand(k1, "ver", at), ["remote_command"] = PacketBuilder.SendCommand(k1, "get name", TextType.CliCommand, at),
    ["channel_text"] = PacketBuilder.SendChannelMessage(3, "Hi all", at), ["channel_data"] = PacketBuilder.SendChannelData(1, 0x1234, [1, 2, 3]), ["login"] = PacketBuilder.SendLogin(k1, "password"), ["logout"] = PacketBuilder.SendLogout(k1), ["status"] = PacketBuilder.SendStatusRequest(k1),
    ["binary"] = PacketBuilder.BinaryRequest(k1, BinaryRequestType.Neighbours, [0, 10]), ["anon"] = PacketBuilder.SendAnonReq(k1, AnonRequestType.Regions, 0x42, [1, 2, 3, 4]), ["anon_odd"] = PacketBuilder.SendAnonReq(k1, AnonRequestType.Basic, 0xFF, [1, 2, 3]),
    ["get_channel"] = PacketBuilder.GetChannel(5), ["set_channel"] = PacketBuilder.SetChannel(2, "#a-channel-with-a-name-over-the-limit", ChannelSecrets.PublicChannelSecret), ["stats"] = PacketBuilder.GetStatsRadio(), ["tuning"] = PacketBuilder.SetTuning(1500, 2000),
    ["other"] = PacketBuilder.SetOtherParams(true, 2, 1, 2, 1, 1), ["other_short"] = PacketBuilder.SetOtherParams(false, 0, 2, 1, 0), ["auto_add"] = PacketBuilder.SetAutoAddConfig(new AutoAddConfig(0x1E, 3)), ["telemetry_self"] = PacketBuilder.GetSelfTelemetry(), ["telemetry"] = PacketBuilder.GetSelfTelemetry(k1),
    ["pin"] = PacketBuilder.SetDevicePin(123456), ["var"] = PacketBuilder.SetCustomVar("gps", "1"), ["import_key"] = PacketBuilder.ImportPrivateKey(k1), ["hash_mode"] = PacketBuilder.SetPathHashMode(9), ["cli"] = PacketBuilder.RunCliCommand("get wifi.ssid"),
    ["discover_path"] = PacketBuilder.SendPathDiscovery(k1), ["trace"] = PacketBuilder.SendTrace(77, 88, 1, [1, 2, 3, 4]), ["scope"] = PacketBuilder.SetFloodScope(new FloodScope.Region("usa").ScopeKey()), ["unscoped"] = PacketBuilder.SetFloodScopeUnscoped(),
    ["default_scope"] = PacketBuilder.SetDefaultFloodScope("usa", new FloodScope.Region("usa")), ["default_scope_none"] = PacketBuilder.SetDefaultFloodScope("", new FloodScope.Disabled()), ["discover"] = PacketBuilder.SendNodeDiscoverRequest(0x1C, false, 5, 6), ["advert_path"] = PacketBuilder.GetAdvertPath(k1), ["by_key"] = PacketBuilder.GetContactByKey(k1),
};

var crypto = new List<string[]>();
string[] texts = ["Hello", "", "Exactly sixteen!", "Emoji 👋 and ümlauts, a longer text that needs several blocks to encrypt", "a\u0000b"];
for (var i = 0; i < 40; i++)
{
    var (secret, ts, text) = (Rand(16), (uint)rng.NextInt64(uint.MaxValue), texts[i % texts.Length]);
    crypto.Add(["channel_text", H(secret), ts.ToString(), (i % 3).ToString(), T(text), H(ChannelCrypto.Encrypt(ts, (byte)(i % 3), text, secret)), ChannelCrypto.ChannelHash(secret).ToString(), T(text.Split('\0')[0])]);
    var data = Rand(rng.Next(0, 100));
    crypto.Add(["channel_data", H(secret), i.ToString(), H(data), H(ChannelCrypto.EncryptGroupDatagram((ushort)i, data, secret))]);
    var (seedA, seedB) = (Rand(32), Rand(32));
    var (pubA, pubB) = (new byte[32], new byte[32]);
    Ed25519.GeneratePublicKey(seedA, 0, pubA, 0);
    Ed25519.GeneratePublicKey(seedB, 0, pubB, 0);
    byte[] Private(byte[] seed) { var h = SHA512.HashData(seed); h[0] &= 248; h[31] &= 63; h[31] |= 64; return h; }
    var shared = DirectMessageCrypto.ComputeSharedSecret(Private(seedA), Ed25519ToX25519.ConvertPublicKey(pubB)!)!;
    crypto.Add(["direct", H(seedA), H(seedB), H(Private(seedA)), H(pubA), H(pubB), H(shared), ts.ToString(), T(text), H(DirectMessageCrypto.Encrypt(pubB[0], pubA[0], ts, (byte)(i % 4), text, shared)), (i % 4).ToString(), T(text.Split('\0')[0])]);
    crypto.Add(["ack", ts.ToString(), i.ToString(), T(text), H(pubA), H(AckCodeBuilder.ExpectedAck(ts, (byte)i, text, pubA))]);
    crypto.Add(["transport", H(secret), (i % 16).ToString(), H(data), TransportCodeRegionResolver.CalcTransportCode(secret, (byte)i, data).ToString()]);
}
foreach (var r in new[] { "usa", "#usa", " eu ", "$private", "", "Zürich" }) crypto.Add(["region", T(r), H(TransportCodeRegionResolver.DeriveScopeKey(r))]);
foreach (var r in new[] { "", "#test", "secret words" }) crypto.Add(["secret", T(r), H(ChannelSecrets.HashSecret(r))]);

string[] cut = ["hello world", "Zażółć gęślą jaźń", "👍🏽👍🏽👍🏽", "👨‍👩‍👧‍👦 family", "🇵🇷🇺🇸🇩🇪", "e\u0301e\u0301e\u0301", "日本語テキスト", "❤️❤️❤️", "1️⃣2️⃣3️⃣"];
var prefixes = cut.SelectMany(s => Enumerable.Range(0, Encoding.UTF8.GetByteCount(s) + 2).Select(n => new[] { T(s), n.ToString(), T(s.Utf8Prefix(n)) })).ToList();

if (args is ["reactions"])
{
    var rows = new List<string[]>();
    string[] all = ["Hello", "", "r:12", "日本語", "👍🏽 ok", "a longer message with words", "Zoë"];
    foreach (var (s, i) in all.Select((s, i) => (s, (uint)i * 1_234_567)))
    {
        rows.Add(["hash", $"{i}", s, ReactionParser.GenerateMessageHash(s, i)]);
        rows.Add(["open", $"{i}", "", s, MeshCoreOpenReactionParser.ComputeReactionHash(i, null, s)]);
        rows.Add(["open", $"{i}", "Zoë 🙂", s, MeshCoreOpenReactionParser.ComputeReactionHash(i, "Zoë 🙂", s)]);
        rows.Add(["dart", "0", s, $"{MeshCoreOpenReactionParser.DartStringHash(s)}"]);
    }
    foreach (var e in new[] { "👍", "👍🏽", "❤️", "❤", "1", "1️⃣", "#️⃣", "👨‍👩‍👧", "🇪🇺", "👍👍", "a", "", "©", "©️", "⭐", "ok 👍" })
        rows.Add(["emoji", "0", e, EmojiDetector.IsSingleEmoji(e) ? "true" : "false"]);
    foreach (var t in new[] { "👍\n0123abcd", "👍\nOIL3ABCD", "👍\n0123abcu", "👍\n123", "👍👍\n0123abcd", "@[Bob]👍\n0123abcd", "👍@[Bob]\n0123abcd", "👍@[Bob\n0123abcd", "@[]👍\n0123abcd", "@[Bob]x\n0123abcd",
                 "hello", "r:1a2b:05", "r:1a2b:ff", "r:1A2B:05", "r:1a2b:5", "r:1700000000123_12_34:👍", "r:1700000000123_12:👍", "r:1_2_3:", "r:99999999999999999_1_2:👍", "r:x_1_2:👍", "@[A]b]👍\n0123abcd" })
        foreach (var dm in new[] { false, true })
            rows.Add(["parse", dm ? "1" : "0", t,
                MeshCoreOpenReactionParser.Parse(t) is { } m ? $"open {m.Emoji} {m.DartHash}"
                : MeshCoreOpenReactionParser.ParseV1(t) is { } v ? $"v1 {v.Emoji} {v.TimestampSeconds} {v.SenderNameHash} {v.TextHash}"
                : dm ? ReactionParser.ParseDm(t) is { } d ? $"one {d.Emoji} - {d.MessageHash}" : "-"
                : ReactionParser.Parse(t) is { } p ? $"one {p.Emoji} {p.TargetSender} {p.MessageHash}" : "-"]);
    Console.Out.Write(JsonSerializer.Serialize(rows, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }).Replace("],[", "],\n["));
    return;
}
Console.Out.Write(JsonSerializer.Serialize(new { frames, bodies, commands = commands.ToDictionary(c => c.Key, c => H(c.Value)), crypto, prefixes }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }).Replace("],[", "],\n["));
