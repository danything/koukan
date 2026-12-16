using System.Net;
using System.Security.Cryptography;
using Koukan.Codecs;
using Koukan.Media.Rtp;
using Koukan.Sdp;

namespace Koukan.Phones;

/// <summary>
/// 通話の片側 (内線か HGW) の音。RTP のセッション 1 つと、その側との SDP の申し出・答えを持つ。
/// 内線の側は SRTP (RTP/SAVP) だけ受ける。HGW の側は RTP/AVP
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
    readonly SrtpKey? localKey = secure ? Srtp.NewKey() : null;
    ulong version;

    public IRtpSession Rtp => rtp;

    string Protocol => secure ? "RTP/SAVP" : "RTP/AVP";

    /// <summary>コーデックの SDP の値。動的なペイロード型 (Opus) は 96</summary>
    IReadOnlyList<PayloadFormat> Formats => [.. codecs.Select(c => new PayloadFormat(c.StaticPayloadType ?? OpusPayloadType, c.Name, c.ClockRate, c.Channels, c.Fmtp))];

    /// <summary>こちらからの申し出 (発信)。答えは <see cref="ApplyAnswer"/> に渡す。登録先ごとに別のダイアログなので、版はどれも 1</summary>
    public string Offer()
    {
        var crypto = localKey is null ? null : Srtp.ToCrypto(1, localKey);
        version = 1;
        return (SessionDescription.Offer(Formats, Address, rtp.LocalEndPoint.Port, crypto) with { SessionId = sessionId, Version = version }).Format();
    }

    /// <summary>こちらの申し出への答えで RTP を設定する。使えない答えなら false (切る)</summary>
    public bool ApplyAnswer(string sdp)
    {
        if (Read(sdp) is not { } answer
            || answer.Media.FirstOrDefault(m => m.Kind == "audio" && m.Port != 0 && m.Protocol == Protocol) is not { } media) return false;
        // 申し出た a=crypto は tag 1 の 1 つだけ。答えも同じ tag と suite で来る
        var their = secure ? media.Crypto?.Where(c => c.Tag == 1).Select(Srtp.FromCrypto).FirstOrDefault(k => k is not null) : null;
        if (secure && their is null) return false;
        // 答えの向きは相手から見たもの
        return Configure(media.Address ?? answer.Address, media.Port, media.Formats, localKey, their, SessionDescription.Reverse(media.Direction));
    }

    /// <summary>相手の申し出 (着信・re-INVITE) に答え、RTP を設定する。合うものが無ければ null (488 で断る)</summary>
    public string? Answer(string sdp)
    {
        if (Read(sdp) is not { } offer) return null;
        // 読めない a=crypto (短い寿命や MKI の付いたもの) は選ばせない
        offer = offer with { Media = [.. offer.Media.Select(m => m.Crypto is null ? m : m with { Crypto = [.. m.Crypto.Where(c => Srtp.FromCrypto(c) is not null)] })] };
        var crypto = localKey is null ? null : Srtp.ToCrypto(1, localKey);
        if (offer.Answer(Formats, Address, rtp.LocalEndPoint.Port, crypto) is not { } answer) return null;
        // 答えは申し出と同じ並びで、選んだ m= だけ Port が 0 でない
        var index = answer.Media.ToList().FindIndex(m => m.Port != 0);
        var (offered, chosen) = (offer.Media[index], answer.Media[index]);
        SrtpKey? sendKey = null, receiveKey = null;
        if (localKey is not null)
        {
            // 答えの a=crypto は、申し出から選んだ suite と tag (中身はこちらの鍵)
            if (chosen.Crypto is not [var mine, ..] || offered.Crypto?.FirstOrDefault(c => c.Tag == mine.Tag) is not { } theirs
                || Srtp.FromCrypto(theirs) is not { } their) return null;
            sendKey = localKey;
            receiveKey = their;
        }
        // 届いた先 (相手の c= と m=) へ送り、コーデックとペイロード型は答えのもの
        if (!Configure(offered.Address ?? offer.Address, offered.Port, chosen.Formats, sendKey, receiveKey, chosen.Direction)) return null;
        return (answer with { SessionId = sessionId, Version = ++version }).Format();
    }

    /// <summary>今の設定。同じなら RTP には渡し直さない (re-INVITE でコーデックの状態と SRTP の数を崩さない)</summary>
    Settings? current, previous;

    // Revert は 200 を送る Task から呼ぶ
    readonly Lock gate = new();

    sealed record Settings(IPEndPoint Remote, int PayloadType, string Codec, int? Dtmf, int? DtmfClock, SrtpKey? Send, SrtpKey? Receive, RtpDirection Direction)
    {
        public bool Same(Settings o) => Remote.Equals(o.Remote) && PayloadType == o.PayloadType && Codec.Equals(o.Codec, StringComparison.OrdinalIgnoreCase)
            && Dtmf == o.Dtmf && DtmfClock == o.DtmfClock && Direction == o.Direction && SameKey(Send, o.Send) && SameKey(Receive, o.Receive);

        static bool SameKey(SrtpKey? a, SrtpKey? b) =>
            a is null ? b is null : b is not null && a.MasterKey.AsSpan().SequenceEqual(b.MasterKey) && a.MasterSalt.AsSpan().SequenceEqual(b.MasterSalt);
    }

    /// <param name="direction">こちらから見た向き</param>
    bool Configure(string remoteAddress, int remotePort, IReadOnlyList<PayloadFormat> formats, SrtpKey? sendKey, SrtpKey? receiveKey, MediaDirection direction)
    {
        if (!IPAddress.TryParse(remoteAddress, out var ip)) return false;
        if (formats.FirstOrDefault(f => !IsTelephoneEvent(f)) is not { } format) return false;
        // 同じ時計のものが無ければ 8000 (Sdp の答えと同じ)
        var dtmf = formats.FirstOrDefault(f => IsTelephoneEvent(f) && f.ClockRate == format.ClockRate) ?? formats.FirstOrDefault(f => IsTelephoneEvent(f) && f.ClockRate == 8000);
        // 保留の古い書き方 (c=0.0.0.0) は送り先を変えず、送らない
        var held = ip.Equals(IPAddress.Any);
        var remote = held && current is not null ? current.Remote : new IPEndPoint(ip, remotePort);
        var rtpDirection = direction switch
        {
            MediaDirection.SendOnly => held ? RtpDirection.Inactive : RtpDirection.SendOnly,
            MediaDirection.RecvOnly => RtpDirection.RecvOnly,
            MediaDirection.Inactive => RtpDirection.Inactive,
            _ => held ? RtpDirection.RecvOnly : RtpDirection.SendRecv,
        };
        var next = new Settings(remote, format.PayloadType, format.Name, dtmf?.PayloadType, dtmf?.ClockRate, sendKey, receiveKey, rtpDirection);
        lock (gate)
        {
            previous = current;
            return current?.Same(next) == true || Apply(next);
        }
    }

    /// <summary>相手が保留にしている (こちらから送らない: 相手の sendonly・inactive・c=0.0.0.0)</summary>
    public bool Held
    {
        get
        {
            lock (gate) return current?.Direction is RtpDirection.RecvOnly or RtpDirection.Inactive;
        }
    }

    /// <summary>直前の答え (re-INVITE) が取り消されたので、その前の設定に戻す</summary>
    public void Revert()
    {
        lock (gate)
        {
            if (previous is { } before && current is { } now && !now.Same(before)) Apply(before);
        }
    }

    /// <summary>RTP に渡したコーデック。同じものなら渡し直す (保留と戻しで状態と揺らぎの溜めを崩さない)</summary>
    IAudioCodec? codec;

    bool Apply(Settings settings)
    {
        var reuse = codec is not null && current is { } now && now.PayloadType == settings.PayloadType && now.Codec.Equals(settings.Codec, StringComparison.OrdinalIgnoreCase);
        if ((reuse ? codec : AudioCodecs.Create(settings.Codec)) is not { } next) return false;
        try
        {
            rtp.Configure(new RtpParameters(settings.Remote, settings.PayloadType, next, settings.Dtmf, settings.Send, settings.Receive, settings.Direction, settings.DtmfClock));
        }
        catch
        {
            // 受け取られなかった新しいコーデックはこちらで閉じる
            if (!reuse) next.Dispose();
            throw;
        }
        codec = next;
        current = settings;
        return true;
    }

    static bool IsTelephoneEvent(PayloadFormat f) => f.Name.Equals(TelephoneEvent, StringComparison.OrdinalIgnoreCase);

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
