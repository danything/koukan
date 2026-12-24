using System.Text.RegularExpressions;

namespace Koukan.Sip;

/// <summary>ヘッダーの ;name=value の並び (届いた順。名前は大文字と小文字を区別しない)</summary>
internal sealed class SipParams(List<KeyValuePair<string, string?>> items)
{
    public static readonly SipParams Empty = new([]);

    /// <summary>値。無いか値の無い名前だけなら null</summary>
    public string? Get(string name) =>
        items.Find(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
}

/// <summary>From・To・Contact・Route の 1 つ (name-addr か addr-spec と、その後の ;params)</summary>
internal sealed record SipNameAddr(string? DisplayName, string Uri, SipParams Params)
{
    public string? Tag => Params.Get("tag");
}

/// <summary>Via の 1 つ</summary>
internal sealed record SipVia(string Transport, string Host, int? Port, SipParams Params)
{
    public string? Branch => Params.Get("branch");

    /// <summary>トランザクションを見分ける sent-by (host:port)</summary>
    public string SentBy => Port is { } p ? $"{Host}:{p}" : Host;
}

/// <summary>sip: か sips: の URI のうち、使うところ</summary>
internal sealed record SipUri(string Scheme, string? User, string Host, int? Port, SipParams Params);

/// <summary>SIP の値の読み方 (RFC 3261 の 25 章のうち、使うところ)</summary>
internal static partial class SipSyntax
{
    /// <summary>トークンの文字 (RFC 3261 の 25.1)</summary>
    public static bool IsToken(ReadOnlySpan<char> s)
    {
        if (s.IsEmpty) return false;
        foreach (var c in s)
            if (!(char.IsAsciiLetterOrDigit(c) || "-.!%*_+`'~".Contains(c))) return false;
        return true;
    }

