using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace Koukan.Sip;

/// <summary>
/// 締め出し。ダイジェスト認証に続けて失敗したら、その住所とクライアント証明書を、しばらく受け付けない
/// (住所はつないだらすぐ切り、証明書は要求を 403 で断る)。
/// 証明書の無い・合わないつながりは、パスワードを試す前に切るので数えない (SIPIS や CGNAT の住所を他人が締め出せないように)
/// </summary>
/// <param name="maxFailures">これだけ続けて失敗したら締め出す</param>
/// <param name="window">失敗を数える間 (最初の失敗からこれだけ経ったら数え直す)</param>
/// <param name="banFor">締め出す長さ</param>
public sealed class SipBans(TimeProvider time, int maxFailures = 5, TimeSpan? window = null, TimeSpan? banFor = null)
{
    sealed class Entry
    {
        public int Failures;
        public DateTimeOffset First;
        public DateTimeOffset? Until;
    }

    /// <summary>覚えておく数の上限 (締め出していないものの古いものから忘れる)</summary>
    const int MaxEntries = 10_000;

    readonly TimeSpan window = window ?? TimeSpan.FromMinutes(10);
    readonly TimeSpan banFor = banFor ?? TimeSpan.FromHours(1);
    readonly Dictionary<string, Entry> entries = [];
    readonly Lock gate = new();

    public SipBans()
        : this(TimeProvider.System)
    {
    }

    /// <summary>締め出しが始まったとき (住所か "cert:指紋"。ログに出す)</summary>
    public event Action<string>? Banned;

    public bool IsBanned(IPAddress address) => IsBanned(Key(address));

    public void Fail(IPAddress address) => Fail(Key(address));

    internal bool IsBanned(X509Certificate2 certificate) => IsBanned(Key(certificate));

    internal void Fail(X509Certificate2 certificate) => Fail(Key(certificate));

    /// <summary>認証が通ったら数え直す (締め出し中は消さない)</summary>
    internal void Succeed(IPAddress address, X509Certificate2 certificate)
    {
        var now = time.GetUtcNow();
        lock (gate)
            foreach (var key in new[] { Key(address), Key(certificate) })
                if (entries.TryGetValue(key, out var e) && !(e.Until > now)) entries.Remove(key);
    }

    bool IsBanned(string key)
    {
        lock (gate) return entries.TryGetValue(key, out var e) && e.Until > time.GetUtcNow();
    }

    void Fail(string key)
    {
        var now = time.GetUtcNow();
        var banned = false;
        lock (gate)
        {
            if (!entries.TryGetValue(key, out var e))
            {
                if (entries.Count >= MaxEntries) Prune(now);
                entries[key] = e = new Entry { First = now };
            }
            else if (now - e.First > window && !(e.Until > now))
            {
                e.Failures = 0;
                e.First = now;
            }
            if (++e.Failures >= maxFailures && !(e.Until > now))
            {
                e.Until = now + banFor;
                banned = true;
            }
        }
        if (banned) Banned?.Invoke(key);
    }

    /// <summary>締め出していないものを古いものから忘れる。締め出し中のものは期限まで残す</summary>
    void Prune(DateTimeOffset now)
    {
        foreach (var (key, _) in entries.Where(p => !(p.Value.Until > now)).OrderBy(p => p.Value.First).Take(MaxEntries / 10).ToList())
            entries.Remove(key);
    }

    /// <summary>IPv6 は /64 ごと (回線は /64 を丸ごと持つので、1 つずつでは替えて逃げられる)</summary>
    static string Key(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (a.AddressFamily != AddressFamily.InterNetworkV6) return a.ToString();
        var bytes = a.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    static string Key(X509Certificate2 c) => "cert:" + c.Thumbprint;
}
