using System.Text.Encodings.Web;
using System.Text.Unicode;
using Koukan.Calls;
using Koukan.Data;
using Koukan.Fax;
using Koukan.Media;
using Koukan.Phones;
using Koukan.Push;
using Koukan.Services;
using Koukan.Transcription;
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
        if (config.Phones is { } phones)
        {
            builder.Services.AddPhones(phones);
            builder.Services.AddSingleton(sp => FaxRenderer.Self(sp.GetRequiredService<ILogger<FaxRenderer>>()));
            builder.Services.AddSingleton<FaxSender>();
            // モデルはイメージの /models (Dockerfile の models の段)
            builder.Services.AddSingleton(sp => new Transcriber(sp.GetRequiredService<CallLog>(), config.Calls.SpoolDir, "/models", TranscribeProcess.Self(), sp.GetRequiredService<ILogger<Transcriber>>()));
            builder.Services.AddHostedService(sp => sp.GetRequiredService<Transcriber>());
        }
        // 既定の HtmlEncoder は ASCII の外を全部 &#x..; にするので、日本語はそのまま出す (< > & " は変わらず逃がす)
        builder.Services.AddSingleton(HtmlEncoder.Create(UnicodeRanges.All));
        builder.Services.AddResponseCompression(o => o.EnableForHttps = true);
        configure?.Invoke(builder);

        var app = builder.Build();
        CreateSpoolDirs(config.Calls.SpoolDir);
        app.Services.GetRequiredService<CallLog>().CloseUnfinished(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (config.Phones is null) app.Logger.LogWarning("HGW_ADDRESS が空です。通話は動かしません (画面だけ)");
        else
        {
            var push = app.Services.GetRequiredService<PushSender>();
            var transcriber = app.Services.GetRequiredService<Transcriber>();
            app.Services.GetRequiredService<PhoneSwitch>().Completed += async call =>
            {
                // 留守電と FAX の知らせは、文字起こしの 1 行目を 30 秒まで待って付ける
                transcriber.Enqueue(call);
                call.Transcript = await transcriber.FirstLineAsync(call.Id, TimeSpan.FromSeconds(30), app.Lifetime.ApplicationStopping);
                await push.NotifyAsync(call, app.Lifetime.ApplicationStopping);
            };
            app.Services.GetRequiredService<FaxSender>().Completed += call => push.NotifyAsync(call, app.Lifetime.ApplicationStopping);
        }
        // Cloudflare を通らない道 (家の中・VPN) のために、ここで圧縮する。よそのサイトから始まった要求には圧縮しない (BREACH)
        app.UseWhen(ctx => ctx.Request.Headers["Sec-Fetch-Site"].ToString() is not ("cross-site" or "same-site"), b => b.UseResponseCompression());
        app.Use((http, next) =>
        {
            var h = http.Response.Headers;
            h.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
            h.XContentTypeOptions = "nosniff";
            h["Referrer-Policy"] = "same-origin";
            return next(http);
        });
        app.UseSameOrigin(config);
        app.PrefetchLogin();
        app.UseHtmx(config);
        app.UseAuthentication();
        app.UseAuthorization();
        // CSS・アイコン・PWA の目録などはログインの前でも読める (中身は公開のリポジトリにあるものだけ)
        app.MapStaticAssets().AllowAnonymous();
        Assets.Load(app);
        app.MapGet("/healthz", () => "ok").AllowAnonymous();
        app.MapLogout();
        app.MapPush();
        app.MapFaxSend();
        app.MapGet("/logged-out", IResult () => Slices.Pages.LoggedOut.Create()).AllowAnonymous();
        app.MapGet("/", IResult (CallLog calls) => Slices.Pages.Home.Create(calls.List()));
        app.MapGet("/voicemail", IResult (CallLog calls) => Slices.Pages.Voicemail.Create(calls.List(outcome: Outcomes.Voicemail)));
        app.MapGet("/fax", IResult (CallLog calls) => Slices.Pages.FaxList.Create(calls.ListFax()));
        app.MapGet("/fax/send", IResult () => Slices.Pages.FaxSend.Create());
        app.MapGet("/settings", IResult () => Slices.Pages.Settings.Create());
        app.MapMedia(config);
        return app;
    }

    /// <summary>SPOOL_DIR の fax/・fax/out/ (送るもの)・voicemail/ を作る (空の PVC には無い)</summary>
    static void CreateSpoolDirs(string spool)
    {
        Directory.CreateDirectory(Path.Combine(spool, "fax", "out"));
        Directory.CreateDirectory(Path.Combine(spool, "voicemail"));
    }
}
