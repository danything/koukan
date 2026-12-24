using System.Buffers.Binary;
using System.Net;

namespace Koukan.Dhcp;

/// <summary>
/// 受けた住所と経路を rtnetlink で NIC に付ける (CAP_NET_ADMIN が要る)。住所の寿命は期限にする (koukan が落ちても、期限で消える)。
/// 経路はノードの main の表に入れず、koukan の表 (<see cref="Table"/>) に入れ、受けた住所から出るものと、この NIC に縛ったもの (DHCP のユニキャスト) だけをその表で引く (規則を 2 つ足す)。
/// 表に無い宛先は届かないことにする (網の住所のパケットを LAN へ出さない)。住所にも接続の経路を作らせない (IFA_F_NOPREFIXROUTE。サブネットの経路も koukan の表に入れる)。網が何を渡しても、ノードのほかの通信の行き先は変わらない。
/// 既定経路は作らない (option 121 に 0.0.0.0/0 があっても外す)。121 が無ければ、SIP サーバへの /32 を option 3 のルーター経由で作る
/// </summary>
public sealed class NetlinkHost : IDhcpHost, IDisposable
{
    /// <summary>koukan の経路の表と、それを引く規則の優先度 (local と Cilium の規則の後、main の 32766 の前)</summary>
    public const byte Table = 231;

    /// <summary>koukan が付けた住所の目印 (IFA_PROTO、Linux 5.18 から)。前に落ちたときの残りも、これだけで見分ける。カーネルが使うのは 3 まで</summary>
    const byte AddressProto = Table;
    const uint RulePriority = 1000;

    const ushort NlmsgError = 2, NlmsgDone = 3;
    const ushort RtmNewAddr = 20, RtmDelAddr = 21, RtmGetAddr = 22, RtmNewRoute = 24, RtmDelRoute = 25, RtmGetRoute = 26;
    const ushort RtmNewRule = 32, RtmDelRule = 33, RtmGetRule = 34;
    const ushort NlmFRequest = 1, NlmFAck = 4, NlmFDump = 0x300, NlmFReplace = 0x100, NlmFExcl = 0x200, NlmFCreate = 0x400;
    const ushort IfaAddress = 1, IfaLocal = 2, IfaBroadcast = 4, IfaCacheinfo = 6, IfaFlags = 8, IfaProto = 11;
    const uint IfaFNoPrefixRoute = 0x200;
    const ushort RtaDst = 1, RtaOif = 4, RtaGateway = 5, FraSrc = 2, FraPriority = 6, FraOifname = 17;
    const byte RtprotDhcp = 16, RtScopeUniverse = 0, RtScopeLink = 253, RtnUnicast = 1, RtnUnreachable = 7, FrActToTbl = 1;
    const int Esrch = 3, Eaddrnotavail = 99, Enoent = 2, Eexist = 17;

    readonly int fd;
    readonly string name;
    readonly int index;
    uint seq;

    public NetlinkHost(string interfaceName, int interfaceIndex)
    {
        name = interfaceName;
        index = interfaceIndex;
        fd = Libc.Socket(Libc.AfNetlink, Libc.SockRaw | Libc.SockCloexec, 0);
        if (fd < 0) throw Libc.Error("netlink のソケットを開くの");
    }

    /// <summary>koukan が付けたもの (表の経路・規則と、この NIC の目印の付いた住所) を全部外す。前に落ちたときの残りも</summary>
    public ValueTask FlushAsync(CancellationToken ct)
    {
        foreach (var r in Owned(RtmGetRoute)) Delete(RtmDelRoute, r);
        foreach (var r in Owned(RtmGetRule)) Delete(RtmDelRule, r);
        foreach (var a in OwnedAddresses()) Delete(RtmDelAddr, a);
        return ValueTask.CompletedTask;
    }

    public ValueTask ApplyAsync(DhcpLease? previous, DhcpLease lease, CancellationToken ct)
    {
        Run(RtmNewAddr, NlmFCreate | NlmFReplace, AddressMessage(lease, (uint)Math.Min(lease.LeaseTime.TotalSeconds, uint.MaxValue - 1)));
        Add(RtmNewRule, RuleMessage(FraSrc, lease.Address.GetAddressBytes(), 32));
        Add(RtmNewRule, RuleMessage(FraOifname, [.. System.Text.Encoding.ASCII.GetBytes(name), 0], 0));
        Add(RtmNewRoute, UnreachableMessage());
        var routes = Routes(lease);
        if (previous is not null)
            foreach (var old in Routes(previous).Except(routes)) Delete(RtmDelRoute, RouteMessage(old));
        foreach (var r in routes) Add(RtmNewRoute, RouteMessage(r));
        return ValueTask.CompletedTask;
    }

    public ValueTask RemoveAsync(DhcpLease lease, CancellationToken ct) => FlushAsync(ct);

    /// <summary>付ける経路。サブネット (リンクの上) と、121 の経路 (既定経路は外す)。121 が無いか既定経路だけなら、SIP サーバへの /32 (サブネットの外のものだけ)</summary>
    internal static List<DhcpRoute> Routes(DhcpLease lease)
    {
        List<DhcpRoute> subnet = lease.PrefixLength is > 0 and < 32 ? [new(Network(lease.Address, lease.PrefixLength), lease.PrefixLength, IPAddress.Any)] : [];
        var routes = lease.Routes.Where(r => r.PrefixLength > 0).ToList();
        if (routes.Count > 0) return [.. subnet, .. routes];
        // 121 が既定経路だけなら、そのゲートウェイを使う (121 があれば option 3 は見ない。RFC 3442)
        var router = lease.Routes.Count > 0 ? lease.Routes[0].Gateway : lease.Router;
        if (router is null || router.Equals(IPAddress.Any)) return subnet;
        return [.. subnet, .. lease.SipServers.Where(s => !Network(s, lease.PrefixLength).Equals(Network(lease.Address, lease.PrefixLength))).Select(s => new DhcpRoute(s, 32, router))];
    }

