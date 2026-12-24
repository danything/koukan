using System.Buffers.Text;
using System.Security.Claims;

namespace Koukan.Push;

/// <summary>購読の口 (画面の app.js が呼ぶ)。ログインした人だけ</summary>
public static class PushEndpoints
{
    /// <summary>購読を受けてよいか。送り先は https だけ、鍵は P-256 の曲線の上の公開鍵と 16 バイトの auth</summary>
    public static Subscription? Validate(SubscriptionRequest req)
    {
        if (!Uri.TryCreate(req.Endpoint, UriKind.Absolute, out var url) || url.Scheme != "https" || req.Keys is not { P256dh: not null, Auth: not null } keys) return null;
        try
        {
            if (!WebPush.IsPublicKey(Base64Url.DecodeFromChars(keys.P256dh)) || Base64Url.DecodeFromChars(keys.Auth).Length != 16) return null;
        }
        catch (FormatException)
        {
            return null;
        }
        return new Subscription { Endpoint = req.Endpoint, P256dh = keys.P256dh, Auth = keys.Auth };
    }

    public static void MapPush(this WebApplication app)
    {
        app.MapGet("/push/key", (PushStore store) => Results.Text(store.PublicKey()));
        app.MapPost("/push/subscribe", (SubscriptionRequest req, PushStore store, ClaimsPrincipal user) =>
        {
            if (Validate(req) is not { } s) return Results.BadRequest();
            store.Save(s, user.FindFirstValue("sub") ?? "");
            return Results.NoContent();
        });
        // 消せるのは自分の購読だけ
        app.MapPost("/push/unsubscribe", (UnsubscribeRequest req, PushStore store, ClaimsPrincipal user) =>
        {
            store.Delete(req.Endpoint, user.FindFirstValue("sub") ?? "");
            return Results.NoContent();
        });
    }
}
