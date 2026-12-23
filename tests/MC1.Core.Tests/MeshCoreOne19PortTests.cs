using System.Text.Json;
using MC1.Core.Data;
using MC1.Core.Maps;
using MC1.Core.Mecp;
using MC1.Core.Models;
using MC1.Core.Services;
using MC1.Core.Utilities;
using MeshCore;
using Xunit;

namespace MC1.Core.Tests;

/// <summary>MeshCore One 1.8 and 1.9 features ported to Windows (MeshCore-X 1.3.0).</summary>
public class MeshCoreOne19PortTests
{
    // MARK: MECP

    [Fact]
    public void MecpFollowsTheProtocolsOwnTestSuite()
    {
        var vectors = McoimgTests.Fixture("mecp-tests.json").AsArray();
        Assert.True(vectors.Count > 70);
        foreach (var v in vectors)
        {
            var title = (string)v!["title"]!;
            var m = MecpDecode.Decode((string)v["input"]!);
            if (v["expect"] is not { } expect) { Assert.True(m is null, title); continue; }
            Assert.True(m is not null, title);
            var got = $"{m!.PersonCount} {m.TimestampHhmm} {m.Eta}";
            var want = $"{(int?)expect["pax"]} {((string?)expect["timestamp"])?.Replace(":", "")} {(int?)expect["duration"]}";
            Assert.True(got == want, $"{title}: {got} instead of {want}");
        }
    }

    [Theory]
    [InlineData("MECP/1/R03 1h 30min", "ETA 1 hour, 30 minutes")]
    [InlineData("MECP/1/R03 ETA 2h", "ETA 2 hours")]
    [InlineData("MECP/1/R03 15", "ETA 15 minutes")]
    [InlineData("MECP/2/P03 @930 12pax near 1.5pax", "09:30")]
    public void MecpReadsDurationsAndTimes(string text, string part) => Assert.Contains(part, MecpCatalog.Reading(text, "en")!);

    // MARK: Search

    [Fact]
    public void SearchFindsEveryWordInAnyOrder()
    {
        var q = new MessageSearchQuery("  repeater HILL ");
        Assert.NotNull(q.Match("The hilltop Repeater is up", null));
        Assert.Null(q.Match("The repeater is up", null));
        Assert.NotNull(q.Match("The repeater is up", "Hilda Hill"));
        Assert.NotNull(new MessageSearchQuery("cafe").Match("Nos vemos en el Café", null));
        Assert.Null(new MessageSearchQuery("im4").Match("im4:abc", null));
        Assert.True(new MessageSearchQuery("   ").IsEmpty);
        Assert.Equal("hello @Bob", new MessageSearchQuery("bob").Match("hello @[Bob]", null));
        Assert.NotNull(new MessageSearchQuery("injury").Match("MECP/0/M01", null));
        Assert.Equal([(0, 4), (12, 4)], new MessageSearchQuery("café").Highlights("Cafe or the CAFÉ"));
        Assert.Equal([(0, 5)], new MessageSearchQuery("hel llo").Highlights("hello"));
    }

    [Fact]
    public async Task SearchCoversAllChatsAndLeavesOutBlockedOnes()
    {
        await using var f = new AppFixture();
        await f.ConnectAsync();
        var (app, radio) = (f.App, f.App.RadioId!);
        Assert.True(await AppFixture.Eventually(() => app.Db.GetChannelMessages(radio, 1).Count == 1));
        var alice = app.Contacts.GetAll().First(c => c.Name == "Alice");
        app.Db.SaveMessage(new MessageRecord { RadioId = radio, ContactId = alice.Id, Text = "The new repeater works", SortDate = 5 });
        var room = app.Remote.GetOrCreateSession(app.Contacts.GetAll().First(c => c.ContactType == ContactType.Room));
        app.Db.SaveRoomMessage(new RoomMessageRecord { SessionId = room.Id, AuthorName = "Bob", Text = "Repeater swap on Saturday", Timestamp = 10 });

        var all = app.Db.SearchAllMessages(radio, new("repeater"));
        Assert.Equal(["Public", "Town Square", "Alice"], all.Select(h => h.ConversationTitle).ToArray());
        Assert.Equal(["ch:0", MessageService.RoomKey(room.Id), MessageService.DmKey(alice.Id)], all.Select(h => h.ConversationKey).ToArray());
        Assert.Equal(["Town Square"], app.Db.SearchAllMessages(radio, new("repeater"), direct: false, channels: false).Select(h => h.ConversationTitle).ToArray());
        Assert.Single(app.Db.SearchConversation(radio, "ch:0", new("bob morning")));
        Assert.Empty(app.Db.SearchConversation(radio, "ch:1", new("morning")));
        Assert.Equal(app.Db.GetDirectMessages(alice.Id).Count, app.Db.CountMessagesFrom(radio, MessageService.DmKey(alice.Id), all[2].MessageId));

        app.Contacts.SetBlocked(app.Contacts.GetAll().First(c => c.Name == "Bob"), true);
        Assert.DoesNotContain(app.Db.SearchAllMessages(radio, new("repeater")), h => h.ConversationKey == "ch:0");
    }

