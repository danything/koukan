using System.Globalization;
using System.Text;

namespace Koukan.Sip;

/// <summary>SIP のメッセージとバイト列の行き来 (RFC 3261 の 7 章・18 章)。トランスポートが使う</summary>
internal static class SipWire
{
    /// <summary>1 つのメッセージの大きさの上限 (頭と本文)。超えるものは読まない</summary>
    public const int MaxMessageSize = 64 * 1024;

    static readonly byte[] HeaderEnd = "\r\n\r\n"u8.ToArray();

    /// <summary>
    /// ストリーム (TLS) の先頭の 1 つの長さ。足りなければ 0。読めない (Content-Length が無い・大きすぎる) なら -1。
    /// 先頭の空行 (キープアライブの CRLF) は <paramref name="skip"/> に返し、長さに含めない
    /// </summary>
    /// <param name="searched">前に呼んだときに頭の終わりを探し終えたバイト数 (少しずつ届いても頭を何度も探し直さない)。初めは 0</param>
    /// <param name="needed">頭は読めて本文が足りないとき、skip を含めて要るバイト数 (それまで読み直さなくてよい)。ほかは 0</param>
    public static int FrameLength(ReadOnlySpan<byte> buffer, int searched, out int skip, out int needed)
    {
        skip = 0;
        needed = 0;
        while (skip + 1 < buffer.Length && buffer[skip] == '\r' && buffer[skip + 1] == '\n') skip += 2;
        var data = buffer[skip..];
        // 探し終えたところの終わりの 3 バイトは、続きと合わせて \r\n\r\n になりうる
        var from = Math.Clamp(searched - skip - (HeaderEnd.Length - 1), 0, data.Length);
        var end = data[from..].IndexOf(HeaderEnd);
        if (end >= 0) end += from;
        if (end < 0) return data.Length > MaxMessageSize ? -1 : 0;
        var head = ParseHead(Encoding.UTF8.GetString(data[..end]));
        if (head is null || head.Headers.Get("Content-Length") is not { } cl || !TryParseLength(cl, out var length) || length > MaxMessageSize) return -1;
        var total = end + HeaderEnd.Length + length;
        if (total > MaxMessageSize) return -1;
        if (data.Length >= total) return total;
        needed = skip + total;
        return 0;
    }

    /// <summary>
    /// 1 つのメッセージを読む。読めなければ null。
    /// UDP (<paramref name="datagram"/>) では Content-Length が無ければ残り全部が本文、多すぎる分は捨て、足りなければ読まない
    /// </summary>
    public static SipMessage? Parse(ReadOnlySpan<byte> data, bool datagram)
    {
        while (data.Length >= 2 && data[0] == '\r' && data[1] == '\n') data = data[2..];
        var end = data.IndexOf(HeaderEnd);
        if (end < 0 || data.Length > MaxMessageSize) return null;
        var message = ParseHead(Encoding.UTF8.GetString(data[..end]));
        if (message is null || !Valid(message)) return null;
        var rest = data[(end + HeaderEnd.Length)..];
        var length = rest.Length;
        if (message.Headers.Get("Content-Length") is { } cl)
        {
            if (!TryParseLength(cl, out length) || length > rest.Length) return null;
        }
        else if (!datagram) return null;
        message.Body = rest[..length].ToArray();
        return message;
    }

    static bool TryParseLength(string value, out int length) =>
        int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out length);

    /// <summary>開始行とヘッダー (折り返しを戻す)</summary>
    static SipMessage? ParseHead(string head)
    {
        // 折り返し (CRLF の後に空白) は空白 1 つとして読む
        var lines = head.Replace("\r\n ", " ").Replace("\r\n\t", " ").Split("\r\n");
        var message = ParseStartLine(lines[0]);
        if (message is null) return null;
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0) return null;
            var name = lines[i][..colon].TrimEnd(' ', '\t');
            if (!SipSyntax.IsToken(name)) return null;
            message.Headers.Add(name, lines[i][(colon + 1)..].Trim());
        }
        return message;
    }

    static SipMessage? ParseStartLine(string line)
    {
        if (line.StartsWith("SIP/", StringComparison.OrdinalIgnoreCase))
        {
            // SIP/2.0 SP 3 桁 SP 理由 (理由は空でもよい)
            var parts = line.Split(' ', 3);
            if (parts.Length < 2 || !IsVersion(parts[0]) || parts[1].Length != 3
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var code) || code is < 100 or > 699) return null;
            return new SipMessage { StatusCode = code, ReasonPhrase = parts.Length == 3 ? parts[2] : "" };
        }
        // メソッド SP Request-URI SP SIP/2.0 (空白は 1 つずつ)
        var words = line.Split(' ');
        if (words.Length != 3 || !SipSyntax.IsToken(words[0]) || !IsVersion(words[2])) return null;
        var uri = words[1];
        if (uri.Length == 0 || uri[0] == '<' || !uri.Contains(':')) return null;
        return new SipMessage { Method = words[0], RequestUri = uri };
    }

    static bool IsVersion(string s) => string.Equals(s, "SIP/2.0", StringComparison.OrdinalIgnoreCase);

    /// <summary>どのメッセージにも要るヘッダーがそろって読めるか (RFC 3261 の 8.1.1)</summary>
    static bool Valid(SipMessage m)
    {
        var h = m.Headers;
        if (h.Get("Call-ID") is not { Length: > 0 }) return false;
        if (h.Get("To") is not { } to || SipSyntax.ParseNameAddr(to) is null) return false;
        if (h.Get("From") is not { } from || SipSyntax.ParseNameAddr(from) is null) return false;
        if (!SipSyntax.TryParseCSeq(h.Get("CSeq"), out _, out var method)) return false;
        if (m.IsRequest && method != m.Method) return false;
        return h.Get("Via") is { } via && SipSyntax.ParseVia(SipSyntax.SplitList(via)[0]) is not null;
    }

    /// <summary>書く。Content-Length は本文から書き直す</summary>
    public static byte[] Serialize(SipMessage m)
    {
        var sb = new StringBuilder(512);
        if (m.IsRequest) sb.Append(m.Method).Append(' ').Append(m.RequestUri).Append(" SIP/2.0\r\n");
        else sb.Append("SIP/2.0 ").Append(m.StatusCode.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(m.ReasonPhrase).Append("\r\n");
        foreach (var (name, value) in m.Headers)
            if (!string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase))
                sb.Append(name).Append(": ").Append(value).Append("\r\n");
        sb.Append("Content-Length: ").Append(m.Body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n\r\n");
        var head = Encoding.UTF8.GetBytes(sb.ToString());
        var bytes = new byte[head.Length + m.Body.Length];
        head.CopyTo(bytes, 0);
        m.Body.Span.CopyTo(bytes.AsSpan(head.Length));
        return bytes;
    }
}
