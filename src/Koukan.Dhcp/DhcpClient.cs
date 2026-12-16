using System.Buffers.Binary;
using System.Net;

namespace Koukan.Dhcp;

/// <summary>DHCP の送り受け。Linux では <see cref="LinuxDhcpTransport"/></summary>
public interface IDhcpTransport
{
    /// <summary><paramref name="server"/> が null ならブロードキャスト (送り元は ciaddr)、あればそのサーバへユニキャスト</summary>
    ValueTask SendAsync(DhcpMessage message, IPAddress? server, CancellationToken ct);

    /// <summary>この MAC に宛てたサーバの答え (op 2) を待つ</summary>
    ValueTask<DhcpMessage> ReceiveAsync(CancellationToken ct);
}

/// <summary>受けた住所と経路を NIC に付ける。Linux では <see cref="NetlinkHost"/></summary>
public interface IDhcpHost
{
    /// <summary>始める前に、前に付けたものの残りを消す (前に落ちたとき)</summary>
    ValueTask FlushAsync(CancellationToken ct);

    /// <summary>住所と経路を付ける。延ばしたときは <paramref name="previous"/> に前のもの (消える経路を外す)</summary>
    ValueTask ApplyAsync(DhcpLease? previous, DhcpLease lease, CancellationToken ct);

    /// <summary>住所 (と経路) を外す</summary>
    ValueTask RemoveAsync(DhcpLease lease, CancellationToken ct);
}

/// <summary>
/// DHCPv4 の端末 (RFC 2131 の 4.4)。DISCOVER・REQUEST で住所を受け、T1 で延ばし (サーバへ)、T2 からはどのサーバにでも聞き、期限が切れたら外して初めから。
/// 止めるときは RELEASE を送って外す。ひかり電話の網に合わせて、55・57・61・124 を送る ([UNI] 本編の付属資料 B と公開の実装)
/// </summary>
public sealed class DhcpClient(IDhcpTransport net, IDhcpHost host, byte[] mac, TimeProvider time)
{
    /// <summary>求めるオプション (55)。サブネットマスク・ルーター・SIP サーバ・経路・番号とドメイン</summary>
    static readonly byte[] Requested = [DhcpOption.SubnetMask, DhcpOption.Router, DhcpOption.SipServers, DhcpOption.ClasslessRoutes, DhcpOption.VendorSpecific];

    /// <summary>受けられる長さ (57)。網は 888 か 1200 を求める</summary>
    const ushort MaxMessageSize = 1200;

    /// <summary>延ばしの送り直しの最短 (RFC 2131 の 4.4.5)</summary>
    static readonly TimeSpan MinRetry = TimeSpan.FromSeconds(60);

    /// <summary>1 回のタイマーで待つ長さの上限</summary>
    static readonly TimeSpan MaxWait = TimeSpan.FromDays(1);

    /// <summary>住所を付けた・延ばした (中身が変わったときだけ)</summary>
    public event Action<DhcpLease>? Bound;

    /// <summary>住所を外した (NAK・期限切れ)。理由を渡す</summary>
    public event Action<string>? Lost;

    /// <summary>送り直しなど、ログに出すこと</summary>
    public event Action<string>? Log;

    public DhcpLease? Lease { get; private set; }

