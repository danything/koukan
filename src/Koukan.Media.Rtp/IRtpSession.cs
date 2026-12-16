using System.Net;
using System.Threading.Channels;
using Koukan.Codecs;

namespace Koukan.Media.Rtp;

/// <summary>
/// 1 つの通話の RTP (と SRTP)。UDP のポートを 1 つ持ち、揺らぎを吸収し、DTMF (RFC 4733) を送り受けする。
/// SRTP なら、確かめて届いた住所に送り返す (symmetric RTP。NAT の内側の内線と SIPIS のため)。平文は SDP の相手からだけ受ける
/// </summary>
public interface IRtpSession : IAsyncDisposable
{
    /// <summary>SDP の c= と m= に書く住所とポート</summary>
    IPEndPoint LocalEndPoint { get; }

    /// <summary>送り受けの決まり。最初と、re-INVITE で変わったときに呼ぶ</summary>
    void Configure(RtpParameters parameters);

    /// <summary>1 枚 (<see cref="AudioFrame.Samples"/> 標本) を符号にして送る。送る間合い (20 ms) は呼ぶ側が持つ</summary>
    void Send(ReadOnlySpan<short> frame);

    /// <summary>
    /// 揺らぎを吸収した 1 枚を受け取る。20 ms ごとに返り、欠けはコーデックで埋め、相手が止まっていれば無音を返す。
    /// 通話をつなぐときは、片方の ReadAsync をもう片方の <see cref="Send"/> に渡せば、受ける側の時計で回る
    /// </summary>
    ValueTask ReadAsync(Memory<short> frame, CancellationToken ct);

    /// <summary>DTMF を 1 つ送る (telephone-event。音の代わりに送り、終わりは 3 回送る)</summary>
    ValueTask SendDtmfAsync(char digit, CancellationToken ct);

    /// <summary>届いた DTMF (押し終わったときに 1 回)</summary>
    ChannelReader<DtmfEvent> Dtmf { get; }
}

/// <summary>SDP の申し出と答えから通話の制御が作る</summary>
/// <param name="Remote">相手の住所とポート (SRTP なら、確かめて届いた住所に替える)</param>
/// <param name="PayloadType">音のペイロード型</param>
/// <param name="Codec">音のコーデック (セッションが持ち、違うものに替えたら前のものを Dispose する)</param>
/// <param name="DtmfPayloadType">telephone-event のペイロード型。相手が持たなければ null</param>
/// <param name="SendKey">送る SRTP の鍵 (こちらの a=crypto)。RTP/AVP なら null</param>
/// <param name="ReceiveKey">受ける SRTP の鍵 (相手の a=crypto)。RTP/AVP なら null</param>
/// <param name="Direction">こちらから見た向き (SDP の a=sendonly など)。RecvOnly と Inactive (保留) なら音も DTMF も送らない</param>
/// <param name="DtmfClockRate">telephone-event の時計 (長さの単位)。null なら音と同じ。Opus でも 8000 しか持たない電話機がある</param>
public sealed record RtpParameters(IPEndPoint Remote, int PayloadType, IAudioCodec Codec, int? DtmfPayloadType, SrtpKey? SendKey, SrtpKey? ReceiveKey,
    RtpDirection Direction = RtpDirection.SendRecv, int? DtmfClockRate = null)
{
    internal bool Sends => Direction is RtpDirection.SendRecv or RtpDirection.SendOnly;

    internal int DtmfClock => DtmfClockRate ?? Codec.Info.ClockRate;

    /// <summary>telephone-event の 1 枚 (20 ms) の長さ</summary>
    internal int DtmfStep => DtmfClock * AudioFrame.Milliseconds / 1000;
}

/// <summary>こちらから見た向き</summary>
public enum RtpDirection
{
    SendRecv,
    SendOnly,
    RecvOnly,
    Inactive,
}

/// <summary>SDES (RFC 4568) で渡す SRTP (AES_CM_128_HMAC_SHA1_80 だけ) の主鍵 (16 バイト) と塩 (14 バイト)</summary>
public sealed record SrtpKey(byte[] MasterKey, byte[] MasterSalt);

/// <summary>RTP のセッションを作る。ポートは決めた範囲 (HGW で開けた範囲) から取る (127.0.0.1 は OS に任せる)</summary>
public interface IRtpSessionFactory
{
    ValueTask<IRtpSession> OpenAsync(IPAddress localAddress, CancellationToken ct);
}