    /// <summary>幅 <paramref name="prefix"/> より下のビットを 0 にした住所</summary>
    internal static IPAddress Network(IPAddress a, int prefix)
    {
        var mask = prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, BinaryPrimitives.ReadUInt32BigEndian(a.GetAddressBytes()) & mask);
        return new IPAddress(bytes);
    }

    /// <summary>ifaddrmsg と属性。接続の経路は作らせず、寿命 (秒) を IFA_CACHEINFO で付ける</summary>
    byte[] AddressMessage(DhcpLease lease, uint lifetime)
    {
        var prefix = lease.PrefixLength;
        var w = new Writer();
        w.Bytes([Libc.AfInet, (byte)prefix, 0, RtScopeUniverse]);
        w.Int(index);
        w.Attr(IfaLocal, lease.Address.GetAddressBytes());
        w.Attr(IfaAddress, lease.Address.GetAddressBytes());
        if (prefix < 31)
        {
            var b = BinaryPrimitives.ReadUInt32BigEndian(lease.Address.GetAddressBytes()) | ~(uint.MaxValue << (32 - prefix));
            var bytes = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, b);
            w.Attr(IfaBroadcast, bytes);
        }
        w.Attr(IfaFlags, U32(IfaFNoPrefixRoute));
        w.Attr(IfaProto, [AddressProto]);
        var info = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(info, lifetime);
        BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(4), lifetime);
        w.Attr(IfaCacheinfo, info);
        return w.ToArray();
    }

    /// <summary>rtmsg と属性 (koukan の表、proto dhcp)。ゲートウェイが 0.0.0.0 ならリンクの上</summary>
    byte[] RouteMessage(DhcpRoute r)
    {
        var onLink = r.Gateway.Equals(IPAddress.Any);
        var w = new Writer();
        w.Bytes([Libc.AfInet, (byte)r.PrefixLength, 0, 0, Table, RtprotDhcp, onLink ? RtScopeLink : RtScopeUniverse, RtnUnicast]);
        w.Int(0);
        w.Attr(RtaDst, r.Destination.GetAddressBytes());
        if (!onLink) w.Attr(RtaGateway, r.Gateway.GetAddressBytes());
        w.Attr(RtaOif, U32((uint)index));
        return w.ToArray();
    }

    /// <summary>koukan の表の既定経路 (届かない)</summary>
    static byte[] UnreachableMessage()
    {
        var w = new Writer();
        w.Bytes([Libc.AfInet, 0, 0, 0, Table, RtprotDhcp, RtScopeUniverse, RtnUnreachable]);
        w.Int(0);
        return w.ToArray();
    }

    /// <summary>fib_rule_hdr と属性 (送り元か出る NIC の 1 つ)。当たれば koukan の表を引く</summary>
    static byte[] RuleMessage(ushort match, byte[] value, byte sourceLength)
    {
        var w = new Writer();
        w.Bytes([Libc.AfInet, 0, sourceLength, 0, Table, 0, 0, FrActToTbl]);
        w.Int(0);
        w.Attr(match, value);
        w.Attr(FraPriority, U32(RulePriority));
        return w.ToArray();
    }

    static byte[] U32(uint v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        return b;
    }

    /// <summary>koukan の表の経路か規則 (rtmsg と fib_rule_hdr はどちらも 5 バイト目が表)。消すときはそのまま返す</summary>
    internal List<byte[]> OwnedRoutes() => Owned(RtmGetRoute);

    List<byte[]> Owned(ushort get) => [.. Dump(get, [Libc.AfInet, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]).Where(b => b.Length >= 12 && b[4] == Table)];

    /// <summary>この NIC の、koukan が付けた IPv4 の住所</summary>
    List<byte[]> OwnedAddresses() =>
        [.. Dump(RtmGetAddr, [Libc.AfInet, 0, 0, 0, 0, 0, 0, 0]).Where(b => b.Length >= 8 && BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(4)) == index
            && Attrs(b[8..]).Any(a => a is { Type: IfaProto, Value: [AddressProto] }))];

    /// <summary>dump の答えの本文の並び</summary>
    List<byte[]> Dump(ushort type, byte[] header)
    {
        var found = new List<byte[]>();
        var request = Send(type, NlmFDump, header);
        var buffer = new byte[65536];
        while (true)
        {
            var n = Receive(buffer);
            foreach (var (t, s, body) in Messages(buffer.AsSpan(0, n).ToArray()))
            {
                if (s != request) continue;
                if (t == NlmsgDone) return found;
                if (t == NlmsgError && BinaryPrimitives.ReadInt32LittleEndian(body) is var e and < 0) throw new IOException($"netlink の一覧を取れません (errno {-e})");
                if (t == type - 2) found.Add(body);
            }
        }
    }

    void Run(ushort type, ushort flags, byte[] body)
    {
        if (Ack(Send(type, (ushort)(flags | NlmFAck), body)) is var e and not 0) throw new IOException($"netlink の {type} に失敗しました (errno {e})");
    }

    /// <summary>足す。もうあるもの (EEXIST) は気にしない。ほかの持ち主のものは書き換えない</summary>
    void Add(ushort type, byte[] body)
    {
        if (Ack(Send(type, NlmFCreate | NlmFExcl | NlmFAck, body)) is var e and not (0 or Eexist)) throw new IOException($"netlink の {type} に失敗しました (errno {e})");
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
