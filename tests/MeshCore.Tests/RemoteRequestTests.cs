using MeshCore;
using Xunit;

namespace MeshCore.Tests;

/// <summary>Remote requests (MeshCore One 1.8 / 1.9): one at a time, the user's first, and messages in between.</summary>
public class RemoteRequestTests
{
    private static readonly SessionConfiguration Cfg = SessionConfiguration.Default with
    {
        DefaultTimeout = TimeSpan.FromSeconds(3), BinaryRequestOverallTimeout = TimeSpan.FromSeconds(3), BinaryRequestRetransmitInterval = null,
    };

    private static byte[] Key(byte b) => Enumerable.Repeat(b, 32).ToArray();
    private static byte[] Sent(byte tag, uint timeoutMs = 1000, byte route = 0) => new ByteWriter(0x06, route).Raw([tag, 0, 0, 0]).U32(timeoutMs).ToArray();
    private static byte[] Reply(byte tag, params byte[] body) => [0x8C, 0, tag, 0, 0, 0, .. body];
    private static byte[] LoginOk(byte[] key, byte level = 7) => [0x85, 1, .. key[..6], 1, 0, 0, 0, 2, level];

    private static async Task<(MeshCoreSession, MockTransport)> Started(Func<byte[], IEnumerable<byte[]>>? onSend = null, SessionConfiguration? cfg = null)
    {
        var t = new MockTransport();
        t.OnSend = c => c[0] == (byte)CommandCode.AppStart ? [ParserTests.SelfInfoFrame()] : onSend?.Invoke(c) ?? [];
        var s = new MeshCoreSession(t, cfg ?? Cfg);
        await s.StartAsync();
        return (s, t);
    }

