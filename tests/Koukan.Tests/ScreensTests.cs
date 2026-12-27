using System.Net;
using System.Net.Http.Headers;
using Koukan.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Koukan.Tests;

/// <summary>履歴・留守電・FAX の画面と、WAV と PDF の口</summary>
[TestClass]
public sealed class ScreensTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Ct => TestContext.CancellationToken;

    static async Task<AppHost> StartAsync(CancellationToken ct, Func<Config, Config>? change = null)
    {
        var host = await AppHost.StartAsync(ct, change);
        var log = host.App.Services.GetRequiredService<CallLog>();
        var spool = host.Config.Calls.SpoolDir;
        Directory.CreateDirectory(Path.Combine(spool, "voicemail"));
        Directory.CreateDirectory(Path.Combine(spool, "fax"));
        // 2026-12-15 10:05 (日本時間)
        var at = DateTimeOffset.Parse("2026-12-15T10:05:00+09:00", System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();
        log.Start("vm.1", "0312345678", "<b>ヤマダ</b>", at);
        log.End("vm.1", at, Outcomes.Voicemail, "voicemail/vm.1.wav");
        await File.WriteAllBytesAsync(Path.Combine(spool, "voicemail", "vm.1.wav"), Enumerable.Range(0, 100).Select(i => (byte)i).ToArray(), ct);
        log.Start("fax.1", "0451234567", "", at + 60_000);
        log.End("fax.1", at + 60_000, Outcomes.Fax, "fax/fax.1.tif");
        await File.WriteAllBytesAsync(Path.Combine(spool, "fax", "fax.1.tif"), FaxPdfTests.SmallTiff(), ct);
        log.Start("fax.bad", "", "", at);
        log.End("fax.bad", at, Outcomes.Fax, "fax/fax.bad.tif");
        await File.WriteAllBytesAsync(Path.Combine(spool, "fax", "fax.bad.tif"), "II*\0garbage"u8.ToArray(), ct);
        log.StartFax("out.1", "0312345678", "fax/out/out.1.pdf", at + 120_000);
        log.FinishFax("out.1", Outcomes.FaxSent, 2, null, at + 180_000);
        log.StartFax("out.2", "0451234567", "fax/out/out.2.pdf", at + 240_000);
        log.FinishFax("out.2", Outcomes.FaxSendFailed, 1, "The call dropped prematurely", at + 300_000);
        log.Start("evil.1", "", "", at);
        log.End("evil.1", at, Outcomes.Voicemail, "../koukan.db");
        await host.FollowAsync("/", ct);
        return host;
    }

    [TestMethod]
    [DataRow("/", "same-origin", "gzip")]
    [DataRow("/", "cross-site", "")]
    [DataRow("/", "same-site", "")]
    [DataRow("/voicemail/vm.1.wav", "same-origin", "")]
    public async Task 圧縮して返す(string path, string site, string encoding)
    {
        await using var host = await StartAsync(Ct);
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.AcceptEncoding.ParseAdd("gzip");
        req.Headers.Add("Sec-Fetch-Site", site);
        using var res = await host.Http.SendAsync(req, Ct);
        Assert.AreEqual(HttpStatusCode.OK, res.StatusCode);
        Assert.AreEqual(encoding, res.Content.Headers.ContentEncoding.ToString());
    }

    [TestMethod]
    public async Task 履歴と留守電とFAXの一覧を出す()
    {
        await using var host = await StartAsync(Ct);
        var home = await host.Http.GetStringAsync("/", Ct);
        // 外から来た表示名は逃がす
        Assert.Contains("&lt;b&gt;ヤマダ&lt;/b&gt; (0312345678)", home);
        Assert.Contains("12/15 (火) 10:05・留守電", home);
        Assert.Contains("0451234567", home);

        var voicemail = await host.Http.GetStringAsync("/voicemail", Ct);
        Assert.Contains("<audio controls preload=\"none\" src=\"/voicemail/vm.1.wav\"", voicemail);
        Assert.DoesNotContain("0451234567", voicemail);

        var fax = await host.Http.GetStringAsync("/fax", Ct);
        Assert.Contains("<a class=\"item\" href=\"/fax/fax.1.pdf\">", fax);
        Assert.Contains("<span>0451234567</span>", fax);
        // 送った FAX も状態と並べる
        Assert.Contains("<a class=\"item\" href=\"/fax/out.1.pdf\">", fax);
        Assert.Contains("<span>0312345678 へ</span>", fax);
        Assert.Contains("10:07・送信 (2 枚)", fax);
        // spandsp の英語を出さず、短い日本語にする
        Assert.Contains("送れず (途中で切れた)", fax);
        Assert.DoesNotContain("The call dropped prematurely", fax);
        Assert.Contains("<a class=\"button\" href=\"/fax/send\">FAX を送る</a>", fax);

        var send = await host.Http.GetStringAsync("/fax/send", Ct);
        Assert.Contains("<form id=\"fax-send\" class=\"form\" method=\"post\" action=\"/fax/send\" enctype=\"multipart/form-data\">", send);
        Assert.Contains("accept=\"application/pdf,image/*\"", send);

        // 通知は設定のスイッチで
        Assert.Contains("<input id=\"push\" type=\"checkbox\" role=\"switch\"", await host.Http.GetStringAsync("/settings", Ct));
    }

    [TestMethod]
    public async Task 留守電のWAVは途中からも読める()
    {
        await using var host = await StartAsync(Ct);
        var req = new HttpRequestMessage(HttpMethod.Get, "/voicemail/vm.1.wav");
        req.Headers.Range = new RangeHeaderValue(10, 19);
        var res = await host.Http.SendAsync(req, Ct);
        Assert.AreEqual(HttpStatusCode.PartialContent, res.StatusCode);
        Assert.AreEqual("audio/wav", res.Content.Headers.ContentType!.MediaType);
        CollectionEqual(Enumerable.Range(10, 10).Select(i => (byte)i).ToArray(), await res.Content.ReadAsByteArrayAsync(Ct));
    }

    [TestMethod]
    public async Task SPOOL_DIRが区切りで終わっていても出す()
    {
        await using var host = await StartAsync(Ct, c => c with { Calls = c.Calls with { SpoolDir = c.Calls.SpoolDir + "/" } });
        var wav = await host.Http.GetAsync("/voicemail/vm.1.wav", Ct);
        Assert.AreEqual(HttpStatusCode.OK, wav.StatusCode);
        Assert.IsTrue(wav.Headers.CacheControl!.NoStore);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Http.GetAsync("/voicemail/evil.1.wav", Ct)).StatusCode);
    }

    static void CollectionEqual(byte[] expected, byte[] actual) => Assert.AreEqual(Convert.ToHexString(expected), Convert.ToHexString(actual));

    [TestMethod]
    [DataRow("The call dropped prematurely", "途中で切れた")]
    [DataRow("送っている途中で koukan が止まりました", "途中で切れた")]
    [DataRow("Timed out waiting for initial communication", "相手が FAX でない")]
    [DataRow("相手が出ませんでした", "相手が出ない")]
    [DataRow("発信を断られました", "断られた")]
    [DataRow("Far end is not compatible", null)]
    [DataRow("つながりませんでした (cause 34)", null)]
    [DataRow(null, null)]
    public void FAXを送れなかったわけは短い日本語にする(string? error, string? reason) => Assert.AreEqual(reason, Koukan.Slices.Format.FaxReason(error));

    [TestMethod]
    public async Task FAXはPDFにして出す()
    {
        await using var host = await StartAsync(Ct);
        var res = await host.Http.GetAsync("/fax/fax.1.pdf", Ct);
        Assert.AreEqual(HttpStatusCode.OK, res.StatusCode);
        Assert.AreEqual("application/pdf", res.Content.Headers.ContentType!.MediaType);
        Assert.StartsWith("%PDF-1.4", System.Text.Encoding.Latin1.GetString(await res.Content.ReadAsByteArrayAsync(Ct)));
    }

    [TestMethod]
    public async Task 読めないFAXは500()
    {
        await using var host = await StartAsync(Ct);
        Assert.AreEqual(HttpStatusCode.InternalServerError, (await host.Http.GetAsync("/fax/fax.bad.pdf", Ct)).StatusCode);
    }

    [TestMethod]
    [DataRow("/voicemail/none.wav")]
    [DataRow("/voicemail/fax.1.wav")]
    [DataRow("/voicemail/evil.1.wav")]
    [DataRow("/fax/vm.1.pdf")]
    public async Task 履歴に無いものとSPOOL_DIRの外は出さない(string path)
    {
        await using var host = await StartAsync(Ct);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Http.GetAsync(path, Ct)).StatusCode);
    }
}
