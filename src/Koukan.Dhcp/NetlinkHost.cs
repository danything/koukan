using System.Buffers.Binary;
using System.Net;

namespace Koukan.Dhcp;

/// <summary>
/// 受けた住所と経路を rtnetlink で NIC に付ける (CAP_NET_ADMIN が要る)。住所の寿命は期限にする (koukan が落ちても、期限で消える)。
/// 既定経路は作らない (option 121 に 0.0.0.0/0 があっても外す)。121 が無ければ、SIP サーバへの /32 を option 3 のルーター経由で作る
/// </summary>
public sealed class NetlinkHost : IDhcpHost, IDisposable
{
    const ushort NlmsgError = 2, NlmsgDone = 3;
    const ushort RtmNewAddr = 20, RtmDelAddr = 21, RtmGetAddr = 22, RtmNewRoute = 24, RtmDelRoute = 25;
    const ushort NlmFRequest = 1, NlmFAck = 4, NlmFDump = 0x300, NlmFReplace = 0x100, NlmFCreate = 0x400;
    const ushort IfaAddress = 1, IfaLocal = 2, IfaBroadcast = 4, IfaCacheinfo = 6;
    const ushort RtaDst = 1, RtaOif = 4, RtaGateway = 5;
    const byte RtTableMain = 254, RtprotDhcp = 16, RtScopeUniverse = 0, RtScopeLink = 253, RtnUnicast = 1;
    const int Esrch = 3, Eaddrnotavail = 99, Enoent = 2;

    readonly int fd;
    readonly int index;
    uint seq;

    public NetlinkHost(int interfaceIndex)
    {
        index = interfaceIndex;
        fd = Libc.Socket(Libc.AfNetlink, Libc.SockRaw | Libc.SockCloexec, 0);
        if (fd < 0) throw Libc.Error("netlink のソケットを開くの");
    }

    public ValueTask FlushAsync(CancellationToken ct)
    {
        foreach (var (address, prefix) in Addresses()) Delete(RtmDelAddr, AddressMessage(address, prefix, null, 0));
        return ValueTask.CompletedTask;
    }

    public ValueTask ApplyAsync(DhcpLease? previous, DhcpLease lease, CancellationToken ct)
    {
        Run(RtmNewAddr, NlmFCreate | NlmFReplace, AddressMessage(lease.Address, lease.PrefixLength, lease, (uint)Math.Min(lease.LeaseTime.TotalSeconds, uint.MaxValue - 1)));
        var routes = Routes(lease);
        if (previous is not null)
            foreach (var old in Routes(previous).Except(routes)) Delete(RtmDelRoute, RouteMessage(old));
        foreach (var r in routes) Run(RtmNewRoute, NlmFCreate | NlmFReplace, RouteMessage(r));
        return ValueTask.CompletedTask;
    }

    public ValueTask RemoveAsync(DhcpLease lease, CancellationToken ct)
    {
        foreach (var r in Routes(lease)) Delete(RtmDelRoute, RouteMessage(r));
        Delete(RtmDelAddr, AddressMessage(lease.Address, lease.PrefixLength, null, 0));
        return ValueTask.CompletedTask;
    }

    /// <summary>付ける経路。既定経路は外す。121 が無いか既定経路だけなら、SIP サーバへの /32 (同じサブネットの外のものだけ)</summary>
    internal static List<DhcpRoute> Routes(DhcpLease lease)
    {
        var routes = lease.Routes.Where(r => r.PrefixLength > 0).ToList();
        if (routes.Count > 0) return routes;
        // 121 が既定経路だけなら、そのゲートウェイを使う (121 があれば option 3 は見ない。RFC 3442)
        var router = lease.Routes.Count > 0 ? lease.Routes[0].Gateway : lease.Router;
        if (router is null || router.Equals(IPAddress.Any)) return [];
        return [.. lease.SipServers.Where(s => !InSubnet(s, lease.Address, lease.PrefixLength)).Select(s => new DhcpRoute(s, 32, router))];
    }

    static bool InSubnet(IPAddress a, IPAddress b, int prefix)
    {
        var mask = prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
        return (BinaryPrimitives.ReadUInt32BigEndian(a.GetAddressBytes()) & mask) == (BinaryPrimitives.ReadUInt32BigEndian(b.GetAddressBytes()) & mask);
    }