    // MARK: Quick replies

    private static readonly QuickReplyContext Context = new()
    {
        HasMessage = true, Sender = "Bob", Hops = ["a1b2", "0c0d"], LastHopName = "Hilltop", Snr = -0.04, Rssi = -91, Arrivals = 2,
        ReceivedAt = new DateTimeOffset(2026, 12, 1, 8, 5, 0, TimeSpan.Zero), Now = new DateTimeOffset(2026, 12, 1, 9, 7, 0, TimeSpan.FromHours(-5)),
        BatteryPercent = 81, BatteryVolts = 4.018, Latitude = 40.6892, Longitude = -74.0445, AltitudeMeters = 10,
    };

    [Theory]
    [InlineData("ack, {path}", "ack, A1B2,0C0D")]
    [InlineData("ack. {hops}, {snr}", "ack. 2 hops, 0.0 dB")]
    [InlineData("{sender} heard via {LASTHOP} / {lastHopName} / {firstHopName}", "@[Bob] heard via 0C0D / Hilltop / A1B2")]
    [InlineData("{msgTime} {time} {utc} {date}", "03:05 09:07 14:07Z 2026-12-01")]
    [InlineData("{battery} {voltage} {grid} {coords} {altitude}", "81% 4.02V FN20xq 40.689200, -74.044500 10 m")]
    [InlineData("{unknown} {rssi} {arrivals}", "{unknown} -91 dBm 2")]
    public void QuickRepliesFillInTheirVariables(string template, string expected) =>
        Assert.Equal(expected, QuickReplyText.Resolve(template, Context, new(), out _));

    [Fact]
    public void QuickRepliesFollowThePathFormatAndSayWhatIsMissing()
    {
        var format = new QuickReplySettings { Separator = HopSeparator.Arrow, UppercaseHex = false, ZeroHopAsNumber = true };
        Assert.Equal("a1b2 → 0c0d", QuickReplyText.Resolve("{path}", Context, format, out _));
        Assert.Equal("0-hop", QuickReplyText.Resolve("{path}", Context with { Hops = [] }, format, out _));
        Assert.Equal("direct, 0 hops", QuickReplyText.Resolve("{path}, {hops}", Context with { Hops = [] }, new(), out _));
        Assert.Null(QuickReplyText.Resolve("{path}", Context with { Hops = null }, format, out var missing));
        Assert.Equal(QuickReplyToken.Path, missing);
        Assert.Null(QuickReplyText.Resolve("{lastHop}", Context with { Hops = [] }, format, out _));
        Assert.Null(QuickReplyText.Resolve("{sender}", new QuickReplyContext(), format, out _));
        Assert.Null(QuickReplyText.Resolve("  ", Context, format, out _));
        Assert.DoesNotContain(QuickReplyToken.Path, QuickReplyText.TokensFor(isMessage: true));
        Assert.Equal(20, QuickReplyText.TokensFor(isMessage: false).Count);
        Assert.Equal("{lastHopName}", QuickReplyText.Placeholder(QuickReplyToken.LastHopName));
    }

    // MARK: Small rules

    [Theory]
    [InlineData(41.714775, -72.727260, "FN31pr")]
    [InlineData(-34.91, -56.21166, "GF15vc")]
    [InlineData(48.14666, 11.60833, "JN58td")]
    [InlineData(90, 180, "AR09ax")]
    [InlineData(-90, -180, "AA00aa")]
    public void GridSquares(double lat, double lon, string locator)
    {
        Assert.Equal(locator, MaidenheadLocator.Encode(lat, lon));
        Assert.Equal(locator[..4], MaidenheadLocator.Encode(lat, lon, GridPrecision.Square));
        Assert.Null(MaidenheadLocator.Encode(91, 0));
    }

