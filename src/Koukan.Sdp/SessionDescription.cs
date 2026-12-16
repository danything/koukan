namespace Koukan.Sdp;

/// <summary>
/// SDP (RFC 8866) のうち、音声の通話に要るところ。読み書きと申し出・答え (RFC 3264) はこのプロジェクトが持つ。
/// SIP と RTP の型には依らない (通話の制御が間をつなぐ)
/// </summary>
/// <param name="SessionId">o= の sess-id</param>
/// <param name="Version">o= の sess-version。同じ通話で中身を変えるたびに 1 足す</param>
/// <param name="Address">セッションの c= の住所 (メディアごとの c= が無いときに使う)</param>
/// <param name="Media">m= の並び (順は申し出と答えでそろえる)</param>
public sealed record SessionDescription(ulong SessionId, ulong Version, string Address, IReadOnlyList<MediaDescription> Media)
{
    /// <summary>読む。読めなければ <see cref="FormatException"/> (Sdp の担当が作る)</summary>
    public static SessionDescription Parse(string text) => throw new NotImplementedException();

    /// <summary>書く (行の終わりは CRLF。Sdp の担当が作る)</summary>
    public string Format() => throw new NotImplementedException();

    /// <summary>
    /// この申し出への答え (RFC 3264)。音声の m= 1 つに <paramref name="supported"/> の中から最初に合うもの (名前 (大文字と小文字は区別しない)・時計・音の数で比べ、
    /// ペイロード型は申し出のもの) と、同じ時計の telephone-event を選ぶ。ほかの m= は Port 0 で返す。合うものが無ければ null (488 で断る。Sdp の担当が作る)
    /// </summary>
    /// <param name="crypto">こちらの鍵 (RTP/SAVP のとき。suite と tag は申し出から選んだものに合わせる)。RTP/AVP なら null</param>
    public SessionDescription? Answer(IReadOnlyList<PayloadFormat> supported, string address, int port, SdpCrypto? crypto) => throw new NotImplementedException();
}

/// <param name="Kind">audio・video など</param>
/// <param name="Port">0 なら断った m=</param>
/// <param name="Protocol">RTP/AVP か RTP/SAVP (SRTP)</param>
/// <param name="Formats">申し出る順 (良いものから)。telephone-event もここに入る</param>
/// <param name="FormatTokens">m= の書式の字句のまま (断る m= を同じ書式で返すため)</param>
/// <param name="Address">この m= の c= の住所。無ければ null (セッションのものを使う)</param>
/// <param name="Crypto">a=crypto (SDES、RFC 4568)。RTP/SAVP のときだけ</param>
/// <param name="Ptime">a=ptime (ms)。無ければ null</param>
public sealed record MediaDescription(
    string Kind,
    int Port,
    string Protocol,
    IReadOnlyList<PayloadFormat> Formats,
    IReadOnlyList<string> FormatTokens,
    MediaDirection Direction,
    string? Address = null,
    IReadOnlyList<SdpCrypto>? Crypto = null,
    int? Ptime = null);

/// <summary>m= のペイロード型 1 つと、その a=rtpmap・a=fmtp</summary>
public sealed record PayloadFormat(int PayloadType, string Name, int ClockRate, int Channels = 1, string? Fmtp = null)
{
    /// <summary>a=rtpmap の値 (ペイロード型の後ろ)</summary>
    public string Rtpmap => Channels == 1 ? $"{Name}/{ClockRate}" : $"{Name}/{ClockRate}/{Channels}";
}

/// <summary>a=crypto の値。<paramref name="KeyParams"/> は「inline:」の後ろ (base64 の鍵と塩、| の続き) をそのまま持つ</summary>
public sealed record SdpCrypto(int Tag, string Suite, string KeyParams);

/// <summary>a=sendrecv など。書いていなければ SendRecv</summary>
public enum MediaDirection
{
    SendRecv,
    SendOnly,
    RecvOnly,
    Inactive,
}
