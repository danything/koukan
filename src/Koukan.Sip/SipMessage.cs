using System.Collections;

namespace Koukan.Sip;

/// <summary>
/// SIP のメッセージ (RFC 3261 の 7 章)。要求なら <see cref="Method"/> と <see cref="RequestUri"/>、応答なら <see cref="StatusCode"/> と <see cref="ReasonPhrase"/>。
/// 読み書き (バイト列との行き来) はトランスポートが持つ
/// </summary>
public sealed class SipMessage
{
    public string? Method { get; init; }

    public string? RequestUri { get; init; }

    public int StatusCode { get; init; }

    public string? ReasonPhrase { get; init; }

    public bool IsRequest => Method is not null;

    public SipHeaders Headers { get; } = new();

    /// <summary>本文 (SDP など)。Content-Length はトランスポートが書く</summary>
    public ReadOnlyMemory<byte> Body { get; set; }
}

/// <summary>
/// ヘッダーの並び (届いた順を保つ)。名前は大文字と小文字を区別せず、短い形 (i・f・t・v など) は長い形にそろえる。
/// 1 行にカンマで並んだ値 (Via など) を分けるのは読む側
/// </summary>
public sealed class SipHeaders : IEnumerable<KeyValuePair<string, string>>
{
    /// <summary>RFC 3261 の 7.3.3 の短い形</summary>
    static readonly Dictionary<string, string> Compact = new(StringComparer.OrdinalIgnoreCase)
    {
        ["i"] = "Call-ID",
        ["m"] = "Contact",
        ["e"] = "Content-Encoding",
        ["l"] = "Content-Length",
        ["c"] = "Content-Type",
        ["f"] = "From",
        ["s"] = "Subject",
        ["k"] = "Supported",
        ["t"] = "To",
        ["v"] = "Via",
    };

    readonly List<KeyValuePair<string, string>> items = [];

    public void Add(string name, string value) => items.Add(new(Normalize(name), value));

    /// <summary>同じ名前を消してから足す</summary>
    public void Set(string name, string value)
    {
        Remove(name);
        Add(name, value);
    }

    public void Remove(string name)
    {
        name = Normalize(name);
        items.RemoveAll(h => Same(h.Key, name));
    }

    /// <summary>最初の値。無ければ null</summary>
    public string? Get(string name)
    {
        name = Normalize(name);
        foreach (var h in items)
            if (Same(h.Key, name)) return h.Value;
        return null;
    }

    public IEnumerable<string> GetAll(string name)
    {
        name = Normalize(name);
        return items.Where(h => Same(h.Key, name)).Select(h => h.Value);
    }

    public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => items.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    static string Normalize(string name) => Compact.GetValueOrDefault(name, name);

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
