using System.Globalization;

namespace Koukan.Sip;

/// <summary>セッションタイマ (RFC 4028) のヘッダーの読み書き。動かすのは <see cref="SipDialog"/></summary>
internal static class SipSessionTimer
{
    /// <summary>こちらから求める間隔 (秒。RFC 4028 の 4 章の勧め)</summary>
    public const int DefaultInterval = 1800;

    /// <summary>受ける間隔の下限 (秒。RFC 4028 の 4 章)</summary>
    public const int MinSE = 90;

    /// <summary>受ける間隔の上限 (1 日)。相手の大きすぎる値でタイマが動かなくならないように丸める</summary>
    public const int MaxInterval = 86_400;

    /// <summary>Supported か Require に timer がある</summary>
    public static bool Supports(SipMessage m) =>
        m.Headers.GetAll("Supported").Concat(m.Headers.GetAll("Require")).SelectMany(SipSyntax.SplitList)
            .Any(t => t.Equals("timer", StringComparison.OrdinalIgnoreCase));

    /// <summary>Session-Expires の間隔と refresher (uac・uas。無ければ null)。無いか読めなければ null</summary>
    public static (int Interval, string? Refresher)? Parse(SipMessage m)
    {
        var value = m.Headers.Get("Session-Expires") ?? m.Headers.Get("x");
        if (value is null) return null;
        var parts = value.Split(';', StringSplitOptions.TrimEntries);
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var interval) || interval <= 0) return null;
        var refresher = parts.Skip(1).Select(p => p.Split('=', 2, StringSplitOptions.TrimEntries))
            .FirstOrDefault(p => p.Length == 2 && p[0].Equals("refresher", StringComparison.OrdinalIgnoreCase))?[1].ToLowerInvariant();
        return (Math.Min(interval, MaxInterval), refresher is "uac" or "uas" ? refresher : null);
    }

    /// <summary>間隔が下限より短い要求への 422 (Min-SE を付ける)。短くなければ null</summary>
    public static SipMessage? TooBrief(SipMessage request)
    {
        if (Parse(request) is not { Interval: < MinSE }) return null;
        var r = SipBuild.Response(request, 422);
        r.Headers.Add("Min-SE", MinSE.ToString(CultureInfo.InvariantCulture));
        return r;
    }

    /// <summary>
    /// 届いた要求 (INVITE・re-INVITE・UPDATE) への 2xx に Supported: timer を書き (UNI 別表 1 の付表 ii-10 の 8、ii-11 の 4、ii-12 の 3)、
    /// タイマのヘッダーを付ける (RFC 4028 の 9 章)。<paramref name="start"/> でない (出る前の UPDATE) か、相手が timer を持たず Session-Expires も無ければ張らずに null。
    /// refresher は要求のものに従い、無ければ相手 (uac)。
    /// 相手が timer を持たないのに Session-Expires がある (途中の要素が足した) なら、こちらが更新する (uas、Require は付けない)
    /// </summary>
    public static (int Interval, bool LocalRefresh)? Answer(SipMessage request, SipMessage ok, bool start)
    {
        ok.Headers.Add("Supported", "timer");
        var asked = Parse(request);
        var supported = Supports(request);
        if (!supported && asked is null) return null;
        var interval = asked?.Interval ?? DefaultInterval;
        var refresher = supported ? asked?.Refresher ?? "uac" : "uas";
        ok.Headers.Add("Session-Expires", $"{interval.ToString(CultureInfo.InvariantCulture)};refresher={refresher}");
        if (supported) ok.Headers.Add("Require", "timer");
        return start ? (interval, refresher == "uas") : null;
    }

    /// <summary>こちらが送る要求 (INVITE・更新の UPDATE) に付ける</summary>
    public static void Offer(SipMessage request, int interval, bool withRefresher)
    {
        request.Headers.Add("Supported", "timer");
        request.Headers.Add("Session-Expires", interval.ToString(CultureInfo.InvariantCulture) + (withRefresher ? ";refresher=uac" : ""));
    }

    /// <summary>こちらが送った要求への 2xx から。タイマが無ければ null。refresher が uac (無ければ uac とみなす) ならこちらが更新する</summary>
    public static (int Interval, bool LocalRefresh)? FromAnswer(SipMessage ok) =>
        Parse(ok) is { } se ? (se.Interval, se.Refresher != "uas") : null;
}
