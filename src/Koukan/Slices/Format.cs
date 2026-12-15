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
        Outcomes.FaxSending or Outcomes.FaxSent or Outcomes.FaxBusy or Outcomes.FaxSendFailed => $"FAX {Sent(c)}",
        var o => o,
    };

    /// <summary>送った FAX の状態 (FAX の一覧は「FAX」を付けずに出す)</summary>
    public static string Sent(Call c) => c.Outcome switch
    {
        Outcomes.FaxSending => "送信中",
        Outcomes.FaxSent => $"送信 ({c.Pages} 枚)",
        Outcomes.FaxBusy => "送れず (話し中)",
        _ => FaxReason(c.Error) is { } why ? $"送れず ({why})" : "送れず",
    };

    /// <summary>
    /// FAX を送れなかったわけを短い日本語に。Asterisk の FAXSTATUSSTRING (spandsp の英語) と、FaxSender が切れた理由から書いた文を読む。
    /// 当てはまらなければ null (画面は「送れず」だけ。元の文はログと DB に残る)
    /// </summary>
    public static string? FaxReason(string? error) => error?.ToLowerInvariant() switch
    {
        null => null,
        var e when e.Contains("busy", StringComparison.Ordinal) => "話し中",
        var e when e.Contains("相手が出ません", StringComparison.Ordinal) => "相手が出ない",
        var e when e.Contains("断られ", StringComparison.Ordinal) => "断られた",
        // T0・T1 の時間切れ: 相手が FAX の信号を返さない (人や留守電が出た)
        var e when e.Contains("waiting for initial communication", StringComparison.Ordinal) || e.Contains("waiting for the first message", StringComparison.Ordinal) => "相手が FAX でない",
        var e when e.Contains("hungup", StringComparison.Ordinal) || e.Contains("hang up", StringComparison.Ordinal) || e.Contains("dropped", StringComparison.Ordinal) || e.Contains("途中で", StringComparison.Ordinal) => "途中で切れた",
        _ => null,
    };
}
