using System.Security.Cryptography;
using Koukan.Data;

namespace Koukan.Push;

/// <summary>購読の 1 行</summary>
public sealed class Subscription
{
    public string Endpoint { get; set; } = "";
    public string P256dh { get; set; } = "";
    public string Auth { get; set; } = "";
    /// <summary>購読した人が最後に画面を開いた時刻 (UNIX ミリ秒)</summary>
    public long ConfirmedAt { get; set; }
}

/// <summary>Push の購読と、VAPID の鍵 (初めて使うときに作って DB に置く)</summary>
public sealed class PushStore(Db db)
{
    ECDsa? vapid;

    /// <summary>VAPID の鍵。DB に無ければ作る (同時に作ったときは先に入った方を使う)</summary>
    public ECDsa Vapid()
    {
        if (vapid is not null) return vapid;
        using var c = db.Open();
        var fresh = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        c.Execute("INSERT OR IGNORE INTO setting (key, value) VALUES ('vapid', @value)", new { value = Convert.ToBase64String(fresh.ExportECPrivateKey()) });
        fresh.Dispose();
        var key = ECDsa.Create();
        key.ImportECPrivateKey(Convert.FromBase64String(c.ExecuteScalar<string>("SELECT value FROM setting WHERE key = 'vapid'")), out _);
        return vapid = key;
    }

    public string PublicKey() => WebPush.Base64Url(WebPush.PublicKey(Vapid().ExportParameters(false)));

    /// <summary>購読を残す。画面を開くたびに来るので、同じ人のほかの端末も確かめたことにする</summary>
    public void Save(Subscription s, string subject)
    {
        using var c = db.Open();
        c.Execute("""
            INSERT INTO push_subscription (endpoint, p256dh, auth, subject, createdAt) VALUES (@Endpoint, @P256dh, @Auth, @subject, @at)
            ON CONFLICT (endpoint) DO UPDATE SET p256dh = excluded.p256dh, auth = excluded.auth, subject = excluded.subject;
            UPDATE push_subscription SET confirmedAt = @at WHERE subject = @subject
            """, new { s.Endpoint, s.P256dh, s.Auth, subject, at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
    }

    /// <summary>購読した人が自分の購読をやめる</summary>
    public void Delete(string endpoint, string subject)
    {
        using var c = db.Open();
        c.Execute("DELETE FROM push_subscription WHERE endpoint = @endpoint AND subject = @subject", new { endpoint, subject });
    }

    /// <summary>通さなくなった人の購読を全部消す</summary>
    public void DeleteAll(string subject)
    {
        using var c = db.Open();
        c.Execute("DELETE FROM push_subscription WHERE subject = @subject", new { subject });
    }

    /// <summary>誰のものでも消す (Push のサービスがもう無いと答えた・ログアウトした端末)</summary>
    public void Delete(string endpoint)
    {
        using var c = db.Open();
        c.Execute("DELETE FROM push_subscription WHERE endpoint = @endpoint", new { endpoint });
    }

    public List<Subscription> All()
    {
        using var c = db.Open();
        return c.Query<Subscription>("SELECT endpoint, p256dh, auth, confirmedAt FROM push_subscription");
    }
}
