using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Koukan.Dhcp.Tests;

[TestClass]
public sealed class DhcpMessageTests
{
    static readonly byte[] Mac = [0x02, 0x00, 0x5e, 0x00, 0x53, 0x01];

    [TestMethod]
    public void 書いて読み直し_長いオプションは分けてつなぐ()
    {
        var big = Enumerable.Range(0, 300).Select(i => (byte)i).ToArray();
        var m = new DhcpMessage
        {
            TransactionId = 0x12345678,
            Seconds = 3,
            Broadcast = true,
            ClientAddress = IPAddress.Parse("192.0.2.2"),
            HardwareAddress = Mac,
            Options = [(DhcpOption.MessageType, [3]), (200, big)],
        };
        var bytes = m.Encode();
        Assert.IsGreaterThanOrEqualTo(300, bytes.Length);
        var back = DhcpMessage.Parse(bytes)!;
        Assert.AreEqual(0x12345678u, back.TransactionId);
        Assert.AreEqual((ushort)3, back.Seconds);
        Assert.IsTrue(back.Broadcast);
        Assert.AreEqual(IPAddress.Parse("192.0.2.2"), back.ClientAddress);
        Assert.AreSequenceEqual(Mac, back.HardwareAddress);
        Assert.AreEqual(DhcpMessageType.Request, back.Type);
        Assert.AreSequenceEqual(big, back.Get(200));
    }

    [TestMethod]
    public void overloadならfileの中も読む()
    {
        var b = new DhcpMessage { Op = 2, HardwareAddress = Mac, Options = [(DhcpOption.MessageType, [5]), (DhcpOption.Overload, [1])] }.Encode();
        // file (108 から 128 バイト) に option 51
        byte[] inFile = [DhcpOption.LeaseTime, 4, 0, 0, 0x0e, 0x10, DhcpOption.End];
        inFile.CopyTo(b, 108);
        var m = DhcpMessage.Parse(b)!;
        Assert.AreEqual(3600u, BinaryPrimitives.ReadUInt32BigEndian(m.Get(DhcpOption.LeaseTime)));
    }

    [TestMethod]
    public void 壊れたものは読まない()
    {
        var good = new DhcpMessage { HardwareAddress = Mac, Options = [(DhcpOption.MessageType, [1])] }.Encode();
        Assert.IsNull(DhcpMessage.Parse(good.AsSpan(0, 200)));
        var badCookie = (byte[])good.Clone();
        badCookie[236] = 0;
        Assert.IsNull(DhcpMessage.Parse(badCookie));
        // オプションの長さがはみ出す
        var overrun = good[..244];
        overrun[240] = 53;
        overrun[241] = 10;
        Assert.IsNull(DhcpMessage.Parse(overrun));
    }

    [TestMethod]
    public void SIPサーバはIPv4の住所だけ読む()
    {
        Assert.AreSequenceEqual(new[] { IPAddress.Parse("192.0.2.9"), IPAddress.Parse("192.0.2.10") }, DhcpLease.ParseSipServers([1, 192, 0, 2, 9, 192, 0, 2, 10]).ToArray());
        // ドメイン名の形 (先頭が 0) は網が使わないので読まない
        Assert.IsEmpty(DhcpLease.ParseSipServers([0, 7, .. "example"u8, 3, .. "com"u8, 0]));
    }

    [TestMethod]
    public void 経路を読む()
    {
        var routes = DhcpLease.ParseRoutes([0, 192, 0, 2, 1, 16, 198, 51, 192, 0, 2, 1, 32, 203, 0, 113, 7, 0, 0, 0, 0])!;
        Assert.AreEqual(new DhcpRoute(IPAddress.Any, 0, IPAddress.Parse("192.0.2.1")), routes[0]);
        Assert.AreEqual(new DhcpRoute(IPAddress.Parse("198.51.0.0"), 16, IPAddress.Parse("192.0.2.1")), routes[1]);
        Assert.AreEqual(new DhcpRoute(IPAddress.Parse("203.0.113.7"), 32, IPAddress.Any), routes[2]);
        Assert.IsNull(DhcpLease.ParseRoutes([24, 198, 51]));
        Assert.IsNull(DhcpLease.ParseRoutes([33, 0, 0, 0, 0, 0, 0, 0, 0]));
    }

