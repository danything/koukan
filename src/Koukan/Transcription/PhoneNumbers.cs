using System.Text;

namespace Koukan.Transcription;

/// <summary>
/// 音声認識の結果の電話番号らしいところを数字にする。読み方によって漢数字や桁をまとめた数 (「四十六」) になり、頭の 0 が落ちることがある。
/// 「の」「、」などで区切った数の並びが 6 桁以上になるか、位取りの無い 1 つの数が 6 桁以上なら番号とみなし、区切りを - にする。
/// 9 桁か 10 桁で 0 から始まらないものは、落ちた 0 を足す (日本の番号は 0 から始まる 10 桁か 11 桁)。
/// 「,」は千の区切り (「1,234,567 円」) なので、番号の区切りとみなさない。
/// 「.」は、後ろが 4 桁のとき (「03-1234.5678」) だけ区切りとみなす。小数 4 桁の数 (「10.2000」) も当てはまるが、留守電ではまず出ない
/// </summary>
public static class PhoneNumbers
{
    const string Separators = "の、・ー－-‐− 　";

    /// <summary>数 1 つ (続いた数字・漢数字・位)。Start と End は元の字の範囲、Digits は数字にしたもの</summary>
    readonly record struct Number(int Start, int End, string Digits, bool Positional);

    public static string Normalize(string text)
    {
        var numbers = Numbers(text);
        var result = new StringBuilder();
        var at = 0;
        for (var i = 0; i < numbers.Count;)
        {
            // 区切りだけを挟んで続く数をまとめる
            var j = i + 1;
            while (j < numbers.Count && Separated(text.AsSpan(numbers[j - 1].End, numbers[j].Start - numbers[j - 1].End), numbers[j])) j++;
            var run = numbers.GetRange(i, j - i);
            if (Phone(run) is { } phone)
            {
                result.Append(text, at, run[0].Start - at).Append(phone);
                at = run[^1].End;
            }
            i = j;
        }
        return result.Append(text, at, text.Length - at).ToString();
    }

    static bool Separated(ReadOnlySpan<char> gap, Number next) =>
        gap.Length > 0 && (gap.IndexOfAnyExcept(Separators) < 0 || gap is "." && next.Digits.Length == 4);

    static string? Phone(List<Number> run)
    {
        var digits = run.Sum(n => n.Digits.Length);
        if (digits < 6 || run.Count == 1 && run[0].Positional) return null;
        var phone = string.Join('-', run.Select(n => n.Digits));
        return digits is 9 or 10 && phone[0] != '0' ? "0" + phone : phone;
    }

    static List<Number> Numbers(string text)
    {
        var list = new List<Number>();
        for (var i = 0; i < text.Length;)
        {
            var start = i;
            while (i < text.Length && (Digit(text[i]) >= 0 || Unit(text[i]) > 0 || text.AsSpan(i).StartsWith("ゼロ"))) i += text[i] == 'ゼ' ? 2 : 1;
            if (i == start)
            {
                i++;
                continue;
            }
            var s = text[start..i].Replace("ゼロ", "〇");
            // 頭の 0 は位取りの前でも数字のまま残す (ゼロ九十 → 090)
            var zeros = s.Length - s.TrimStart('〇', '零', '0', '０').Length;
            var rest = s[zeros..];
            var positional = rest.Any(c => Unit(c) > 0);
            var digits = new string('0', zeros) + (positional ? Positional(rest) : string.Concat(rest.Select(c => (char)('0' + Digit(c)))));
            list.Add(new Number(start, i, digits, positional));
        }
        return list;
    }

    /// <summary>位取りの漢数字 (千二百三十四 → 1234)</summary>
    static string Positional(string s)
    {
        long total = 0, current = -1;
        foreach (var c in s)
        {
            if (Unit(c) is > 0 and var unit)
            {
                total += (current < 0 ? 1 : current) * unit;
                current = -1;
            }
            else current = current < 0 ? Digit(c) : current * 10 + Digit(c);
        }
        return (total + Math.Max(current, 0)).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    static int Digit(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= '０' and <= '９' => c - '０',
        '〇' or '零' => 0,
        '一' => 1,
        '二' => 2,
        '三' => 3,
        '四' => 4,
        '五' => 5,
        '六' => 6,
        '七' => 7,
        '八' => 8,
        '九' => 9,
        _ => -1,
    };

    static int Unit(char c) => c switch { '十' => 10, '百' => 100, '千' => 1000, _ => 0 };
}