    /// <summary>カンマで並んだ値を分ける (引用符と &lt;&gt; の中のカンマでは分けない)</summary>
    public static List<string> SplitList(string value)
    {
        var parts = new List<string>();
        var start = 0;
        var angle = false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '"')
            {
                i = SkipQuoted(value, i);
                if (i < 0) break;
            }
            else if (c == '<') angle = true;
            else if (c == '>') angle = false;
            else if (c == ',' && !angle)
            {
                parts.Add(value[start..i].Trim());
                start = i + 1;
            }
        }
        parts.Add(value[start..].Trim());
        return parts;
    }

    /// <summary>s[start] の '"' から閉じる '"' の位置へ。閉じていなければ -1</summary>
    static int SkipQuoted(string s, int start)
    {
        for (var i = start + 1; i < s.Length; i++)
        {
            if (s[i] == '\\') i++;
            else if (s[i] == '"') return i;
        }
        return -1;
    }

    /// <summary>";a=1;b" の形を読む。先頭は ';' か空。名前の無いもの (";;") は読めない</summary>
    public static SipParams? ParseParams(string s)
    {
        s = s.Trim();
        if (s.Length == 0) return SipParams.Empty;
        if (s[0] != ';') return null;
        var items = new List<KeyValuePair<string, string?>>();
        var i = 1;
        while (true)
        {
            var end = i;
            while (end < s.Length && s[end] != ';')
            {
                if (s[end] == '"')
                {
                    end = SkipQuoted(s, end);
                    if (end < 0) return null;
                }
                end++;
            }
            var part = s[i..end];
            var eq = part.IndexOf('=');
            var name = (eq < 0 ? part : part[..eq]).Trim();
            if (!IsToken(name)) return null;
            string? value = null;
            if (eq >= 0)
            {
                value = part[(eq + 1)..].Trim();
                if (value.Length >= 2 && value[0] == '"') value = Unquote(value);
                else if (value.Length == 0 || value.Any(char.IsWhiteSpace)) return null;
            }
            items.Add(new(name, value));
            if (end >= s.Length) break;
            i = end + 1;
        }
        return new SipParams(items);
    }

    static string Unquote(string quoted)
    {
        var sb = new System.Text.StringBuilder(quoted.Length);
        for (var i = 1; i < quoted.Length - 1; i++)
        {
            if (quoted[i] == '\\' && i + 1 < quoted.Length - 1) i++;
            sb.Append(quoted[i]);
        }
        return sb.ToString();
    }

    /// <summary>From・To・Contact などの 1 つを読む。読めなければ null</summary>
    public static SipNameAddr? ParseNameAddr(string value)
    {
        var s = value.Trim();
        string? display = null;
        string uri;
        string rest;
        var i = 0;
        if (s.StartsWith('"'))
        {
            var close = SkipQuoted(s, 0);
            if (close < 0) return null;
            display = Unquote(s[..(close + 1)]);
            i = close + 1;
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (i >= s.Length || s[i] != '<') return null;
        }
        else
        {
            // 引用符の中の '<' (+sip.instance="<urn:...>" など) は数えない
            var lt = -1;
            for (var j = 0; j < s.Length && lt < 0; j++)
            {
                if (s[j] == '"') j = SkipQuoted(s, j);
                if (j < 0) return null;
                if (s[j] == '<') lt = j;
            }
            if (lt >= 0)
            {
                var name = s[..lt].Trim();
                // 引用符の無い表示名はトークンを空白で並べたもの
                foreach (var word in name.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
                    if (!IsToken(word)) return null;
                display = name.Length == 0 ? null : name;
                i = lt;
            }
        }
        if (i < s.Length && s[i] == '<')
        {
            var gt = s.IndexOf('>', i);
            if (gt < 0) return null;
            uri = s[(i + 1)..gt].Trim();
            rest = s[(gt + 1)..];
        }
        else
        {
            // addr-spec。';' の後はヘッダーの params (URI の params ではない)
            var semi = s.IndexOf(';');
            uri = (semi < 0 ? s : s[..semi]).Trim();
            rest = semi < 0 ? "" : s[semi..];
        }
        if (uri.Length == 0 || uri.Any(char.IsWhiteSpace) || !uri.Contains(':')) return null;
        var ps = ParseParams(rest);
        return ps is null ? null : new SipNameAddr(display, uri, ps);
    }

    /// <summary>sip: か tel: の URI の番号 (ユーザー)</summary>
    public static string? NumberOf(SipNameAddr a) =>
        a.Uri.StartsWith("tel:", StringComparison.OrdinalIgnoreCase) ? a.Uri[4..].Split(';')[0] : ParseUri(a.Uri)?.User;

    [GeneratedRegex(@"\s*/\s*")]
    private static partial Regex SlashWithSpace();

    /// <summary>Via の 1 つ (SIP/2.0/UDP host:port;params) を読む</summary>
    public static SipVia? ParseVia(string value)
    {
        var semi = value.IndexOf(';');
        var head = SlashWithSpace().Replace((semi < 0 ? value : value[..semi]).Trim(), "/");
        var words = head.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length != 2) return null;
        var proto = words[0].Split('/');
        if (proto.Length != 3 || !string.Equals(proto[0], "SIP", StringComparison.OrdinalIgnoreCase) || proto[1] != "2.0" || !IsToken(proto[2])) return null;
        if (!TrySplitHostPort(words[1], out var host, out var port)) return null;
        var ps = ParseParams(semi < 0 ? "" : value[semi..]);
        return ps is null ? null : new SipVia(proto[2].ToUpperInvariant(), host, port, ps);
    }

    /// <summary>host か host:port ([v6]:port も)</summary>
    static bool TrySplitHostPort(string s, out string host, out int? port)
    {
        host = s;
        port = null;
        var colon = s.StartsWith('[') ? s.IndexOf("]:", StringComparison.Ordinal) + 1 : s.LastIndexOf(':');
        if (colon > 0)
        {
            if (!int.TryParse(s.AsSpan(colon + 1), System.Globalization.NumberStyles.None, null, out var p) || p is < 1 or > 65535) return false;
            host = s[..colon];
            port = p;
        }
        return host.Length > 0;
    }

    /// <summary>CSeq (番号とメソッド)。番号は 2^31 未満</summary>
    public static bool TryParseCSeq(string? value, out uint number, out string method)
    {
        number = 0;
        method = "";
        if (value is null) return false;
        var words = value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length != 2 || !uint.TryParse(words[0], System.Globalization.NumberStyles.None, null, out number) || number >= 1u << 31) return false;
        method = words[1];
        return IsToken(method);
    }

    /// <summary>sip:user@host:port;params?headers を読む。sip・sips でなければ null</summary>
    public static SipUri? ParseUri(string uri)
    {
        var colon = uri.IndexOf(':');
        if (colon < 0) return null;
        var scheme = uri[..colon].ToLowerInvariant();
        if (scheme is not ("sip" or "sips")) return null;
        var rest = uri[(colon + 1)..];
        var q = rest.IndexOf('?');
        if (q >= 0) rest = rest[..q];
        string? user = null;
        var at = rest.LastIndexOf('@');
        if (at >= 0)
        {
            var info = rest[..at];
            var pw = info.IndexOf(':');
            user = Uri.UnescapeDataString(pw < 0 ? info : info[..pw]);
            rest = rest[(at + 1)..];
        }
        var semi = rest.IndexOf(';');
        if (!TrySplitHostPort(semi < 0 ? rest : rest[..semi], out var host, out var port)) return null;
        var ps = ParseParams(semi < 0 ? "" : rest[semi..]);
        return ps is null ? null : new SipUri(scheme, user, host, port, ps);
    }
}
