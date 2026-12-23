using MC1.Core.Mcoimg;
using MC1.Core.Meshseq;
using MC1.Core.Models;
using MC1.Core.Services;
using MC1.Core.Utilities;
using MeshCore;
using Xunit;

namespace MC1.Core.Tests;

/// <summary>Pictures and tunes on channels, in direct messages and rooms (MeshCore One 1.8 and 1.9).</summary>
public class ChannelDataTests
{
    private static McoRaster Drawing(int color = 3) =>
        new(16, 16, 2, Enumerable.Range(0, 256).Select(i => i / 16 is > 3 and < 9 && i % 16 is > 2 and < 12 ? color : 0).ToArray());

    private static readonly string Tune = (string)McoimgTests.Fixture("meshseq-test-vectors.json")["vectors"]![0]!["text"]!;

    private static McoRaster Pixels(string text) =>
        ((McoFigure.Pixels)Assert.Single(((McoImageContent.Document)McoCodec.Content(text)!).Value.Figures)).Image;

    [Fact]
    public void TheEnvelopeKeepsTheNameAndRejectsBrokenOnes()
    {
        var wrapped = ChannelAppData.Wrap("Zoë", [0x14, 1, 2]);
        Assert.Equal(4, wrapped[0]);
        Assert.Equal(wrapped.Length, ChannelAppData.WrappedBytes(3, 4));
        var (name, app) = ChannelAppData.Unwrap(wrapped)!.Value;
        Assert.Equal("Zoë", name);
        Assert.Equal(new byte[] { 0x14, 1, 2 }, app);
        Assert.Equal("", ChannelAppData.Unwrap([0, 9])!.Value.SenderName);
        Assert.Null(ChannelAppData.Unwrap([]));
        Assert.Null(ChannelAppData.Unwrap([3, 65, 66])); // cut short
        Assert.Null(ChannelAppData.Unwrap([2, 65, 66])); // nothing after the name
        Assert.Null(ChannelAppData.Unwrap([0x81, 0x00, 65, 66])); // not the shortest form
        Assert.Null(ChannelAppData.Unwrap([1, 0xFF, 1]));
        Assert.Null(ChannelAppData.Unwrap([0x80, 0x80, 0x80, 0x80, 0x80, 1]));
        var longName = new string('a', 130);
        Assert.Equal(longName, ChannelAppData.Unwrap(ChannelAppData.Wrap(longName, [1]))!.Value.SenderName);
    }

    [Fact]
    public void PicturesAndTunesSurviveThePacket()
    {
        var text = McoCodec.EncodeDrawing(Drawing(), asChannelData: true);
        var got = ChannelAppData.Decode(ChannelAppData.PictureType, ChannelAppData.PicturePacket(text, "Bob"))!;
        Assert.Equal(("Bob", text, (uint?)null), (got.SenderName, got.Text, got.SendTime));
        var packet = ChannelAppData.TunePacket(SeqCodec.RawPayload(Tune)!, "Bob", 1_700_000_000);
        got = ChannelAppData.Decode(ChannelAppData.TuneType, packet)!;
        Assert.Equal(("Bob", Tune, (uint?)1_700_000_000), (got.SenderName, got.Text, got.SendTime));
        Assert.Null(ChannelAppData.Decode(ChannelAppData.PictureType, packet));
        Assert.Null(ChannelAppData.Decode(0x0FFF, packet));
        packet[^1] ^= 0xFF; packet[^2] ^= 0x5A; packet[7] ^= 0x33;
        _ = ChannelAppData.Decode(ChannelAppData.TuneType, packet); // damaged data never throws
    }