    /// <summary>止めるまで住所を持ち続ける。止めたら RELEASE を送って外す</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        await host.FlushAsync(ct);
        try
        {
            while (true)
            {
                var (lease, at) = await AcquireAsync(ct);
                // 付ける途中で止められても RELEASE を送って外すよう、先に持つ
                Lease = lease;
                await host.ApplyAsync(null, lease, ct);
                Bound?.Invoke(lease);
                var reason = await KeepAsync(lease, at, ct);
                await host.RemoveAsync(Lease, ct);
                Lease = null;
                Lost?.Invoke(reason);
            }
        }
        catch (Exception) when (Lease is { } lease)
        {
            // 止める (落ちたときも)。RELEASE は答えを待たない
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5), time);
            // 送れなくても外せなくてもログに出すだけにし、元の例外を投げ直す
            try
            {
                await net.SendAsync(Request(DhcpMessageType.Release, NewId(), lease.Address, null, lease.ServerId), lease.ServerId, stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or System.Net.Sockets.SocketException or IOException)
            {
                Log?.Invoke($"RELEASE を送れません: {ex.Message}");
            }
            try
            {
                await host.RemoveAsync(lease, stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
                Log?.Invoke($"住所と経路を外せません: {ex.Message}");
            }
            Lease = null;
            throw;
        }
    }

    /// <summary>DISCOVER から ACK まで。NAK や答えが無ければ初めから。受けた時刻 (REQUEST を送った時) も返す</summary>
    async Task<(DhcpLease, DateTimeOffset)> AcquireAsync(CancellationToken ct)
    {
        var attempt = 0;
        while (true)
        {
            var xid = NewId();
            var started = time.GetUtcNow();
            await SendAsync(Request(DhcpMessageType.Discover, xid, null, null, null), null, ct);
            var offer = await WaitAsync(xid, Backoff(attempt), m => m.Type == DhcpMessageType.Offer && DhcpLease.From(m) is not null, ct);
            if (offer is null)
            {
                attempt++;
                continue;
            }
            var server = DhcpLease.From(offer)!.ServerId;
            for (var i = 0; i < 4; i++)
            {
                var sent = time.GetUtcNow();
                await SendAsync(Request(DhcpMessageType.Request, xid, null, offer.YourAddress, server, Seconds(sent - started)), null, ct);
                var reply = await WaitAsync(xid, Backoff(i), m => m.Type is DhcpMessageType.Ack or DhcpMessageType.Nak, ct);
                if (reply?.Type == DhcpMessageType.Ack && DhcpLease.From(reply) is { } lease) return (lease, sent);
                if (reply?.Type == DhcpMessageType.Nak)
                {
                    Log?.Invoke("REQUEST に NAK が来ました。初めからやり直します");
                    break;
                }
            }
            // NAK を返し続けるサーバに詰めて送らない
            await Task.Delay(Backoff(attempt++), time, ct);
        }
    }

    /// <summary>T1 で延ばし、T2 からは誰にでも聞く。期限が切れるか NAK で返る (理由)</summary>
    async Task<string> KeepAsync(DhcpLease lease, DateTimeOffset at, CancellationToken ct)
    {
        while (true)
        {
            await DelayUntilAsync(at + lease.Renew, ct);
            DhcpMessage? reply = null;
            DateTimeOffset sent = default;
            while (reply is null && time.GetUtcNow() < at + lease.LeaseTime)
            {
                var rebinding = time.GetUtcNow() >= at + lease.Rebind;
                var until = rebinding ? at + lease.LeaseTime : at + lease.Rebind;
                var xid = NewId();
                sent = time.GetUtcNow();
                // 延ばすときは ciaddr に今の住所を入れ、50 と 54 は付けない (RFC 2131 の 4.3.2)
                await SendAsync(Request(DhcpMessageType.Request, xid, lease.Address, null, null), rebinding ? null : lease.ServerId, ct);
                var wait = until - sent;
                reply = await WaitAsync(xid, wait / 2 > MinRetry ? wait / 2 : wait < MinRetry ? wait : MinRetry, m => m.Type is DhcpMessageType.Ack or DhcpMessageType.Nak, ct);
            }
            if (reply is null) return "期限が切れました";
            if (reply.Type == DhcpMessageType.Nak) return "延ばす REQUEST に NAK が来ました";
            if (DhcpLease.From(reply) is not { } next || !next.Address.Equals(lease.Address)) return "延ばした答えの住所が違います";
            await host.ApplyAsync(lease, next, ct);
            Lease = next;
            if (!Same(lease, next)) Bound?.Invoke(next);
            (lease, at) = (next, sent);
        }
    }

    /// <summary>期限のほかが同じか (延ばしただけなら知らせない)</summary>
    static bool Same(DhcpLease a, DhcpLease b) =>
        a.Address.Equals(b.Address) && a.PrefixLength == b.PrefixLength && Equals(a.Router, b.Router) && a.Routes.SequenceEqual(b.Routes)
        && a.SipServers.SequenceEqual(b.SipServers)
        && a.Number == b.Number && a.Domain == b.Domain;

    async Task<DhcpMessage?> WaitAsync(uint xid, TimeSpan timeout, Func<DhcpMessage, bool> accept, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(timeout < MaxWait ? timeout : MaxWait, time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            while (true)
            {
                var m = await net.ReceiveAsync(both.Token);
                if (m.Op == 2 && m.TransactionId == xid && m.HardwareAddress.AsSpan().SequenceEqual(mac) && accept(m)) return m;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>送る。送れなくても (経路が無い・リンクが落ちた) 落とさず、答えが来ないのと同じに扱う (送り直しか T2 のブロードキャストで延びる)</summary>
    async Task SendAsync(DhcpMessage m, IPAddress? server, CancellationToken ct)
    {
        try
        {
            await net.SendAsync(m, server, ct);
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or IOException)
        {
            Log?.Invoke($"DHCP を送れません: {ex.Message}");
        }
    }

    async Task DelayUntilAsync(DateTimeOffset when, CancellationToken ct)
    {
        // タイマーは 49 日ほどまでしか待てないので、長い期限 (無期限の 0xFFFFFFFF など) は 1 日ずつ
        for (var wait = when - time.GetUtcNow(); wait > TimeSpan.Zero; wait = when - time.GetUtcNow())
            await Task.Delay(wait < MaxWait ? wait : MaxWait, time, ct);
    }

    /// <summary>送り直しの待ち (4・8・16・32・64 秒、±1 秒。RFC 2131 の 4.1)</summary>
    static TimeSpan Backoff(int attempt) =>
        TimeSpan.FromSeconds((4 << Math.Min(attempt, 4)) + (Random.Shared.NextDouble() * 2 - 1));

    static ushort Seconds(TimeSpan t) => (ushort)Math.Clamp(t.TotalSeconds, 0, ushort.MaxValue);

    static uint NewId() => (uint)Random.Shared.NextInt64(0, uint.MaxValue);

    DhcpMessage Request(DhcpMessageType type, uint xid, IPAddress? client, IPAddress? requested, IPAddress? server, ushort secs = 0)
    {
        var options = new List<(byte, byte[])> { (DhcpOption.MessageType, [(byte)type]) };
        if (requested is not null) options.Add((DhcpOption.RequestedAddress, requested.GetAddressBytes()));
        if (server is not null) options.Add((DhcpOption.ServerId, server.GetAddressBytes()));
        // 61 は種類 1 (Ethernet) と MAC
        options.Add((DhcpOption.ClientId, [1, .. mac]));
        if (type != DhcpMessageType.Release)
        {
            options.Add((DhcpOption.ParameterRequestList, Requested));
            var size = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(size, MaxMessageSize);
            options.Add((DhcpOption.MaxMessageSize, size));
            // 124: 企業番号 210 と、クラスのデータ 1 つ (長さ 6 の MAC)。無いと網が 120・121・125 を返さない (公開の実装)
            var vendor = new byte[4 + 1 + 1 + mac.Length];
            BinaryPrimitives.WriteUInt32BigEndian(vendor, DhcpLease.NttEnterprise);
            vendor[4] = (byte)(1 + mac.Length);
            vendor[5] = (byte)mac.Length;
            mac.CopyTo(vendor, 6);
            options.Add((DhcpOption.VendorClass, vendor));
        }
        return new DhcpMessage
        {
            TransactionId = xid,
            Seconds = secs,
            // 住所が無いうちは答えをブロードキャストで求める (住所の無い NIC へのユニキャストは受けられないことがある)
            Broadcast = client is null,
            ClientAddress = client ?? IPAddress.Any,
            HardwareAddress = mac,
            Options = options,
        };
    }
}