    [TestMethod]
    public void NTTのoption125を読む()
    {
        var ntt = FakeDhcpServer.NttOption("0300000000", "ngn.test");
        // ほかの企業番号の中身は読まない
        byte[] other = [0, 0, 0, 9, 4, 202, 2, (byte)'9', (byte)'9'];
        var (number, domain) = DhcpLease.ParseNtt([.. other, .. ntt]);
        Assert.AreEqual("0300000000", number);
        Assert.AreEqual("ngn.test", domain);
    }

    [TestMethod]
    public void T1とT2がおかしければ既定にする()
    {
        static byte[] Be(uint v)
        {
            var b = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, v);
            return b;
        }
        var ack = new DhcpMessage
        {
            Op = 2,
            YourAddress = IPAddress.Parse("192.0.2.2"),
            HardwareAddress = Mac,
            Options = [(DhcpOption.MessageType, [5]), (DhcpOption.ServerId, [192, 0, 2, 1]), (DhcpOption.LeaseTime, Be(14400)),
                (DhcpOption.RenewalTime, Be(20000)), (DhcpOption.SubnetMask, [255, 255, 255, 252])],
        };
        var lease = DhcpLease.From(ack)!;
        Assert.AreEqual(TimeSpan.FromSeconds(7200), lease.Renew);
        Assert.AreEqual(TimeSpan.FromSeconds(12600), lease.Rebind);
        Assert.AreEqual(30, lease.PrefixLength);
        // T1 が 0 でも 30 秒は空ける (T2 はそのまま。T2 より後になるなら両方とも既定)
        ack.Options[3] = (DhcpOption.RenewalTime, Be(0));
        ack.Options.Add((DhcpOption.RebindingTime, Be(100)));
        lease = DhcpLease.From(ack)!;
        Assert.AreEqual((TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(100)), (lease.Renew, lease.Rebind));
        ack.Options[^1] = (DhcpOption.RebindingTime, Be(10));
        lease = DhcpLease.From(ack)!;
        Assert.AreEqual((TimeSpan.FromSeconds(7200), TimeSpan.FromSeconds(12600)), (lease.Renew, lease.Rebind));
        // 期限 0 は 60 秒にする
        ack.Options[2] = (DhcpOption.LeaseTime, Be(0));
        Assert.AreEqual(TimeSpan.FromSeconds(60), DhcpLease.From(ack)!.LeaseTime);
        Assert.IsNull(DhcpLease.From(new DhcpMessage { Op = 2, HardwareAddress = Mac, YourAddress = IPAddress.Parse("192.0.2.2") }));
    }

    /// <summary>フィルタは AF_PACKET でなくても付くので、権限の要らない AF_UNIX で流して見る</summary>
    [TestMethod]
    public void フィルタはUDPの68番宛てだけを通す()
    {
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        using var receiver = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
        using var sender = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
        receiver.Bind(new UnixDomainSocketEndPoint(path));
        sender.Connect(new UnixDomainSocketEndPoint(path));
        Assert.AreEqual(0, Libc.AttachFilter((int)receiver.Handle, LinuxDhcpTransport.DhcpOnly));

        var reply = LinuxDhcpTransport.Frame(IPAddress.Any, IPAddress.Broadcast, [1, 2, 3, 4]);
        reply[22] = 0;
        reply[23] = 68;
        byte[] With(int at, byte value)
        {
            var f = reply.ToArray();
            f[at] = value;
            return f;
        }
        sender.Send(With(23, 69)); // ほかのポート (RTP など)
        sender.Send(With(9, 6)); // TCP
        sender.Send(With(6, 0x20)); // 断片の初め
        sender.Send(With(7, 1)); // 断片の続き
        sender.Send(reply);
        // IP の頭に 4 バイトのオプションがある
        byte[] options = [0x46, .. reply[1..20], 1, 1, 1, 1, .. reply[20..]];
        sender.Send(options);

        var buffer = new byte[256];
        Assert.AreSequenceEqual(reply, buffer[..receiver.Receive(buffer)]);
        Assert.AreSequenceEqual(options, buffer[..receiver.Receive(buffer)]);
        Assert.AreEqual(0, receiver.Available);
        File.Delete(path);
    }

    [TestMethod]
    public void IPとUDPの頭を付けて外す()
    {
        var payload = new DhcpMessage { Op = 2, TransactionId = 7, HardwareAddress = Mac, Options = [(DhcpOption.MessageType, [2])] }.Encode();
        var frame = LinuxDhcpTransport.Frame(IPAddress.Any, IPAddress.Broadcast, payload);
        // IP の頭の検査和を足し直すと 0xffff
        uint sum = 0;
        for (var i = 0; i < 20; i += 2) sum += (uint)(frame[i] << 8 | frame[i + 1]);
        while (sum >> 16 != 0) sum = (sum & 0xffff) + (sum >> 16);
        Assert.AreEqual(0xffffu, sum);
        // 送るのは 68 から 67。答えは 67 から 68 なので、宛先のポートを替えて読む
        frame[22] = 0;
        frame[23] = 68;
        Assert.AreEqual(7u, LinuxDhcpTransport.Unframe(frame)!.TransactionId);
        // 断片は読まない
        frame[6] = 0x20;
        Assert.IsNull(LinuxDhcpTransport.Unframe(frame));
        Assert.AreSequenceEqual(Mac, LinuxDhcpTransport.ParseMac("02:00:5e:00:53:01\n"));
    }

    [TestMethod]
    public void 既定経路は作らない()
    {
        var lease = new DhcpLease(IPAddress.Parse("192.0.2.2"), 30, IPAddress.Parse("192.0.2.1"), TimeSpan.FromHours(4), TimeSpan.FromHours(2), TimeSpan.FromHours(3),
            IPAddress.Parse("192.0.2.1"), [new(IPAddress.Any, 0, IPAddress.Parse("192.0.2.1")), new(IPAddress.Parse("198.51.100.0"), 24, IPAddress.Parse("192.0.2.1"))],
            [IPAddress.Parse("203.0.113.9")], null, null);
        // サブネットはリンクの上 (住所に接続の経路を作らせないので、koukan の表に入れる)
        var subnet = new DhcpRoute(IPAddress.Parse("192.0.2.0"), 30, IPAddress.Any);
        Assert.AreSequenceEqual(new[] { subnet, new DhcpRoute(IPAddress.Parse("198.51.100.0"), 24, IPAddress.Parse("192.0.2.1")) }, NetlinkHost.Routes(lease));
        // 121 が無ければ、SIP サーバへの /32 をルーター経由で
        Assert.AreEqual(new DhcpRoute(IPAddress.Parse("203.0.113.9"), 32, IPAddress.Parse("192.0.2.1")), NetlinkHost.Routes(lease with { Routes = [] })[1]);
        // 121 が既定経路だけなら、そのゲートウェイで (option 3 は見ない)
        var onlyDefault = lease with { Router = null, Routes = [new(IPAddress.Any, 0, IPAddress.Parse("192.0.2.3"))] };
        Assert.AreEqual(new DhcpRoute(IPAddress.Parse("203.0.113.9"), 32, IPAddress.Parse("192.0.2.3")), NetlinkHost.Routes(onlyDefault)[1]);
        // 121 の宛先の幅より下のビットは落とす
        Assert.AreEqual(IPAddress.Parse("10.128.0.0"), DhcpLease.ParseRoutes([9, 10, 255, 192, 0, 2, 1])!.Single().Destination);
    }

    [TestMethod]
    public void netlinkのメッセージと属性を読む()
    {
        // 長さ 20 の NLMSG_ERROR (errno 0) と、属性 2 つ (片方は 4 バイトにそろえる詰め物つき)
        byte[] m = [20, 0, 0, 0, 2, 0, 0, 0, 5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        var (type, seq, body) = NetlinkHost.Messages(m).Single();
        Assert.AreEqual((ushort)2, type);
        Assert.AreEqual(5u, seq);
        Assert.HasCount(4, body);
        byte[] attrs = [5, 0, 1, 0, 9, 0, 0, 0, 8, 0, 2, 0, 1, 2, 3, 4];
        var list = NetlinkHost.Attrs(attrs).ToList();
        Assert.AreSequenceEqual(new byte[] { 9 }, list[0].Value);
        Assert.AreSequenceEqual(new byte[] { 1, 2, 3, 4 }, list[1].Value);
    }
}
