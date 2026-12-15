using System.Text.Encodings.Web;
using System.Text.Unicode;
using Koukan.Ari;
using Koukan.Calls;
using Koukan.Data;
using Koukan.Media;
using Koukan.Push;
using Koukan.Services;
using Microsoft.AspNetCore.DataProtection;

namespace Koukan;

/// <summary>アプリを組む。Program.cs とテストが同じものを使う (テストは設定を直に渡す)。</summary>
public static class App
{
    public static WebApplication Build(Config config, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            // テストから組んでも、静的ファイルの目録 (Koukan.staticwebassets.*.json) をこのアプリの名前で引く
            ApplicationName = typeof(App).Assembly.GetName().Name,
        });
        builder.WebHost.UseStaticWebAssets();
        builder.WebHost.UseUrls(config.Urls);
        // リクエストごとの記録は出さない (アプリの警告とエラーだけ)
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        // ログインの鍵は DB と同じボリュームに暗号化せずに置く (鍵を包む証明書は持たない)。そのたびに出る警告は消す
        builder.Logging.AddFilter("Microsoft.AspNetCore.DataProtection", LogLevel.Error);

        builder.Services.AddSingleton(config);
        builder.Services.AddSingleton(new Db(config.DbPath));
        builder.Services.AddDataProtection()
            .SetApplicationName("koukan")
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(config.DbPath))!, "keys")));
        builder.Services.AddKoukanLogin(config);
        builder.Services.AddSingleton<CallLog>();
        builder.Services.AddSingleton<PushStore>();
        builder.Services.AddSingleton(sp => new PushSender(new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) }, sp.GetRequiredService<PushStore>(), config, sp.GetRequiredService<ILogger<PushSender>>()));
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, PushJson.Default));
        builder.Services.AddSingleton(config.Calls);
        if (config.Ari is { } ari)
        {
            builder.Services.AddSingleton(ari);
            builder.Services.AddSingleton(new AriClient(AriClient.Http(ari), ari));
            builder.Services.AddSingleton<CallFlow>();
            builder.Services.AddHostedService<AriEvents>();
        }
        // 既定の HtmlEncoder は ASCII の外を全部 &#x..; にするので、日本語はそのまま出す (< > & " は変わらず逃がす)
        builder.Services.AddSingleton(HtmlEncoder.Create(UnicodeRanges.All));
        configure?.Invoke(builder);

        var app = builder.Build();
        if (config.Ari is null) app.Logger.LogWarning("ARI_URL が空です。着信の流れは動かしません (画面だけ)");
        else
        {
            var push = app.Services.GetRequiredService<PushSender>();
            app.Services.GetRequiredService<CallFlow>().Completed += call => push.NotifyAsync(call, app.Lifetime.ApplicationStopping);
        }
        app.Use((http, next) =>
        {
            var h = http.Response.Headers;
            h.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
            h.XContentTypeOptions = "nosniff";
            h["Referrer-Policy"] = "same-origin";
            return next(http);
        });
        app.UseSameOrigin(config);
        app.UseAuthentication();
        app.UseAuthorization();
        // CSS・アイコン・PWA の目録などはログインの前でも読める (中身は公開のリポジトリにあるものだけ)
        app.MapStaticAssets().AllowAnonymous();
        app.MapGet("/healthz", () => "ok").AllowAnonymous();
        app.MapLogout();
        app.MapPush();
        app.MapGet("/logged-out", IResult () => Slices.Pages.LoggedOut.Create()).AllowAnonymous();
        app.MapGet("/", IResult (CallLog calls) => Slices.Pages.Home.Create(calls.List()));
        app.MapGet("/voicemail", IResult (CallLog calls) => Slices.Pages.Voicemail.Create(calls.List(outcome: Outcomes.Voicemail)));
        app.MapGet("/fax", IResult (CallLog calls) => Slices.Pages.FaxList.Create(calls.List(outcome: Outcomes.Fax)));
        app.MapMedia(config);
        return app;
    }
}
