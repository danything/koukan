namespace Koukan.Sdp;

public sealed partial record SessionDescription
{
    /// <summary>a=ptime。音は 20 ms ごとに回す</summary>
    const int FrameMilliseconds = 20;

    /// <summary>扱える SRTP の方式 (32 は扱わない)</summary>
    const string CryptoSuite = "AES_CM_128_HMAC_SHA1_80";

    const string TelephoneEvent = "telephone-event";

    /// <summary>telephone-event で扱う番号 (0〜9・*・#・A〜D。16 のフラッシュは扱わない)</summary>
    const string DtmfEvents = "0-15";

    /// <summary>
    /// この申し出への答え (RFC 3264)。音声の m= 1 つに <paramref name="supported"/> の中から最初に合うもの (名前 (大文字と小文字は区別しない)・時計・音の数で比べ、
    /// ペイロード型は申し出のもの、a=fmtp はこちらにあればこちらの、無ければ申し出のもの) と、同じ時計 (無ければ 8000) の telephone-event (申し出のまま) を選ぶ。
    /// a=ptime は申し出にあるときだけ書く。ひかり電話の網は答えの値が申し出と同じことを求める (UNI 別表 1 の付表 ii-4 の 6・7)。ほかの m= は同じ書式のまま Port 0 で返す。
    /// 向きは逆にする (sendonly なら recvonly)。合うものが無ければ null (488 で断る)。
    /// o= の sess-id は新しく作る。同じ通話の 2 度目からは、呼ぶ側が前の SessionId と Version + 1 を with で入れる
    /// </summary>
    /// <param name="supported">こちらが扱えるもの (良いものから)。PayloadType は見ない</param>
    /// <param name="crypto">
    /// こちらの鍵。あれば RTP/SAVP の m= だけを受け、申し出の a=crypto から AES_CM_128_HMAC_SHA1_80 のものを選び、tag をそれに合わせる。
    /// null なら RTP/AVP の m= だけを受ける
    /// </param>
    public SessionDescription? Answer(IReadOnlyList<PayloadFormat> supported, string address, int port, SdpCrypto? crypto)
    {
        MediaDescription? chosen = null;
        var media = new List<MediaDescription>(Media.Count);
        foreach (var m in Media)
        {
            var answer = chosen is null ? AnswerAudio(m, supported, port, crypto) : null;
            chosen ??= answer;
            media.Add(answer ?? m with { Port = 0, Formats = [], Address = null, Crypto = null, Ptime = null });
        }
        return chosen is null ? null : new SessionDescription(NewSessionId(), 1, address, media);
    }

    /// <summary>
    /// 申し出を作る (内線と HGW へかけるとき)。<paramref name="formats"/> の順に並べ、その時計ごとに telephone-event (0-15) を足す。
    /// <paramref name="crypto"/> があれば RTP/SAVP、無ければ RTP/AVP
    /// </summary>
    /// <param name="formats">申し出るもの (良いものから)。PayloadType はそのまま使う。telephone-event はここで足すので入れない</param>
    public static SessionDescription Offer(IReadOnlyList<PayloadFormat> formats, string address, int port, SdpCrypto? crypto)
    {
        var all = new List<PayloadFormat>(formats);
        var payloadType = 101;
        foreach (var clock in formats.Select(f => f.ClockRate).Distinct())
        {
            while (all.Any(f => f.PayloadType == payloadType))
            {
                payloadType++;
            }
            all.Add(new PayloadFormat(payloadType, TelephoneEvent, clock, Fmtp: DtmfEvents));
        }
        var media = new MediaDescription(
            "audio",
            port,
            crypto is null ? "RTP/AVP" : "RTP/SAVP",
            all,
            Tokens(all),
            MediaDirection.SendRecv,
            Crypto: crypto is null ? null : [crypto],
            Ptime: FrameMilliseconds);
        return new SessionDescription(NewSessionId(), 1, address, [media]);
    }

    static MediaDescription? AnswerAudio(MediaDescription offer, IReadOnlyList<PayloadFormat> supported, int port, SdpCrypto? crypto)
    {
        if (offer.Kind != "audio" || offer.Port == 0 || offer.Protocol != (crypto is null ? "RTP/AVP" : "RTP/SAVP"))
        {
            return null;
        }
        SdpCrypto? answerCrypto = null;
        if (crypto is not null)
        {
            var offered = offer.Crypto?.FirstOrDefault(c => c.Suite == CryptoSuite);
            if (offered is null)
            {
                return null;
            }
            answerCrypto = crypto with { Tag = offered.Tag, Suite = CryptoSuite };
        }
        foreach (var s in supported)
        {
            var codec = offer.Formats.FirstOrDefault(f =>
                string.Equals(f.Name, s.Name, StringComparison.OrdinalIgnoreCase) && f.ClockRate == s.ClockRate && f.Channels == s.Channels);
            if (codec is null)
            {
                continue;
            }
            List<PayloadFormat> formats = [codec with { Fmtp = s.Fmtp ?? codec.Fmtp }];
            // 同じ時計のものが無ければ 8000 (Opus でも 8000 しか持たない電話機がある)。a=fmtp は申し出のまま
            var events = offer.Formats.Where(f => string.Equals(f.Name, TelephoneEvent, StringComparison.OrdinalIgnoreCase)).ToList();
            var dtmf = events.FirstOrDefault(f => f.ClockRate == codec.ClockRate) ?? events.FirstOrDefault(f => f.ClockRate == 8000);
            if (dtmf is not null)
            {
                formats.Add(dtmf);
            }
            return new MediaDescription(
                "audio",
                port,
                offer.Protocol,
                formats,
                Tokens(formats),
                Reverse(offer.Direction),
                Crypto: answerCrypto is null ? null : [answerCrypto],
                // 答えの a=ptime は受けたい長さ。音は 20 ms ごとに回すので、申し出にあるときだけ 20 と書く (網は 20 を申し出るので同じ値になる)
                Ptime: offer.Ptime is null ? null : FrameMilliseconds);
        }
        return null;
    }

    /// <summary>相手から見た向きをこちらから見た向きにする (sendonly と recvonly を入れ替える)</summary>
    public static MediaDirection Reverse(MediaDirection direction) => direction switch
    {
        MediaDirection.SendOnly => MediaDirection.RecvOnly,
        MediaDirection.RecvOnly => MediaDirection.SendOnly,
        _ => direction,
    };

    static string[] Tokens(List<PayloadFormat> formats) =>
        [.. formats.Select(f => f.PayloadType.ToString(System.Globalization.CultureInfo.InvariantCulture))];

    static ulong NewSessionId() => (ulong)Random.Shared.NextInt64(1, long.MaxValue);
}