    [Fact]
    public void BatteryWarnsOncePerLevel()
    {
        var warned = new HashSet<int>();
        Assert.False(LowBatteryAlerts.IsDue(30, 20, warned));
        Assert.True(LowBatteryAlerts.IsDue(20, 20, warned));
        Assert.False(LowBatteryAlerts.IsDue(12, 20, warned));
        Assert.True(LowBatteryAlerts.IsDue(5, 20, warned));
        Assert.False(LowBatteryAlerts.IsDue(4, 20, warned));
        Assert.False(LowBatteryAlerts.IsDue(24, 20, warned)); // charging, but not well above yet
        Assert.False(LowBatteryAlerts.IsDue(19, 20, warned));
        Assert.False(LowBatteryAlerts.IsDue(26, 20, warned));
        Assert.True(LowBatteryAlerts.IsDue(3, 20, warned)); // past both at once: one warning
        Assert.False(LowBatteryAlerts.IsDue(3, 20, warned));
        Assert.Equal([5], LowBatteryAlerts.Levels(1));
        Assert.Equal([30, 5], LowBatteryAlerts.Levels(99));
        Assert.Equal(15, LowBatteryAlerts.Normalize(13));
    }

    [Fact]
    public void TelemetrySharingFollowsTheRadiosSettings()
    {
        var modes = new TelemetryModes(TelemetryAudience.Contacts, TelemetryAudience.Contacts, TelemetryAudience.Everyone);
        var none = ContactFlags.Favorite;
        Assert.Equal(TelemetryAccess.NotShared, TelemetrySharing.Summarize(none, modes).Access);
        var location = TelemetrySharing.Apply(none, TelemetryCategory.Location, true, modes);
        Assert.Equal(ContactFlags.Favorite | ContactFlags.TelemetryLocation | ContactFlags.TelemetryBase, location);
        Assert.Equal([TelemetryCategory.Battery, TelemetryCategory.Location, TelemetryCategory.Sensors], TelemetrySharing.Summarize(location, modes).Shared);
        Assert.Equal(ContactFlags.Favorite, TelemetrySharing.Apply(location, TelemetryCategory.Battery, false, modes));
        Assert.Equal(TelemetryAccess.Off, TelemetrySharing.Summarize(location, modes with { Battery = TelemetryAudience.Off }).Access);
        Assert.Equal("Contacts: Battery, Location, Sensors", TelemetrySharing.Describe(modes));
        Assert.Equal("Everyone: Battery, Sensors · Contacts: Location", TelemetrySharing.Describe(modes with { Battery = TelemetryAudience.Everyone }));
        Assert.Contains("also stops sharing Location, Sensors", TelemetrySharing.Notes(location, modes));
    }

    [Fact]
    public void MapsIgnoreFarAwayPlaces()
    {
        (double, double)[] cluster = [(-26.9, -120.1), (-26.4, -120.1), (-28.5, -121.4)];
        Assert.Equal(0, MapFit.Fit(cluster)!.Excluded);
        var fit = MapFit.Fit([.. cluster, (0.001, 0.001), (52.5, 13.4)])!;
        Assert.Equal((3, 2), (fit.Inliers.Count, fit.Excluded));
        fit = MapFit.Fit([(52.5, 13.4), (-26.9, -120.1), (-26.4, -120.1)], anchor: (52, 13))!;
        Assert.Equal((2, 2), (fit.Inliers.Count, fit.Excluded)); // what's near the user counts more
        Assert.Equal(3, MapFit.Fit(cluster, anchor: (-33, 151))!.Inliers.Count);
        Assert.Equal((1, 3), MapFit.Fit(cluster, anchor: (-33, 151), pinned: true) is { } p ? (p.Inliers.Count, p.Excluded) : default);
        Assert.Equal(2, MapFit.Fit([(-26.9, -120.1), (52.5, 13.4)])!.Inliers.Count);
        Assert.Null(MapFit.Fit([]));
        Assert.Equal(999, MapFit.Fit(Enumerable.Range(0, 1000).Select(i => i == 7 ? (60.0, 100.0) : (10.0 + i / 1000.0, -120.0)))!.Inliers.Count);
    }

    [Theory]
    [InlineData("40.68925° N, 74.04451° W", 40.68925, -74.04451)]
    [InlineData("at 33.8688° s,151.2093°E!", -33.8688, 151.2093)]
    [InlineData("40.6 , -74.1", 40.6, -74.1)]
    public void CoordinatesAsMapAppsWriteThem(string text, double lat, double lon)
    {
        var c = Assert.Single(LinkDetector.FindCoordinates(text));
        Assert.Equal((lat, lon), (c.Latitude, c.Longitude));
        Assert.Single(LinkDetector.Tokenize(text), t => t.Kind == LinkDetector.TokenKind.Coordinate);
    }