    /// <summary>ifaddrmsg と属性。寿命 (秒) が 0 でなければ IFA_CACHEINFO で付ける</summary>
    internal byte[] AddressMessage(IPAddress address, int prefix, DhcpLease? lease, uint lifetime)
    {
        var w = new Writer();
        w.Bytes([Libc.AfInet, (byte)prefix, 0, RtScopeUniverse]);
        w.Int(index);
        w.Attr(IfaLocal, address.GetAddressBytes());
        w.Attr(IfaAddress, address.GetAddressBytes());
        if (lease is not null && prefix < 31)
        {
            var b = BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes()) | ~(uint.MaxValue << (32 - prefix));
            var bytes = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, b);
            w.Attr(IfaBroadcast, bytes);
        }
        if (lifetime > 0)
        {
            var info = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(info, lifetime);
            BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(4), lifetime);
            w.Attr(IfaCacheinfo, info);
        }
        return w.ToArray();
    }

    /// <summary>rtmsg と属性 (main の表、proto dhcp)。ゲートウェイが 0.0.0.0 ならリンクの上</summary>
    internal byte[] RouteMessage(DhcpRoute r)
    {
        var onLink = r.Gateway.Equals(IPAddress.Any);
        var w = new Writer();
        w.Bytes([Libc.AfInet, (byte)r.PrefixLength, 0, 0, RtTableMain, RtprotDhcp, onLink ? RtScopeLink : RtScopeUniverse, RtnUnicast]);
        w.Int(0);
        w.Attr(RtaDst, r.Destination.GetAddressBytes());
        if (!onLink) w.Attr(RtaGateway, r.Gateway.GetAddressBytes());
        var oif = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(oif, index);
        w.Attr(RtaOif, oif);
        return w.ToArray();
    }

    /// <summary>この NIC の IPv4 の住所 (RTM_GETADDR の dump)</summary>
    List<(IPAddress, int)> Addresses()
    {
        var found = new List<(IPAddress, int)>();
        var request = Send(RtmGetAddr, NlmFDump, [Libc.AfInet, 0, 0, 0, 0, 0, 0, 0]);
        var buffer = new byte[32768];
        while (true)
        {
            var n = Receive(buffer);
            foreach (var (type, s, body) in Messages(buffer.AsSpan(0, n).ToArray()))
            {
                if (s != request) continue;
                if (type == NlmsgDone) return found;
                if (type == NlmsgError && BinaryPrimitives.ReadInt32LittleEndian(body) is var e and < 0) throw new IOException($"住所の一覧を取れません (errno {-e})");
                if (type != RtmNewAddr || body.Length < 8 || BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4)) != index) continue;
                byte[]? local = null, addr = null;
                foreach (var (t, v) in Attrs(body.AsSpan(8).ToArray()))
                {
                    if (t == IfaLocal && v.Length == 4) local = v;
                    if (t == IfaAddress && v.Length == 4) addr = v;
                }
                if ((local ?? addr) is { } a) found.Add((new IPAddress(a), body[1]));
            }
        }
    }

    void Run(ushort type, ushort flags, byte[] body)
    {
        if (Ack(Send(type, (ushort)(flags | NlmFAck), body)) is var e and not 0) throw new IOException($"netlink の {type} に失敗しました (errno {e})");
    }

    /// <summary>消す。無いもの (ESRCH・EADDRNOTAVAIL・ENOENT) は気にしない</summary>
    void Delete(ushort type, byte[] body)
    {
        if (Ack(Send(type, NlmFAck, body)) is var e and not (0 or Esrch or Eaddrnotavail or Enoent)) throw new IOException($"netlink の {type} に失敗しました (errno {e})");
    }

    uint Send(ushort type, ushort flags, byte[] body)
    {
        var s = ++seq;
        var m = new byte[16 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(m, (uint)m.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(4), type);
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(6), (ushort)(flags | NlmFRequest));
        BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(8), s);
        body.CopyTo(m, 16);
        // 宛先はカーネル (sockaddr_nl の pid 0)
        var to = new byte[12];
        BinaryPrimitives.WriteUInt16LittleEndian(to, Libc.AfNetlink);
        if (Libc.SendTo(fd, m, to) < 0) throw Libc.Error("netlink の送信");
        return s;
    }

    int Receive(byte[] buffer)
    {
        if (!Libc.WaitReadable(fd, 5000)) throw new IOException("netlink の答えが来ません");
        var n = Libc.Recv(fd, buffer);
        if (n < 0) throw Libc.Error("netlink の受信");
        return (int)n;
    }

    /// <summary>この seq の ACK (NLMSG_ERROR) の errno (正の数。0 は成功)</summary>
    int Ack(uint request)
    {
        var buffer = new byte[8192];
        while (true)
        {
            var n = Receive(buffer);
            foreach (var (type, s, body) in Messages(buffer.AsSpan(0, n).ToArray()))
                if (s == request && type == NlmsgError && body.Length >= 4) return -BinaryPrimitives.ReadInt32LittleEndian(body);
        }
    }

    internal static IEnumerable<(ushort Type, uint Seq, byte[] Body)> Messages(byte[] b)
    {
        var i = 0;
        while (i + 16 <= b.Length)
        {
            var len = (int)BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(i));
            if (len < 16 || i + len > b.Length) yield break;
            yield return (BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(i + 4)), BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(i + 8)), b[(i + 16)..(i + len)]);
            i += (len + 3) & ~3;
        }
    }

    internal static IEnumerable<(ushort Type, byte[] Value)> Attrs(byte[] b)
    {
        var i = 0;
        while (i + 4 <= b.Length)
        {
            var len = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(i));
            if (len < 4 || i + len > b.Length) yield break;
            yield return (BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(i + 2)), b[(i + 4)..(i + len)]);
            i += (len + 3) & ~3;
        }
    }

    public void Dispose() => Libc.Close(fd);

    /// <summary>netlink の本文 (4 バイトにそろえた属性)</summary>
    sealed class Writer
    {
        readonly List<byte> b = [];

        public void Bytes(ReadOnlySpan<byte> v) => b.AddRange(v);

        public void Int(int v)
        {
            Span<byte> s = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(s, v);
            b.AddRange(s);
        }

        public void Attr(ushort type, byte[] value)
        {
            Span<byte> h = stackalloc byte[4];
            BinaryPrimitives.WriteUInt16LittleEndian(h, (ushort)(4 + value.Length));
            BinaryPrimitives.WriteUInt16LittleEndian(h[2..], type);
            b.AddRange(h);
            b.AddRange(value);
            while (b.Count % 4 != 0) b.Add(0);
        }

        public byte[] ToArray() => [.. b];
    }
}
