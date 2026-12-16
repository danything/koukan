using System.Net;

namespace Koukan.Sip;

/// <summary>
/// 締め出し。TLS のつながりと認証に続けて失敗した住所を、しばらく受け付けない (つないできたらすぐ切る)。
/// 失敗は、クライアント証明書が無い・自前の CA のものでない・どの内線のものでもない、ダイジェスト認証が合わない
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

    /// <summary>覚えておく住所の数の上限 (古いものから忘れる)</summary>
    const int MaxEntries = 10_000;

    readonly TimeSpan window = window ?? TimeSpan.FromMinutes(10);
    readonly TimeSpan banFor = banFor ?? TimeSpan.FromHours(1);
    readonly Dictionary<IPAddress, Entry> entries = [];
    readonly Lock gate = new();

    public SipBans()
        : this(TimeProvider.System)
    {
    }

    /// <summary>締め出し中が始まったとき (ログに出す)</summary>
    public event Action<IPAddress>? Banned;

    public bool IsBanned(IPAddress address)
    {
        address = Normalize(address);
        lock (gate) return entries.TryGetValue(address, out var e) && e.Until > time.GetUtcNow();
    }

    public void Fail(IPAddress address)
    {
        address = Normalize(address);
        var now = time.GetUtcNow();
        var banned = false;
        lock (gate)
        {
            if (!entries.TryGetValue(address, out var e))
            {
                if (entries.Count >= MaxEntries) Prune(now);
                entries[address] = e = new Entry { First = now };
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
        if (banned) Banned?.Invoke(address);
    }

    /// <summary>認証が通ったら数え直す</summary>
    public void Succeed(IPAddress address)
    {
        address = Normalize(address);
        lock (gate)
            if (entries.TryGetValue(address, out var e) && !(e.Until > time.GetUtcNow())) entries.Remove(address);
    }

    void Prune(DateTimeOffset now)
    {
        foreach (var (a, _) in entries.Where(p => !(p.Value.Until > now)).OrderBy(p => p.Value.First).Take(MaxEntries / 10).ToList())
            entries.Remove(a);
        // 全部が締め出し中なら、早く終わるものから忘れる
        if (entries.Count >= MaxEntries)
            foreach (var (a, _) in entries.OrderBy(p => p.Value.Until).Take(MaxEntries / 10).ToList())
                entries.Remove(a);
    }

    static IPAddress Normalize(IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;
}
