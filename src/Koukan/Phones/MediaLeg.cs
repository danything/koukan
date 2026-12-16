using System.Net;
using System.Security.Cryptography;
using Koukan.Codecs;
using Koukan.Media.Rtp;
using Koukan.Sdp;

namespace Koukan.Phones;

/// <summary>
/// 通話の片側 (内線か Asterisk) の音。RTP のセッション 1 つと、その側との SDP の申し出・答えを持つ。
/// 内線の側は SRTP (RTP/SAVP) だけ受ける。Asterisk の側は RTP/AVP
/// </summary>
/// <param name="codecs">申し出る・受けるコーデック (良いものから)</param>
public sealed class MediaLeg(IRtpSession rtp, IReadOnlyList<CodecInfo> codecs, bool secure) : IAsyncDisposable
{
    /// <summary>SDP の c= に書く住所 (相手から見たこちら)。相手ごとに決めてから申し出る・答える</summary>
    public string Address { get; set; } = "127.0.0.1";

    const string TelephoneEvent = "telephone-event";

    /// <summary>申し出で使う動的なペイロード型</summary>
    const int OpusPayloadType = 96;

    readonly ulong sessionId = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8)) >> 2;
    readonly SrtpKey? localKey = secure ? Srtp.NewKey(Srtp.Suite80) : null;
    ulong version;

    public IRtpSession Rtp => rtp;

    string Protocol => secure ? "RTP/SAVP" : "RTP/AVP";

    /// <summary>コーデックの SDP の値。動的なペイロード型 (Opus) は 96</summary>
    IReadOnlyList<PayloadFormat> Formats => [.. codecs.Select(c => new PayloadFormat(c.StaticPayloadType ?? OpusPayloadType, c.Name, c.ClockRate, c.Channels, c.Fmtp))];

    /// <summary>こちらからの申し出 (発信)。答えは <see cref="ApplyAnswer"/> に渡す</summary>
    public string Offer()
    {
        var crypto = localKey is null ? null : Srtp.ToCrypto(1, localKey);
        return (SessionDescription.Offer(Formats, Address, rtp.LocalEndPoint.Port, crypto) with { SessionId = sessionId, Version = ++version }).Format();
    }

    /// <summary>こちらの申し出への答えで RTP を設定する。使えない答えなら false (切る)</summary>
    public bool ApplyAnswer(string sdp)
    {
        if (Read(sdp) is not { } answer || Audio(answer) is not { } media) return false;
        // 申し出た a=crypto は 1 つ (suite も 1 つ) なので、読める最初のものが相手の鍵
        var their = localKey is null ? null : media.Crypto!.Select(Srtp.FromCrypto).First(k => k is not null);
        return Configure(media.Address ?? answer.Address, media.Port, media.Formats, localKey, their);
    }

    /// <summary>相手の申し出 (着信・re-INVITE) に答え、RTP を設定する。合うものが無ければ null (488 で断る)</summary>
    public string? Answer(string sdp)
    {
        if (Read(sdp) is not { } offer || Audio(offer) is not { } offered) return null;
        var crypto = localKey is null ? null : Srtp.ToCrypto(1, localKey);
        if (offer.Answer(Formats, Address, rtp.LocalEndPoint.Port, crypto) is not { } answer || Audio(answer) is not { } chosen) return null;
        SrtpKey? sendKey = null, receiveKey = null;
        if (localKey is not null)
        {
            // 答えの a=crypto は、申し出から選んだ suite と tag (中身はこちらの鍵)
            if (chosen.Crypto is not [var mine, ..] || offered.Crypto?.FirstOrDefault(c => c.Tag == mine.Tag) is not { } theirs
                || Srtp.FromCrypto(theirs) is not { } their) return null;
            sendKey = localKey with { Suite = their.Suite };
            receiveKey = their;
        }
        // 届いた先 (相手の c= と m=) へ送り、コーデックとペイロード型は答えのもの
        if (!Configure(offered.Address ?? offer.Address, offered.Port, chosen.Formats, sendKey, receiveKey)) return null;
        return (answer with { SessionId = sessionId, Version = ++version }).Format();
    }

    bool Configure(string remoteAddress, int remotePort, IReadOnlyList<PayloadFormat> formats, SrtpKey? sendKey, SrtpKey? receiveKey)
    {
        if (!IPAddress.TryParse(remoteAddress, out var ip)) return false;
        if (formats.FirstOrDefault(f => !IsTelephoneEvent(f)) is not { } format || AudioCodecs.Create(format.Name) is not { } codec) return false;
        var dtmf = formats.FirstOrDefault(f => IsTelephoneEvent(f) && f.ClockRate == format.ClockRate);
        rtp.Configure(new RtpParameters(new IPEndPoint(ip, remotePort), format.PayloadType, codec, dtmf?.PayloadType, sendKey, receiveKey));
        return true;
    }

    static bool IsTelephoneEvent(PayloadFormat f) => f.Name.Equals(TelephoneEvent, StringComparison.OrdinalIgnoreCase);

    /// <summary>音の m= (断っていないもの)。SRTP の側は RTP/SAVP と、読める a=crypto があるものだけ</summary>
    MediaDescription? Audio(SessionDescription session) =>
        session.Media.FirstOrDefault(m => m.Kind == "audio" && m.Port != 0) is { } media
        && media.Protocol.Equals(Protocol, StringComparison.OrdinalIgnoreCase)
        && (!secure || media.Crypto?.Any(c => Srtp.FromCrypto(c) is not null) == true)
            ? media
            : null;

    static SessionDescription? Read(string sdp)
    {
        try
        {
            return SessionDescription.Parse(sdp);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public ValueTask DisposeAsync() => rtp.DisposeAsync();
}
