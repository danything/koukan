using Koukan.Data;

namespace Koukan.Slices;

/// <summary>画面に出す値の形。時刻は日本時間に固定する (夏時間が無いので +9 時間)</summary>
public static class Format
{
    static readonly TimeSpan Japan = TimeSpan.FromHours(9);
    static readonly string[] Days = ["日", "月", "火", "水", "木", "金", "土"];

    public static string Time(long ms)
    {
        var t = DateTimeOffset.FromUnixTimeMilliseconds(ms).ToOffset(Japan);
        return $"{t.Month}/{t.Day} ({Days[(int)t.DayOfWeek]}) {t.Hour:00}:{t.Minute:00}";
    }

    public static string Who(Call c) => (c.Name, c.Number) switch
    {
        ("", "") => "番号非通知",
        ("", var n) => n,
        (var name, "") => name,
        var (name, n) => $"{name} ({n})",
    };

    public static string Outcome(Call c) => c.Outcome switch
    {
        Outcomes.Ringing => "着信中",
        Outcomes.Answered => c.AnsweredBy is { } by ? $"{by} が応答" : "応答",
        Outcomes.Missed => "不在",
        Outcomes.Voicemail => "留守電",
        Outcomes.FaxReceiving => "FAX を受信中",
        Outcomes.Fax => "FAX",
        Outcomes.FaxFailed => "FAX (受けられず)",
        Outcomes.FaxSending => "FAX を送信中",
        Outcomes.FaxSent => $"FAX を送った ({c.Pages} 枚)",
        Outcomes.FaxBusy => "FAX を送れず (話し中)",
        Outcomes.FaxSendFailed => $"FAX を送れず ({c.Error})",
        var o => o,
    };
}