    private static List<byte[]> Frames(MockTransport t) { lock (t.Sent) return t.Sent.ToList(); }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 600 && !done(); i++) await Task.Delay(5);
        Assert.True(done());
    }

    [Fact]
    public async Task AMessageGoesOutWhileANodeTakesItsTimeToAnswer()
    {
        var (s, t) = await Started(c => c[0] == (byte)CommandCode.SendMessage ? [Sent(9)] : []);
        var status = s.RequestTelemetryAsync(Key(1));
        await Until(() => Frames(t).Count == 2);
        t.Inject(Sent(1));
        var info = await s.SendMessageAsync(Key(2)[..6], "hi", DateTimeOffset.UtcNow, 0).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(9, info.ExpectedAck[0]);
        Assert.False(status.IsCompleted);
        t.Inject(Reply(1, 0xAA));
        Assert.Equal(new byte[] { 0xAA }, (await status).RawData);
    }

    [Fact]
    public async Task RequestsNeverOverlapAndTheUserGoesFirst()
    {
        var (s, t) = await Started();
        var first = s.RequestOwnerInfoAsync(Key(1));
        await Until(() => Frames(t).Count == 2);
        t.Inject(Sent(1));
        var background = s.RequestTelemetryAsync(Key(2), priority: MeshRequestPriority.Background);
        var user = s.RequestTelemetryAsync(Key(3));
        await Until(() => s.RequestGate.WaiterCount == 2);
        Assert.Equal(2, Frames(t).Count);
        t.Inject(Reply(1, "v1\nA\n"u8.ToArray()));
        await first;
        await Until(() => Frames(t).Count == 3);
        Assert.Equal(3, Frames(t)[2][^1]);
        t.Inject(Sent(3));
        t.Inject(Reply(3, 3));
        await user;
        await Until(() => Frames(t).Count == 4);
        t.Inject(Sent(2));
        t.Inject(Reply(2, 2));
        Assert.Equal(new byte[] { 2 }, (await background).RawData);
    }

    [Fact]
    public async Task ABackgroundRequestMakesWayForTheUser()
    {
        var (s, t) = await Started();
        var background = s.RequestTelemetryAsync(Key(2), priority: MeshRequestPriority.Background);
        await Until(() => Frames(t).Count == 2);
        t.Inject(Sent(2));
        await Task.Delay(50);
        var user = s.RequestTelemetryAsync(Key(3));
        await Assert.ThrowsAsync<MeshRequestPreemptedException>(() => background);
        await Until(() => Frames(t).Count == 3);
        t.Inject(Sent(3));
        t.Inject(Reply(3, 3));
        Assert.Equal(new byte[] { 3 }, (await user).RawData);
    }

    [Fact]
    public async Task LoginWaitsAsLongAsAskedAndReportsTheAnswer()
    {
        var key = Key(5);
        var (s, t) = await Started(c => c[0] == (byte)CommandCode.SendLogin ? [Sent(1)] : []);
        var asked = TimeSpan.Zero;
        var login = s.LoginAsync(key, "secret", i => asked = TimeSpan.FromMilliseconds(i.SuggestedTimeoutMs * 2.5));
        await Until(() => asked > TimeSpan.Zero);
        t.Inject(LoginOk(Key(6))); // another node's
        await Task.Delay(30);
        Assert.False(login.IsCompleted);
        t.Inject(LoginOk(key));
        var info = await login;
        Assert.True(info!.IsAdmin);
        Assert.Equal((byte)7, info.FirmwareLevel);
        Assert.Equal(TimeSpan.FromSeconds(2.5), asked);

        var refused = s.LoginAsync(key, "wrong", _ => TimeSpan.FromSeconds(2));
        await Until(() => Frames(t).Count == 3);
        t.Inject([0x86, 0, .. key[..6]]);
        Assert.Null(await refused);
    }

    [Fact]
    public async Task ALateLoginReplyIsNotMistakenForTheNextLogin()
    {
        var key = Key(5);
        var (s, t) = await Started(c => c[0] == (byte)CommandCode.SendLogin ? [Sent(1, 200)] : [], Cfg with { BinaryRequestRetransmitInterval = TimeSpan.FromMilliseconds(1500) });
        var first = s.LoginAsync(key, "old", _ => TimeSpan.FromMilliseconds(100));
        Assert.Equal(MeshCoreErrorKind.Timeout, (await Assert.ThrowsAsync<MeshCoreException>(() => first)).Kind);
        var second = s.LoginAsync(key, "new", _ => TimeSpan.FromSeconds(3));
        await Task.Delay(100);
        Assert.Equal(2, Frames(t).Count); // still waiting for the first login's reply to pass
        t.Inject(LoginOk(key));
        await Task.Delay(100);
        await Until(() => Frames(t).Count == 3);
        Assert.False(second.IsCompleted, $"{second.Status} {second.Exception}");
        t.Inject(LoginOk(key));
        Assert.NotNull(await second);
    }

    [Fact]
    public async Task ACancelledRequestLetsTheNextOneThrough()
    {
        var (s, t) = await Started();
        using var cts = new CancellationTokenSource();
        var first = s.RequestTelemetryAsync(Key(1), cts.Token);
        await Until(() => Frames(t).Count == 2);
        t.Inject(Sent(1));
        await Task.Delay(30);
        using var queued = new CancellationTokenSource();
        var waiting = s.RequestTelemetryAsync(Key(2), queued.Token);
        await Until(() => s.RequestGate.WaiterCount == 1);
        queued.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var next = s.RequestTelemetryAsync(Key(3));
        await Until(() => Frames(t).Count == 3);
        t.Inject(Sent(3));
        t.Inject(Reply(3, 3));
        await next;
    }

    [Fact]
    public async Task FloodRequestsAreSentTwiceAtMost()
    {
        var (s, t) = await Started(c => c[0] == (byte)CommandCode.BinaryRequest ? [Sent(1, 50, route: 1)] : [],
            Cfg with { BinaryRequestRetransmitInterval = TimeSpan.FromMilliseconds(100) });
        var ex = await Assert.ThrowsAsync<MeshCoreException>(() => s.RequestOwnerInfoAsync(Key(1)));
        Assert.Equal(MeshCoreErrorKind.Timeout, ex.Kind);
        Assert.Equal(3, Frames(t).Count);
    }

    [Fact]
    public void ChannelDatagramsDecrypt()
    {
        var secret = Key(9)[..16];
        byte[] data = [1, 2, 3, 0, 0];
        var plain = ChannelCrypto.DecryptPlaintext(ChannelCrypto.EncryptGroupDatagram(0x0120, data, secret), secret)!;
        var (type, body) = ChannelCrypto.ReadGroupDatagram(plain)!.Value;
        Assert.Equal(0x0120, type);
        Assert.Equal(data, body);
        Assert.Null(ChannelCrypto.DecryptPlaintext(ChannelCrypto.EncryptGroupDatagram(0x0120, data, secret), Key(8)[..16]));
        Assert.Null(ChannelCrypto.ReadGroupDatagram([1, 2]));
        Assert.Null(ChannelCrypto.ReadGroupDatagram([1, 2, 5, 0]));
    }
}
