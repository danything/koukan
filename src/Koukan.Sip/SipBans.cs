using System.Security.Cryptography.X509Certificates;

namespace Koukan.Sip;

/// <summary>
/// 締め出し。ダイジェスト認証に続けて失敗したクライアント証明書を、しばらく受け付けない (つながりを切り、要求は 403 で断る)。
/// 住所では数えない (SIPIS や CGNAT の共有の住所を他人が締め出せないように)。証明書の無い・合わないつながりはパスワードを試す前に切る。
/// 数えるのは自前の CA の証明書だけなので、覚える数は出した証明書の数で止まる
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

    readonly TimeSpan window = window ?? TimeSpan.FromMinutes(10);
    readonly TimeSpan banFor = banFor ?? TimeSpan.FromHours(1);
    readonly Dictionary<string, Entry> entries = [];
    readonly Lock gate = new();

    public SipBans()
        : this(TimeProvider.System)
    {
    }

    /// <summary>締め出しが始まったとき (証明書の指紋。ログに出す)</summary>
    public event Action<string>? Banned;

    internal bool IsBanned(X509Certificate2 certificate)
    {
        lock (gate) return entries.TryGetValue(certificate.Thumbprint, out var e) && e.Until > time.GetUtcNow();
    }

    /// <summary>認証が通ったら数え直す (締め出し中は消さない)</summary>
    internal void Succeed(X509Certificate2 certificate)
    {
        var now = time.GetUtcNow();
        lock (gate)
            if (entries.TryGetValue(certificate.Thumbprint, out var e) && !(e.Until > now)) entries.Remove(certificate.Thumbprint);
    }

    internal void Fail(X509Certificate2 certificate)
    {
        var key = certificate.Thumbprint;
        var now = time.GetUtcNow();
        var banned = false;
        lock (gate)
        {
            if (!entries.TryGetValue(key, out var e)) entries[key] = e = new Entry { First = now };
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
}
