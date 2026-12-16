using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Koukan.Codecs;

namespace Koukan.Media.Rtp.Tests;

[TestClass]
public sealed class RtpSessionTests
{
    const int PayloadType = 96;
    const int DtmfPayloadType = 101;

    static readonly RtpSessionFactory Factory = new(21000, 21999);

    public TestContext TestContext { get; set; } = null!;

    /// <summary>標本をそのまま 2 バイトずつにするコーデック。奇数の長さは読めない。埋めた枚は -1</summary>
    sealed class TestCodec : IAudioCodec
    {
        public int Disposed;

        public CodecInfo Info { get; } = new("TEST", 8000, 1, null, null);

        public int Encode(ReadOnlySpan<short> frame, Span<byte> payload)
        {
            for (var i = 0; i < frame.Length; i++) BinaryPrimitives.WriteInt16BigEndian(payload[(i * 2)..], frame[i]);
            return frame.Length * 2;
        }

        public int Decode(ReadOnlySpan<byte> payload, Span<short> pcm)
        {
            if (payload.Length % 2 != 0) throw new InvalidDataException();
            for (var i = 0; i < payload.Length / 2; i++) pcm[i] = BinaryPrimitives.ReadInt16BigEndian(payload[(i * 2)..]);
            return payload.Length / 2;
        }

        public void Conceal(ReadOnlySpan<byte> next, Span<short> frame) => frame.Fill(-1);

        public void Dispose() => Disposed++;
    }

    static SrtpKey Key(byte seed) => new(Enumerable.Repeat(seed, 16).ToArray(), Enumerable.Repeat(seed, 14).ToArray());

    static Task<IRtpSession> Open() => Factory.OpenAsync(IPAddress.Loopback, CancellationToken.None).AsTask();

    static RtpParameters Parameters(IPEndPoint remote, IAudioCodec? codec = null, SrtpKey? send = null, SrtpKey? receive = null) =>
        new(remote, PayloadType, codec ?? new TestCodec(), DtmfPayloadType, send, receive);

    static short[] Frame(short value) => Enumerable.Repeat(value, AudioFrame.Samples).ToArray();

    /// <summary>無音でない枚が出るまで読み、そこから <paramref name="count"/> 枚の頭の標本を返す</summary>
    async Task<List<short>> ReadSound(IRtpSession session, int count)
    {
        var frame = new short[AudioFrame.Samples];
        var values = new List<short>();
        for (var i = 0; i < 50 && values.Count < count; i++)
        {
            await session.ReadAsync(frame, TestContext.CancellationToken);
            if (values.Count > 0 || frame[0] != 0) values.Add(frame[0]);
        }
        return values;
    }

    async Task Talk(SrtpKey? send, SrtpKey? receive, string expected)
    {
        await using var a = await Open();
        await using var b = await Open();
        a.Configure(Parameters(b.LocalEndPoint, send: send));
        b.Configure(Parameters(a.LocalEndPoint, receive: receive));
        for (short i = 1; i <= 3; i++) a.Send(Frame(i));
        Assert.AreEqual(expected, string.Join(" ", await ReadSound(b, 3)));
    }

    [TestMethod]
    public Task RTPで音が届く() => Talk(null, null, "1 2 3");

    [TestMethod]
    public Task SRTPで音が届く() => Talk(Key(1), Key(1), "1 2 3");