    [Theory]
    [InlineData("1.0, 2.0, 3.0")]
    [InlineData("v1.2.3, 4.5")]
    [InlineData("95.5, 10.5")]
    [InlineData("26, -80")]
    [InlineData("SNR 5.5,-90.5dB")]
    public void OtherNumbersArentCoordinates(string text) => Assert.Empty(LinkDetector.FindCoordinates(text));

    [Theory]
    [InlineData("64:ff9b::10.0.0.1", true)]
    [InlineData("64:ff9b::8.8.8.8", false)]
    [InlineData("2002:c0a8:0101::1", true)]
    [InlineData("2001:db8::1", true)]
    [InlineData("::127.0.0.1", true)]
    [InlineData("198.18.0.1", true)]
    [InlineData("203.0.113.9", true)]
    [InlineData("2606:4700::1111", false)]
    [InlineData("192.0.66.1", false)]
    public void PreviewsNeverReachPrivateNetworks(string ip, bool blocked) => Assert.Equal(blocked, SafeWebFetcher.IsPrivateOrReserved(System.Net.IPAddress.Parse(ip)));

    [Fact]
    public void TheCliKnowsFirmware119()
    {
        foreach (var line in new[] { "get ble.name", "set ble.name field unit", "get adc.multiplier", "set buzzer off", "get ui.show_clock", "set ui.gps_action once", "gps", "gps period 300", "gps guard accept" })
            Assert.True(RadioCliPassthrough.ShouldSend(line), line);
        var local = RadioCliCompletion.LocalRadioLines();
        Assert.Contains("gps once -s", local);
        Assert.Contains("set ui.gps_action toggle", local);
        Assert.Contains("set buzzer on", local);
        Assert.DoesNotContain("gps setloc", local);
        Assert.Contains("gps setloc", RadioCliCompletion.GpsLines(commonCli: true));
        Assert.True(RemoteCliNoReply.IsReadOnly("get name"));
        Assert.False(RemoteCliNoReply.IsReadOnly("set name x"));
    }

    // MARK: RX log

    [Fact]
    public async Task TheRxLogFindsNodesByNameAndKey()
    {
        await using var f = new AppFixture();
        await f.ConnectAsync();
        var app = f.App;
        var contacts = app.Contacts.GetAll();
        var ridge = contacts.First(c => c.Name == "Ridge RPT");
        var packet = new RxLogRecord { PathLength = 0x41, PathNodes = ridge.PublicKey[..2], RouteType = (int)RouteType.Flood, PayloadType = (int)PayloadType.TextMessage, PacketPayload = [0xAB, 0xCD, 0, 0], PacketHash = "F00D1234" };
        bool Finds(string q) => new RxLogSearch(q, contacts).Matches(packet);
        Assert.True(Finds("ridge"));
        Assert.True(Finds(Convert.ToHexString(ridge.PublicKey, 0, 2).ToLowerInvariant()));
        Assert.True(Finds(Convert.ToHexString(ridge.PublicKey, 0, 2)[..3]));
        Assert.True(Finds("cd"));
        Assert.True(Finds("f00d"));
        Assert.True(Finds("text"));
        Assert.True(Finds(""));
        Assert.False(Finds("Alice"));
        Assert.False(Finds(Convert.ToHexString(ridge.PublicKey, 0, 3)));

        var filter = new RxLogFilterSettings();
        Assert.True(filter.Matches(packet) && !filter.HidesPackets());
        filter.Route = RxRouteFilter.Direct;
        Assert.False(filter.Matches(packet));
        filter = new() { HiddenTypes = [(int)PayloadType.TextMessage] };
        Assert.False(filter.Matches(packet));
        packet.DecryptStatus = (int)DecryptStatus.DmNoMatchingKey;
        Assert.True(new RxLogFilterSettings { Decrypt = RxDecryptFilter.Failed }.Matches(packet));
    }

    // MARK: Watchlist

    [Fact]
    public async Task TheWatchlistReadsBatteryAndFirmware()
    {
        await using var f = new AppFixture();
        await f.ConnectAsync();
        var (app, watch) = (f.App, f.App.Watchlist);
        ContactRecord Node(string name) => app.Contacts.GetAll().First(c => c.Name == name);
        Assert.False(watch.CanWatch(Node("Town Square")));
        await Assert.ThrowsAsync<MessageServiceException>(() => watch.SetWatchedAsync(Node("Weather Station"), true));
        foreach (var name in new[] { "Alice", "Hilltop Repeater", "Ridge RPT" }) await watch.SetWatchedAsync(Node(name), true);
        Assert.True(Node("Alice").IsFavorite);
        Assert.Equal(["Hilltop Repeater", "Ridge RPT", "Alice"], watch.Rows().Select(r => r.Contact.Name).ToArray());
        app.Secrets.SetPassword(Node("Hilltop Repeater").PublicKey, "password");
        app.Secrets.SetPassword(Node("Ridge RPT").PublicKey, "wrong");
        var phases = new List<WatchPhase>();
        watch.Changed += () => { lock (phases) phases.AddRange(watch.Rows().Where(r => r.Phase is not null).Select(r => r.Phase!.Value)); };
        await watch.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(60));