    [Fact]
    public void DraftsSayHowTheyAreSent()
    {
        var v3 = McoCodec.EncodeDrawing(Drawing(), asChannelData: false);
        var v4 = McoCodec.EncodeDrawing(Drawing(), asChannelData: true);
        Assert.Equal((true, true), (RichDraft.ForChannel(v3, "Me", true)!.IsSendable, RichDraft.ForChannel(v3, "Me", true)!.AsData));
        Assert.Equal((true, false), (RichDraft.ForChannel(v3, "Me", false)!.IsSendable, RichDraft.ForChannel(v3, "Me", false)!.AsData));
        Assert.Equal(RichDraftState.NeedsFirmware, RichDraft.ForChannel(v4, "Me", false)!.State);
        Assert.True(RichDraft.ForChannel(v4, "Me", null)!.IsSendable);
        Assert.Equal(163, RichDraft.ForChannel(v4, "Me", true)!.MaxBytes);
        Assert.Equal(RichDraftState.Unsupported, RichDraft.ForChannel("im9:abcd", "Me", true)!.State);
        Assert.Equal(RichDraftState.TooLarge, RichDraft.ForChannel("im3:" + new string('A', 300), "Me", true)!.State);
        Assert.Null(RichDraft.ForChannel("hello", "Me", true));
        var tune = RichDraft.ForChannel(Tune, "Me", true)!;
        Assert.True(tune is { IsTune: true, IsSendable: true, AsData: true });
        Assert.False(RichDraft.ForChannel(Tune, "Me", false)!.AsData);
        Assert.True(RichDraft.ForText(v3, 150)!.IsSendable);
        Assert.Equal(RichDraftState.TooLarge, RichDraft.ForText(v3, 10)!.State);
    }

    [Fact]
    public async Task APictureGoesOutAsDataAndItsRepeatsAndReactionsFindIt()
    {
        await using var f = new AppFixture();
        await f.ConnectAsync();
        var app = f.App;
        var sent = app.Messages.QueueChannelMessage(1, McoCodec.EncodeDrawing(Drawing(), asChannelData: false));
        Assert.StartsWith("im4:", sent.Text);
        Assert.True(await AppFixture.Eventually(() => app.Db.GetMessage(sent.Id)!.HeardRepeats == 2));
        var (channel, type, data) = Assert.Single(f.Radio.SentChannelData);
        Assert.Equal((1, ChannelAppData.PictureType), (channel, type));
        Assert.Equal("Demo Radio", ChannelAppData.Decode(type, data)!.SenderName);
        Assert.True(await AppFixture.Eventually(() => app.Db.GetMessage(sent.Id)!.ReactionSummary == "👍:1"));
        Assert.Contains(app.RxLog.Recent(), r => r is { Payload: PayloadType.GroupData, Decrypt: DecryptStatus.Success, DataType: ChannelAppData.PictureType });

        app.Messages.ResendChannel(sent.Id);
        Assert.True(await AppFixture.Eventually(() => f.Radio.SentChannelData.Count == 2));
        Assert.NotEqual(data, f.Radio.SentChannelData[1].Data); // repeaters would drop the same packet
        Assert.Equal(Pixels(sent.Text), Pixels(app.Db.GetMessage(sent.Id)!.Text));
    }

    [Fact]
    public async Task OlderRadiosSendPicturesAsText()
    {
        await using var f = new AppFixture();
        f.Radio.FirmwareCode = 10;
        await f.ConnectAsync();
        var sent = f.App.Messages.QueueChannelMessage(1, McoCodec.EncodeDrawing(Drawing(), asChannelData: false));
        Assert.StartsWith("im3:", sent.Text);
        Assert.True(await AppFixture.Eventually(() => f.App.Db.GetMessage(sent.Id)!.HeardRepeats == 2));
        Assert.Empty(f.Radio.SentChannelData);
        Assert.False(f.App.Db.GetMessage(sent.Id)!.IsDatagram);
        Assert.Throws<MessageServiceException>(() => f.App.Messages.QueueChannelMessage(1, McoCodec.EncodeDrawing(Drawing(), asChannelData: true)));
    }