    [TestMethod]
    public async Task 保留の向きでは送らず戻せばまた送る()
    {
        await using var a = await Open();
        await using var b = await Open();
        var codec = new TestCodec();
        a.Configure(Parameters(b.LocalEndPoint, codec) with { Direction = RtpDirection.RecvOnly });
        b.Configure(Parameters(a.LocalEndPoint));
        a.Send(Frame(1));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await a.SendDtmfAsync('1', TestContext.CancellationToken));
        a.Configure(Parameters(b.LocalEndPoint, codec));
        for (short i = 2; i <= 4; i++) a.Send(Frame(i));
        Assert.AreEqual("2 3 4", string.Join(" ", await ReadSound(b, 3)));
    }

    [TestMethod]
    public Task 鍵が違えば届かない() => Talk(Key(1), Key(2), "");

    [TestMethod]
    [DataRow(true, "7 8 9")]
    [DataRow(false, "")]
    public async Task SRTPなら届いた住所に送り返す(bool srtp, string expected)
    {
        await using var a = await Open();
        await using var b = await Open();
        SrtpKey? key = srtp ? Key(4) : null;
        a.Configure(Parameters(b.LocalEndPoint, send: key, receive: key));
        // b は相手の住所を知らない (届かない先)。SRTP で a から届けば a へ返す。平文は SDP の住所のまま
        b.Configure(Parameters(new IPEndPoint(IPAddress.Loopback, 9), send: key, receive: key));
        for (short i = 1; i <= 3; i++) a.Send(Frame(i));
        Assert.AreEqual("1", string.Join(" ", await ReadSound(b, 1)));
        for (short i = 7; i <= 9; i++) b.Send(Frame(i));
        Assert.AreEqual(expected, string.Join(" ", await ReadSound(a, 3)));
    }

    [TestMethod]
    public async Task DTMFは押し終わりに一度だけ届く()
    {
        await using var a = await Open();
        await using var b = await Open();
        a.Configure(Parameters(b.LocalEndPoint, send: Key(3)));
        b.Configure(Parameters(a.LocalEndPoint, receive: Key(3)));
        await a.SendDtmfAsync('#', TestContext.CancellationToken);
        await a.SendDtmfAsync('5', TestContext.CancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        Assert.AreEqual(new DtmfEvent('#', TimeSpan.FromMilliseconds(100)), await b.Dtmf.ReadAsync(timeout.Token));
        Assert.AreEqual(new DtmfEvent('5', TimeSpan.FromMilliseconds(100)), await b.Dtmf.ReadAsync(timeout.Token));
        await Task.Delay(100, TestContext.CancellationToken);
        Assert.IsFalse(b.Dtmf.TryRead(out _));
    }

    [TestMethod]
    public async Task DTMFの長さはtelephone_eventの時計で数える()
    {
        await using var a = await Open();
        using var r = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        r.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        a.Configure(Parameters((IPEndPoint)r.LocalEndPoint!) with { DtmfClockRate = 16000 });
        await a.SendDtmfAsync('7', TestContext.CancellationToken);
        var buffer = new byte[2048];
        while (true)
        {
            var n = await r.ReceiveAsync(buffer, TestContext.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(3), TestContext.CancellationToken);
            Assert.IsTrue(RtpPacket.TryRead(buffer.AsSpan(0, n), out var header, out var range));
            var payload = buffer.AsSpan(0, n)[range];
            if (header.PayloadType != DtmfPayloadType || (payload[1] & 0x80) == 0) continue;
            // 5 枚 × 20 ms を 16000 の時計で
            Assert.AreEqual(1600, BinaryPrimitives.ReadUInt16BigEndian(payload[2..]));
            return;
        }
    }

    [TestMethod]
    public async Task 保留から戻った最初のパケットにmarkerを立てる()
    {
        await using var a = await Open();
        using var r = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        r.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var codec = new TestCodec();
        var remote = (IPEndPoint)r.LocalEndPoint!;
        var buffer = new byte[2048];
        async Task<bool> NextMarker()
        {
            var n = await r.ReceiveAsync(buffer, TestContext.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(3), TestContext.CancellationToken);
            Assert.IsTrue(RtpPacket.TryRead(buffer.AsSpan(0, n), out var header, out _));
            return header.Marker;
        }
        a.Configure(Parameters(remote, codec));
        a.Send(Frame(1));
        a.Send(Frame(2));
        Assert.IsTrue(await NextMarker());
        Assert.IsFalse(await NextMarker());
        a.Configure(Parameters(remote, codec) with { Direction = RtpDirection.Inactive });
        a.Send(Frame(3));
        a.Configure(Parameters(remote, codec));
        a.Send(Frame(4));
        Assert.IsTrue(await NextMarker());
    }

    [TestMethod]
    public async Task 送り先が変わればSSRCを替え同じ送り先なら替えない()
    {
        await using var a = await Open();
        using var r1 = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        using var r2 = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        r1.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        r2.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var codec = new TestCodec();
        var buffer = new byte[2048];
        async Task<uint> NextSsrc(Socket r, short value)
        {
            a.Send(Frame(value));
            var n = await r.ReceiveAsync(buffer, TestContext.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(3), TestContext.CancellationToken);
            Assert.IsTrue(RtpPacket.TryRead(buffer.AsSpan(0, n), out var header, out _));
            return header.Ssrc;
        }
        a.Configure(Parameters((IPEndPoint)r1.LocalEndPoint!, codec));
        var first = await NextSsrc(r1, 1);
        a.Configure(Parameters((IPEndPoint)r1.LocalEndPoint!, codec));
        Assert.AreEqual(first, await NextSsrc(r1, 2));
        a.Configure(Parameters((IPEndPoint)r2.LocalEndPoint!, codec));
        Assert.AreNotEqual(first, await NextSsrc(r2, 3));
    }

    [TestMethod]
    public async Task 読めないパケットは埋めて続ける()
    {
        await using var b = await Open();
        using var a = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        a.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        b.Configure(Parameters((IPEndPoint)a.LocalEndPoint!));
        void SendRaw(ushort seq, byte[] payload)
        {
            var packet = new byte[RtpPacket.HeaderLength + payload.Length];
            RtpPacket.Write(packet, new RtpHeader(false, PayloadType, seq, seq * 160u, 1));
            payload.CopyTo(packet, RtpPacket.HeaderLength);
            a.SendTo(packet, b.LocalEndPoint);
        }
        SendRaw(1, [0, 1]);
        SendRaw(2, [0, 2, 0]);
        SendRaw(3, [0, 3]);
        Assert.AreEqual("1 -1 3", string.Join(" ", await ReadSound(b, 3)));
    }

    [TestMethod]
    public async Task コーデックを替えたら前のものを捨てる()
    {
        var first = new TestCodec();
        var second = new TestCodec();
        var session = await Open();
        var remote = new IPEndPoint(IPAddress.Loopback, 9);
        session.Configure(Parameters(remote, first));
        session.Configure(Parameters(remote, first));
        Assert.AreEqual(0, first.Disposed);
        session.Configure(Parameters(remote, second));
        Assert.AreEqual(1, first.Disposed);
        await session.DisposeAsync();
        Assert.AreEqual(1, second.Disposed);
    }

    [TestMethod]
    public async Task 鍵が壊れていれば前の設定のまま()
    {
        var first = new TestCodec();
        await using var session = await Open();
        var remote = new IPEndPoint(IPAddress.Loopback, 9);
        session.Configure(Parameters(remote, first, send: Key(1)));
        var broken = new SrtpKey(new byte[15], new byte[14]);
        Assert.ThrowsExactly<ArgumentException>(() => session.Configure(Parameters(remote, new TestCodec(), send: Key(2), receive: broken)));
        Assert.AreEqual(0, first.Disposed);
        session.Send(Frame(1));
    }

    [TestMethod]
    public async Task 範囲の偶数のポートを使い_無くなれば断る()
    {
        var factory = new RtpSessionFactory(22011, 22014);
        await using var a = await factory.OpenAsync(IPAddress.Any, TestContext.CancellationToken);
        await using var b = await factory.OpenAsync(IPAddress.Any, TestContext.CancellationToken);
        Assert.AreSequenceEqual(new[] { 22012, 22014 }, new[] { a.LocalEndPoint.Port, b.LocalEndPoint.Port }.Order());
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => factory.OpenAsync(IPAddress.Any, TestContext.CancellationToken).AsTask());
    }

    [TestMethod]
    public async Task 遅れて届いたSRTPでは送り先を替えない()
    {
        await using var b = await Open();
        b.Configure(Parameters(new IPEndPoint(IPAddress.Loopback, 9), send: Key(5), receive: Key(5)));
        using var sender = new SrtpContext(Key(5));
        byte[] Packet(ushort seq)
        {
            var packet = new byte[RtpPacket.HeaderLength + 160 + 10];
            RtpPacket.Write(packet, new RtpHeader(false, PayloadType, seq, seq * 160u, 7));
            return packet[..sender.Protect(packet, RtpPacket.HeaderLength + 160)];
        }
        var (older, newer) = (Packet(1), Packet(2));
        using var x = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        using var y = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        x.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        y.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        // いちばん新しいものは x から。遅れた 1 つ目を y から流し込んでも、送り先は x のまま
        x.SendTo(newer, b.LocalEndPoint);
        await Task.Delay(200, TestContext.CancellationToken);
        y.SendTo(older, b.LocalEndPoint);
        await Task.Delay(200, TestContext.CancellationToken);
        b.Send(Frame(1));
        Assert.IsTrue(x.Poll(TimeSpan.FromSeconds(3), SelectMode.SelectRead));
        Assert.IsFalse(y.Poll(TimeSpan.FromMilliseconds(300), SelectMode.SelectRead));
    }
}
