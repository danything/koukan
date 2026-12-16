using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;

namespace Koukan.Sip.Tests;

/// <summary>メモリの中のトランスポート。届けたものを Received に出し、送ったものを Sent に溜める</summary>
sealed class FakeTransport(SipTransportKind kind = SipTransportKind.Udp) : ISipTransport
{
    readonly Channel<SipReceived> received = Channel.CreateUnbounded<SipReceived>();

    public static readonly SipPeer Phone = new(SipTransportKind.Udp, new IPEndPoint(IPAddress.Parse("192.0.2.10"), 5060));

    public Channel<SipMessage> Sent { get; } = Channel.CreateUnbounded<SipMessage>();

    public SipTransportKind Kind => kind;

    public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 5070);

    public string Host => "127.0.0.1";

    public ChannelReader<SipReceived> Received => received.Reader;

    /// <summary>TLS の相手のクライアント証明書</summary>
    public X509Certificate2? Certificate { get; set; }

    /// <summary>TLS のつながりの印</summary>
    public string ConnectionId { get; set; } = "c1";

    /// <summary>送るとき IOException にする (つながりが切れた)</summary>
    public bool Broken { get; set; }

    /// <summary>この TLS のつながりへ送るときだけ IOException にする</summary>
    public string? BrokenConnection { get; set; }

    /// <summary>最後に送った宛先</summary>
    public SipPeer? LastTo { get; private set; }

    /// <summary>届けるときの送り元の住所とポート</summary>
    public IPEndPoint From { get; set; } = Phone.EndPoint;

    public SipPeer Peer => Phone with { Transport = kind, EndPoint = From, ConnectionId = kind == SipTransportKind.Tls ? ConnectionId : null, ClientCertificate = Certificate };

    /// <summary>相手から届いたことにする (一度バイト列にして読み直す)</summary>
    public void Deliver(string raw) => Deliver(Encoding.UTF8.GetBytes(raw.ReplaceLineEndings("\r\n")));

    public void Deliver(SipMessage m) => Deliver(SipWire.Serialize(m));

    void Deliver(byte[] bytes) => received.Writer.TryWrite(new(SipWire.Parse(bytes, datagram: true) ?? throw new InvalidDataException("読めない"), Peer));

    public ValueTask SendAsync(SipMessage message, SipPeer to, CancellationToken ct)
    {
        if (Broken || (to.ConnectionId is { } id && id == BrokenConnection)) throw new IOException("切れた");
        LastTo = to;
        Sent.Writer.TryWrite(SipWire.Parse(SipWire.Serialize(message), datagram: false)!);
        return ValueTask.CompletedTask;
    }

    /// <summary>次に送ったもの (来なければ落ちる)</summary>
    public async Task<SipMessage> NextAsync(int ms = 3000)
    {
        using var cts = new CancellationTokenSource(ms);
        return await Sent.Reader.ReadAsync(cts.Token);
    }

    /// <summary>しばらく何も送らないこと</summary>
    public async Task<SipMessage?> NothingAsync(int ms = 200)
    {
        using var cts = new CancellationTokenSource(ms);
        try
        {
            return await Sent.Reader.ReadAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public ValueTask DisposeAsync()
    {
        received.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}
