namespace Koukan;

/// <summary>htmx の要求 (画面の入れ替え) では済まないときに、ブラウザで開き直させる</summary>
public static class Htmx
{
    public static bool Is(HttpRequest req) => HttpMethods.IsGet(req.Method) && req.Headers["HX-Request"] == "true";

    public static void Reopen(HttpContext http, Config config)
    {
        // no-store: 空の応答を、戻ったときにブラウザが画面として使わないように
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["HX-Redirect"] = config.Origin + http.Request.Path.ToUriComponent() + http.Request.QueryString.ToUriComponent();
    }

    /// <summary>
    /// 開いたままの画面のスクリプトが古ければ、開き直させる。
    /// 画面は番号や留守電が出るので、ブラウザに持たせない。転送も持たせない (戻るときは古い控えも使われ、ログインし直した後にもう一度 IdP へ送られて失敗する)
    /// </summary>
    public static void UseHtmx(this WebApplication app, Config config) =>
        app.Use((http, next) =>
        {
            var res = http.Response;
            if (!HttpMethods.IsGet(http.Request.Method)) return next(http);
            if (Is(http.Request) && http.Request.Headers["HX-Version"] != Assets.Version)
            {
                Reopen(http, config);
                return Task.CompletedTask;
            }
            res.OnStarting(() =>
            {
                if (res.Headers.CacheControl.Count == 0 && (res.ContentType?.StartsWith("text/html", StringComparison.Ordinal) == true || res.StatusCode is >= 300 and not StatusCodes.Status304NotModified))
                    res.Headers.CacheControl = "no-store";
                return Task.CompletedTask;
            });
            return next(http);
        });
}