        var rows = watch.Rows();
        Assert.Equal("v1.16.0", rows[0].Contact.WatchFirmware);
        Assert.InRange(rows[0].BatteryMv!.Value, 4000, 4100);
        Assert.NotNull(rows[0].CheckedAt);
        Assert.Equal(WatchFailure.None, rows[0].Failure);
        Assert.Equal(WatchFailure.Other, rows[1].Failure); // refused the password
        Assert.InRange(rows[2].BatteryMv!.Value, 4000, 4150);
        Assert.False(watch.IsRefreshing);
        Assert.Contains(WatchPhase.LoggingIn, phases);
        Assert.Contains(WatchPhase.FetchingFirmware, phases);

        app.Secrets.SetPassword(Node("Ridge RPT").PublicKey, "password");
        await watch.RefreshAsync(WatchRefreshScope.FailedOnly).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal((WatchFailure.None, "v1.16.0"), (watch.Rows()[1].Failure, watch.Rows()[1].Contact.WatchFirmware));
        await watch.SetWatchedAsync(Node("Alice"), false);
        Assert.Equal(2, watch.Rows().Count);
        Assert.True(Node("Alice").IsFavorite);
    }

    [Fact]
    public async Task APathThatStoppedWorkingIsPutBackWhenFloodDoesNotHelp()
    {
        await using var f = new AppFixture();
        await f.ConnectAsync();
        var app = f.App;
        var ridge = app.Contacts.GetAll().First(c => c.Name == "Ridge RPT");
        var path = ridge.OutPath;
        Assert.False(ridge.IsFloodRouted);
        f.Radio.SilentNodes.Add("Ridge RPT");
        await Assert.ThrowsAsync<RemoteNodeTimeoutException>(() => app.Remote.LoginAsync(ridge, "password", remember: false).WaitAsync(TimeSpan.FromSeconds(100)));
        var now = app.Contacts.Get(ridge.Id)!;
        Assert.False(now.IsFloodRouted);
        Assert.Equal(path, now.OutPath);
    }
}

public class Backup19Tests
{
    [Fact]
    public async Task BackupsCarryTheWatchlistAndQuickReplies()
    {
        byte[] bytes;
        await using (var f = new AppFixture())
        {
            await f.ConnectAsync();
            await f.App.Watchlist.SetWatchedAsync(f.App.Contacts.GetAll().First(c => c.Name == "Hilltop Repeater"), true);
            f.App.Settings.Update(s =>
            {
                s.LowBatteryThreshold = 10;
                s.MapShowGrid = true;
                s.RxLogFilter = new() { Route = RxRouteFilter.Flood, HiddenTypes = [4, 9], GroupDuplicates = true };
                s.QuickReplies = new() { Items = [new() { IsMessage = true, Text = "QRV in {grid} {odd}" }, new() { Text = "ack {path}" }], Separator = HopSeparator.Arrow, ZeroHopAsNumber = true };
            });
            bytes = Mc1Backup.Export(f.App, "1.3.0", out _);
        }
        await using var g = new AppFixture();
        var backup = Mc1Backup.Read(bytes);
        var all = new Mc1Backup.RestoreOptions(true, true, true, true, true, true, true, true, true);
        var restored = backup.Restore(g.App, backup.Devices[0], null, all);
        Assert.Equal("Hilltop Repeater", Assert.Single(g.App.Db.GetContacts(restored.RadioId), c => c.IsWatched).Name);
        // The phone's own settings names (a Windows backup also carries the whole settings).
        var json = System.Text.Json.Nodes.JsonNode.Parse(Mc1Backup.Decompress(bytes)!)!["userDefaults"]!;
        Assert.Equal(10, (int)json["lowBatteryThreshold"]!);
        Assert.Contains("floodOnly", (string)json["rxLogFilter"]!);
        var segments = json["quickRepliesPreferences"]!["templates"]![0]!["segments"]!.AsArray();
        Assert.Equal(["QRV in ", "grid", " {odd}"], segments.Select(s => (string)s!["value"]!).ToArray());
        Assert.Equal("arrow", (string)json["quickRepliesPreferences"]!["pathFormat"]!["separator"]!);
    }
}