    [Fact]
    public async Task ReceivedPicturesAndTunesBecomeMessages()
    {
        await using var f = new AppFixture();
        await f.ConnectAsync();
        var app = f.App;
        f.Notifier.Messages.Clear();
        var picture = ChannelAppData.PicturePacket(McoCodec.EncodeDrawing(Drawing(), asChannelData: true), "Alice");
        IReadOnlyList<MessageRecord> Rows() => app.Db.GetChannelMessages(app.RadioId!, 1).Where(m => m.IsDatagram).ToList();
        f.Radio.ReceiveChannelDataForTest(1, ChannelAppData.PictureType, picture);
        f.Radio.ReceiveChannelDataForTest(1, ChannelAppData.PictureType, picture); // the same packet once more
        Assert.True(await AppFixture.Eventually(() => Rows().Count == 1));
        var row = Rows()[0];
        Assert.Equal("Alice", row.SenderName);
        Assert.NotNull(row.PathNodes);
        Assert.Equal(1, row.RouteType);
        Assert.Contains(f.Notifier.Messages, m => m.Body == "Alice: Pixel drawing");

        await app.Messages.SendReactionAsync(row, "❤️");
        Assert.Equal("❤️:1", app.Db.GetMessage(row.Id)!.ReactionSummary);
        Assert.Equal(ReactionParser.GenerateUntimedHash(picture), app.Db.GetReactions(row.Id)[0].MessageHash);

        // A reaction that is faster than its tune waits for it.
        var tune = ChannelAppData.TunePacket(SeqCodec.RawPayload(Tune)!, "Bob", Bytes.NowEpoch());
        f.Radio.ReceiveChannelMessageForTest(1, "Alice", $"@[Bob]🎵\n{ReactionParser.GenerateUntimedHash(tune)}");
        f.Radio.ReceiveChannelDataForTest(1, ChannelAppData.TuneType, tune);
        Assert.True(await AppFixture.Eventually(() => Rows().Any(m => m.ReactionSummary == "🎵:1")));
        Assert.Contains(f.Notifier.Messages, m => m.Body == "Bob: ♪ Music sequence");
        f.Radio.ReceiveChannelDataForTest(1, 0x0FFF, [1, 2, 3]);
        await Task.Delay(300);
        Assert.Equal(2, Rows().Count);
    }

    [Fact]
    public async Task RoomReactionsLandOnTheirPost()
    {
        await using var f = new AppFixture();
        await f.ConnectAsync();
        var app = f.App;
        var contact = app.Contacts.GetAll().First(c => c.ContactType == ContactType.Room);
        var room = await app.Rooms.JoinAsync(contact, "hello", remember: false);
        Assert.True(await AppFixture.Eventually(() => app.Rooms.Messages(room.Id).Count == 2));
        var alice = app.Contacts.GetAll().First(c => c.Name == "Alice");
        var post = app.Rooms.Messages(room.Id)[0];
        var text = ReactionParser.BuildRoomReaction("👍", post.AuthorKeyPrefix, post.Text);
        Assert.StartsWith($"@[{alice.ShortKey}]👍\n", text);
        f.Radio.ReceiveRoomPostForTest("Town Square", "Bob", text);
        f.Radio.ReceiveRoomPostForTest("Town Square", "Bob", text, Bytes.NowEpoch() + 1); // passed on twice
        Assert.True(await AppFixture.Eventually(() => app.Db.GetRoomMessage(post.Id)!.ReactionSummary == "👍:1"));
        await app.Rooms.SendReactionAsync(room, post, "🎉");
        Assert.True(await AppFixture.Eventually(() => app.Db.GetRoomReactions(post.Id).Count == 2));
        await Task.Delay(2000); // the room sends our own reaction back
        Assert.Equal(2, app.Db.GetRoomReactions(post.Id).Count);
        Assert.Equal(2, app.Rooms.Messages(room.Id).Count);

        f.Radio.ReceiveRoomPostForTest("Town Square", "Alice", ReactionParser.BuildRoomReaction("🔥", app.Contacts.GetAll().First(c => c.Name == "Bob").PublicKey[..4], "Later"));
        f.Radio.ReceiveRoomPostForTest("Town Square", "Bob", "Later");
        Assert.True(await AppFixture.Eventually(() => app.Rooms.Messages(room.Id).Any(m => m is { Text: "Later", ReactionSummary: "🔥:1" })));
    }

    [Fact]
    public void ReactionHashesMatchTheGuide()
    {
        Assert.Equal(8, ReactionParser.GenerateRoomHash("hello").Length);
        Assert.NotEqual(ReactionParser.GenerateRoomHash("hello"), ReactionParser.GenerateMessageHash("hello", 1));
        Assert.Equal(("👍", "A1B2C3D4", "b45pc4ek"), ReactionParser.ParseRoom("@[A1B2C3D4]👍\nb45pc4ek") is { } r ? (r.Emoji, r.TargetSender, r.MessageHash) : default);
        Assert.Null(ReactionParser.ParseRoom("👍@[A1B2C3D4]\nb45pc4ek"));
        Assert.Null(ReactionParser.ParseRoom("@[Alice]👍\nb45pc4ek"));
        Assert.Null(ReactionParser.ParseRoom("@[A1B2C3D4]👍 nice\nb45pc4ek"));
    }
}
