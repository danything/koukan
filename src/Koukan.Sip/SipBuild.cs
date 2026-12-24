using System.Security.Cryptography;

namespace Koukan.Sip;

/// <summary>メッセージを組む部品 (印・応答・理由の文)</summary>
internal static class SipBuild
{
    /// <summary>RFC 3261 の magic cookie で始まる branch</summary>
    public static string NewBranch() => "z9hG4bK" + Hex(10);

    public static string NewTag() => Hex(6);

    public static string NewCallId() => Hex(16);

    static string Hex(int bytes) => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(bytes));

    /// <summary>
    /// 要求への応答 (Via・From・To・Call-ID・CSeq を写す)。100 のほかは、To に tag が無ければ付ける (RFC 3261 の 8.2.6.2)。
    /// tag は <paramref name="toTag"/> (ダイアログのもの)、無ければ新しく作る
    /// </summary>
    public static SipMessage Response(SipMessage request, int code, string? toTag = null)
    {
        var r = new SipMessage { StatusCode = code, ReasonPhrase = Reason(code) };
        foreach (var via in request.Headers.GetAll("Via")) r.Headers.Add("Via", via);
        r.Headers.Add("From", request.Headers.Get("From")!);
        var to = request.Headers.Get("To")!;
        if (code > 100 && SipSyntax.ParseNameAddr(to)?.Tag is null) to += ";tag=" + (toTag ?? NewTag());
        r.Headers.Add("To", to);
        r.Headers.Add("Call-ID", request.Headers.Get("Call-ID")!);
        r.Headers.Add("CSeq", request.Headers.Get("CSeq")!);
        return r;
    }

    public static string Reason(int code) => code switch
    {
        100 => "Trying",
        180 => "Ringing",
        183 => "Session Progress",
        200 => "OK",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        407 => "Proxy Authentication Required",
        408 => "Request Timeout",
        422 => "Session Interval Too Small",
        423 => "Interval Too Brief",
        480 => "Temporarily Unavailable",
        481 => "Call/Transaction Does Not Exist",
        486 => "Busy Here",
        487 => "Request Terminated",
        488 => "Not Acceptable Here",
        491 => "Request Pending",
        500 => "Server Internal Error",
        501 => "Not Implemented",
        503 => "Service Unavailable",
        603 => "Decline",
        _ => "Unknown",
    };

    /// <summary>Warning の文 (RFC 3261 の 20.43)</summary>
    public static string WarningText(int code) => code switch
    {
        300 => "Incompatible network protocol",
        302 => "Incompatible transport protocol",
        304 => "Media type not available",
        305 => "Incompatible media format",
        _ => "Miscellaneous warning",
    };

    /// <summary>最初の Via (ほかの Via が同じ行にカンマで並んでいても)</summary>
    public static SipVia TopVia(SipMessage m) => SipSyntax.ParseVia(SipSyntax.SplitList(m.Headers.Get("Via")!)[0])!;

    /// <summary>最初の Contact の URI (ダイアログの相手の宛先)。無いか読めなければ null</summary>
    public static string? ContactUri(SipMessage m) =>
        m.Headers.Get("Contact") is { } c ? SipSyntax.ParseNameAddr(SipSyntax.SplitList(c)[0])?.Uri : null;

    public static (uint Number, string Method) CSeq(SipMessage m)
    {
        SipSyntax.TryParseCSeq(m.Headers.Get("CSeq"), out var number, out var method);
        return (number, method);
    }
}
