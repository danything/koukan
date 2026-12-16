using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace Koukan.Sip;

/// <summary>UDP の SIP (HGW)。1 つのデータグラムに 1 つのメッセージ</summary>
public sealed class UdpSipTransport : ISipTransport
{
    readonly Socket socket;
    readonly Channel<SipReceived> received = Channel.CreateBounded<SipReceived>(new BoundedChannelOptions(1024) { FullMode = BoundedChannelFullMode.DropWrite });
    readonly CancellationTokenSource stop = new();
    readonly Task loop;
    readonly IPAddress? from;

    /// <param name="bind">待ち受ける住所とポート。ポート 0 なら空いているもの</param>
    /// <param name="from">受ける送り主の住所 (HGW か網の SIP サーバ)。null なら誰からでも。ほかは読まずに捨てる</param>
    /// <param name="dscp">IP の頭に付ける DSCP (ひかり電話の網へは最優先クラスの 46)。0 なら付けない</param>
    public UdpSipTransport(IPEndPoint bind, IPAddress? from = null, int dscp = 0)
    {
        socket = new Socket(bind.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(bind);
        if (dscp != 0 && bind.AddressFamily == AddressFamily.InterNetwork) socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService, dscp << 2);
        this.from = from;
        LocalEndPoint = (IPEndPoint)socket.LocalEndPoint!;
        Host = LocalEndPoint.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{LocalEndPoint.Address}]" : LocalEndPoint.Address.ToString();
        loop = ReceiveLoopAsync();
    }

    public SipTransportKind Kind => SipTransportKind.Udp;

    public IPEndPoint LocalEndPoint { get; }

    public string Host { get; }

    public ChannelReader<SipReceived> Received => received.Reader;

    async Task ReceiveLoopAsync()
    {
        var buffer = new byte[65536];
        EndPoint any = new IPEndPoint(LocalEndPoint.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        while (!stop.IsCancellationRequested)
        {
            SocketReceiveFromResult r;
            try
            {
                r = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, stop.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                // 送った先が閉じていた (ICMP) などは読み続ける。続くときに空回りしないよう少し待つ
                await Task.Delay(10, CancellationToken.None);
                continue;
            }
            if (from is not null && !((IPEndPoint)r.RemoteEndPoint).Address.Equals(from)) continue;
            if (SipWire.Parse(buffer.AsSpan(0, r.ReceivedBytes), datagram: true) is { } message)
                received.Writer.TryWrite(new(message, new SipPeer(SipTransportKind.Udp, (IPEndPoint)r.RemoteEndPoint)));
        }
        received.Writer.TryComplete();
    }

    public async ValueTask SendAsync(SipMessage message, SipPeer to, CancellationToken ct) =>
        await socket.SendToAsync(SipWire.Serialize(message), SocketFlags.None, to.EndPoint, ct);

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        await loop;
        socket.Dispose();
        stop.Dispose();
    }
}
