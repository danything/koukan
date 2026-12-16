using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;

namespace Koukan.Sip;

public enum SipTransportKind
{
    /// <summary>Asterisk との間 (段階 3) と HGW (段階 4)</summary>
    Udp,

    /// <summary>内線と SIPIS (5061)。クライアント証明書を求める</summary>
    Tls,
}

/// <summary>相手。TLS なら届いたつながりと、相手が出したクライアント証明書 (自前の CA で確かめ済み) も持つ</summary>
/// <param name="ConnectionId">TLS のつながりの印。応答と、そのつながりで登録した内線への要求はここへ送る</param>
public sealed record SipPeer(SipTransportKind Transport, IPEndPoint EndPoint, string? ConnectionId = null, X509Certificate2? ClientCertificate = null);

public readonly record struct SipReceived(SipMessage Message, SipPeer From);

/// <summary>SIP を送り受けする口 (UDP 1 つか TLS の待ち受け 1 つ)。読めないメッセージは捨てる</summary>
public interface ISipTransport : IAsyncDisposable
{
    SipTransportKind Kind { get; }

    /// <summary>待ち受けている住所とポート (ポートは Via と Contact にも書く)</summary>
    IPEndPoint LocalEndPoint { get; }

    /// <summary>Via と Contact に書く名前か住所 (TLS は証明書の名前、UDP は待ち受けの住所)</summary>
    string Host { get; }

    ChannelReader<SipReceived> Received { get; }

    /// <summary>
    /// 送る。TLS は <see cref="SipPeer.ConnectionId"/> のつながりへ送り、つながりが無くなっていれば <see cref="IOException"/>
    /// (koukan から内線へ TLS をつなぎにはいかない。NAT の内側なので、登録でつないできたものを使う)
    /// </summary>
    ValueTask SendAsync(SipMessage message, SipPeer to, CancellationToken ct);
}
