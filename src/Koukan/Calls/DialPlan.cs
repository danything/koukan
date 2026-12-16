using System.Text.RegularExpressions;
using Koukan.Data;

namespace Koukan.Calls;

/// <summary>内線からかけた番号の行き先 (<see cref="DialPlan.Route"/>)</summary>
public abstract record DialRoute;

/// <summary>ほかの内線を鳴らす</summary>
public sealed record ToExtension(string Extension) : DialRoute;

/// <summary>HGW から外へ。緊急通報なら時刻を残す (<see cref="EmergencyLog"/>) </summary>
public sealed record ToHgw(string Number, bool Emergency) : DialRoute;

/// <summary>断る (403 は許していない・止めている番号、404 は知らない番号)</summary>
public sealed record Refused(int StatusCode) : DialRoute;

/// <summary>
/// 内線からの発信の決まり (docs/architecture.md の「番号」)。FAX を送るときも通す。
/// <list type="bullet">
/// <item>内線の番号はその内線へ</item>
/// <item>緊急通報 (110・118・119。184・186 付きも) は、外線を許していない内線からも必ず HGW へ (端末設備等規則 32 条の 6)</item>
/// <item>国際 (010)・ナビダイヤル (0570)・0990 は 184・186 を付けても断る。00 は 184・186 を付けたときも断る</item>
/// <item>ほかの 0 か 1 から始まる番号は、外線を許した内線からだけ HGW へ</item>
/// </list>
/// </summary>
public static partial class DialPlan
{
    // $ は終わりの改行の前でも当たるので \z で終わりを見る
    [GeneratedRegex(@"^(18[46])?11[089]\z")]
    private static partial Regex EmergencyNumber();

    // 184・186 を重ねても (1861840570 など) 断る
    [GeneratedRegex("^(18[46])*(00|010|0570|0990)")]
    private static partial Regex Blocked();

    /// <summary>0 の次が 1〜9 で 4 桁以上か、1 から始まる 3 桁以上</summary>
    [GeneratedRegex(@"^(0[1-9][0-9]{2,}|1[0-9]{2,})\z")]
    private static partial Regex Outside();

    public static bool IsEmergency(string number) => EmergencyNumber().IsMatch(number);

    /// <summary>緊急通報を内線より先に見る (内線の番号の設定で緊急通報を吸わない)</summary>
    /// <param name="outbound">かけた内線に外線を許しているか (FAX を送るときは true)</param>
    public static DialRoute Route(string number, IReadOnlyCollection<string> extensions, bool outbound)
    {
        if (IsEmergency(number)) return new ToHgw(number, Emergency: true);
        if (extensions.Contains(number)) return new ToExtension(number);
        if (Blocked().IsMatch(number)) return new Refused(403);
        if (!Outside().IsMatch(number)) return new Refused(404);
        return outbound ? new ToHgw(number, Emergency: false) : new Refused(403);
    }
}

/// <summary>
/// 最後に緊急通報をかけた・切れた時刻 (DB の setting の <c>emergency</c>)。その後 30 分の着信は、緊急機関からの呼び返しに出るため留守電に回さない
/// </summary>
public sealed class EmergencyLog(Db db, TimeProvider time)
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(30);

    /// <summary>かけたときと切れたときに呼ぶ</summary>
    public void Mark()
    {
        using var c = db.Open();
        c.Execute("INSERT INTO setting (key, value) VALUES ('emergency', @value) ON CONFLICT (key) DO UPDATE SET value = excluded.value",
            new { value = time.GetUtcNow().ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture) });
    }

    /// <summary>緊急通報の後 30 分の中か。DB を読めなければ中とする (呼び返しを留守電に回さない)</summary>
    public bool Recent()
    {
        string? value;
        try
        {
            using var c = db.Open();
            value = c.ExecuteScalar<string?>("SELECT value FROM setting WHERE key = 'emergency'");
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
        {
            return true;
        }
        // 壊れた値は無いものとする。時計が進んでいた間に残した未来の時刻は、30 分を超えて効かせない
        return long.TryParse(value, out var at) && at >= 0 && at <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            && (time.GetUtcNow() - DateTimeOffset.FromUnixTimeSeconds(at)).Duration() < Window;
    }
}
