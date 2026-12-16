using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Threading.Channels;

namespace Koukan.Dhcp.Tests;

/// <summary>タイマーと今の時刻を同じ倍で速める時計 (期限 120 秒を 0.12 秒で回す)</summary>
sealed class ScaledTime(int factor) : TimeProvider
{
    readonly DateTimeOffset start = System.GetUtcNow();

    public override DateTimeOffset GetUtcNow() => start + (System.GetUtcNow() - start) * factor;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        new Scaled(System.CreateTimer(callback, state, Scale(dueTime), Scale(period)), this);

    TimeSpan Scale(TimeSpan t) => t == Timeout.InfiniteTimeSpan ? t : t / factor;

    sealed class Scaled(ITimer inner, ScaledTime time) : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(time.Scale(dueTime), time.Scale(period));

        public void Dispose() => inner.Dispose();

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}

/// <summary>
/// 網の DHCP サーバに似せたもの。124 (企業番号 210 と MAC) が無ければ 120・121・125 を返さない。
/// 住所は 1 つだけ (/30)、SIP サーバ・経路・番号とドメインを返す。答えはブロードキャストの形 (送る側が決める)
/// </summary>
sealed class FakeDhcpServer(IPAddress address, int prefix, IPAddress server)
{
    public IPAddress SipServer { get; init; } = IPAddress.Parse("192.0.2.9");

    public uint LeaseSeconds { get; set; } = 120;

    /// <summary>何にも答えない</summary>
    public bool Silent { get; set; }

    /// <summary>ユニキャスト (延ばす REQUEST) に答えない</summary>
    public bool IgnoreUnicast { get; set; }

    /// <summary>ユニキャストを送れない (経路が無い)。送る側で SocketException</summary>
    public bool Unreachable { get; set; }

    /// <summary>延ばす REQUEST に NAK を返す</summary>
    public bool NakRenew { get; set; }

    /// <summary>受けたもの (ユニキャストか)</summary>
    public List<(DhcpMessage Message, bool Unicast)> Received { get; } = [];

    public const string Number = "0300000000";
    public const string Domain = "ngn.test";

    public DhcpMessage? Handle(DhcpMessage m, bool unicast)
    {
        lock (Received) Received.Add((m, unicast));
        if (Silent || (unicast && IgnoreUnicast)) return null;
        switch (m.Type)
        {
            case DhcpMessageType.Discover:
                return Reply(m, DhcpMessageType.Offer);
            case DhcpMessageType.Request:
                var renewing = !m.ClientAddress.Equals(IPAddress.Any);
                if (renewing && NakRenew) return Reply(m, DhcpMessageType.Nak);
                var requested = renewing ? m.ClientAddress : m.Get(DhcpOption.RequestedAddress) is { } r ? new IPAddress(r) : null;
                return address.Equals(requested) ? Reply(m, DhcpMessageType.Ack) : Reply(m, DhcpMessageType.Nak);
            default:
                return null;
        }
    }

    DhcpMessage Reply(DhcpMessage m, DhcpMessageType type)
    {
        var options = new List<(byte, byte[])> { (DhcpOption.MessageType, [(byte)type]), (DhcpOption.ServerId, server.GetAddressBytes()) };
        if (type != DhcpMessageType.Nak)
        {
            options.Add((DhcpOption.LeaseTime, Be(LeaseSeconds)));
            options.Add((DhcpOption.SubnetMask, Be(uint.MaxValue << (32 - prefix))));
            if (m.Get(DhcpOption.VendorClass) is { } vendor && vendor.AsSpan().SequenceEqual(ExpectedVendorClass(m.HardwareAddress)))
            {
                options.Add((DhcpOption.SipServers, [1, .. SipServer.GetAddressBytes()]));
                // 198.51.100.0/24 を住所の隣 (.1) 経由で
                var gateway = address.GetAddressBytes();
                gateway[3] = (byte)((gateway[3] & ~3) | 1);
                options.Add((DhcpOption.ClasslessRoutes, [24, 198, 51, 100, .. gateway]));
                options.Add((DhcpOption.VendorSpecific, NttOption(Number, Domain)));
            }
        }
        return new DhcpMessage
        {
            Op = 2,
            TransactionId = m.TransactionId,
            YourAddress = type == DhcpMessageType.Nak ? IPAddress.Any : address,
            HardwareAddress = m.HardwareAddress,
            Options = options,
        };
    }

    public static byte[] ExpectedVendorClass(byte[] mac) => [0, 0, 0, 210, 7, 6, .. mac];

    static byte[] Be(uint v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        return b;
    }

    /// <summary>option 125 の企業番号 210。202 は番号、204 は DNS の名前の形のドメイン</summary>
    public static byte[] NttOption(string number, string domain)
    {
        var name = domain.Split('.').SelectMany(l => (byte[])[(byte)l.Length, .. Encoding.ASCII.GetBytes(l)]).Append((byte)0).ToArray();
        byte[] sub = [202, (byte)number.Length, .. Encoding.ASCII.GetBytes(number), 204, (byte)name.Length, .. name];
        return [0, 0, 0, 210, (byte)sub.Length, .. sub];
    }
}

/// <summary>送ったものを偽のサーバに渡し、答えを受けたことにする</summary>
sealed class FakeNet(FakeDhcpServer server) : IDhcpTransport
{
    readonly Channel<DhcpMessage> replies = Channel.CreateUnbounded<DhcpMessage>();

    public ValueTask SendAsync(DhcpMessage message, IPAddress? to, CancellationToken ct)
    {
        if (to is not null && server.Unreachable) throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.NetworkUnreachable);
        // 書いたバイトを読み直して渡す (Encode と Parse も通す)
        if (server.Handle(DhcpMessage.Parse(message.Encode())!, to is not null) is { } reply) replies.Writer.TryWrite(DhcpMessage.Parse(reply.Encode())!);
        return ValueTask.CompletedTask;
    }

    public ValueTask<DhcpMessage> ReceiveAsync(CancellationToken ct) => replies.Reader.ReadAsync(ct);
}

/// <summary>付けた・外したを数える</summary>
sealed class FakeHost : IDhcpHost
{
    public int Flushed;
    public List<DhcpLease> Applied { get; } = [];
    public List<DhcpLease> Removed { get; } = [];

    public ValueTask FlushAsync(CancellationToken ct)
    {
        Flushed++;
        return ValueTask.CompletedTask;
    }

    public ValueTask ApplyAsync(DhcpLease? previous, DhcpLease lease, CancellationToken ct)
    {
        lock (Applied) Applied.Add(lease);
        return ValueTask.CompletedTask;
    }

    public ValueTask RemoveAsync(DhcpLease lease, CancellationToken ct)
    {
        lock (Removed) Removed.Add(lease);
        return ValueTask.CompletedTask;
    }
}
