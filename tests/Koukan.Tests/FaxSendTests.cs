using System.Net;
using System.Net.Http.Headers;
using Koukan.Ari;
using Koukan.Data;
using Koukan.Fax;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koukan.Tests;

/// <summary>FAX を送る流れ。画面の口 (/fax/send) から、偽の Asterisk (ARI) を相手に結果まで通す。PDFium の子は偽物 (sh)</summary>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
public sealed class FaxSendTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Ct => TestContext.CancellationToken;

    sealed class Rig : IAsyncDisposable
    {
        public required FakeAri Ari { get; init; }
        public required AppHost Host { get; init; }
        public CallLog Log => Host.App.Services.GetRequiredService<CallLog>();
        public string Spool => Host.Config.Calls.SpoolDir;
        public List<Call> Completed { get; } = [];
        /// <summary>初めて Completed が呼ばれたら終わる。履歴の結果は TIFF を消して知らせる前に書かれるので、後片付けはこれで待つ</summary>
        public TaskCompletionSource FirstCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            await Ari.DisposeAsync();
        }
    }

    async Task<Rig> StartAsync(string renderScript = """echo "page 1"; echo "page 2"; printf x > "$2" """)
    {
        var ari = await FakeAri.StartAsync(Ct);
        var host = await AppHost.StartAsync(Ct,
            c => c with { Ari = new AriConfig(new Uri(ari.Url + "/"), "ari", "secret", "koukan") },
            b => b.Services.AddSingleton(new FaxRenderer("/bin/sh", ["-c", renderScript, "sh"], TimeSpan.FromSeconds(5), NullLogger<FaxRenderer>.Instance)));
        var rig = new Rig { Ari = ari, Host = host };
        host.App.Services.GetRequiredService<FaxSender>().Completed += call =>
        {
            lock (rig.Completed) rig.Completed.Add(call);
            rig.FirstCompleted.TrySetResult();
            return Task.CompletedTask;
        };
        await ari.WaitConnectedAsync(Ct);
        // ログインしておく
        await host.FollowAsync("/", Ct);
        return rig;
    }

    static async Task<HttpResponseMessage> SendAsync(Rig rig, string number, byte[] file, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent { { new StringContent(number), "number" }, { new ByteArrayContent(file), "file", "a.jpg" } };
        using var req = new HttpRequestMessage(HttpMethod.Post, "/fax/send") { Content = form };
        req.Headers.Add("Origin", rig.Host.Url);
        return await rig.Host.Http.SendAsync(req, ct);
    }

    static async Task<Call> WaitOutcomeAsync(Rig rig, string id, string outcome, CancellationToken ct)
    {
        for (var i = 0; i < 200; i++)
        {
            if (rig.Log.Get(id) is { } call && call.Outcome == outcome) return call;
            await Task.Delay(25, ct);
        }
        throw new AssertFailedException($"FAX が {outcome} になりませんでした: {rig.Log.Get(id)?.Outcome}");
    }

    static string Varset(string id, string name, string value) =>
        $$$"""{"type":"ChannelVarset","variable":"{{{name}}}","value":"{{{value}}}","channel":{"id":"{{{id}}}","state":"Up"}}""";

    static string Destroyed(string id, int cause) =>
        $$$"""{"type":"ChannelDestroyed","cause":{{{cause}}},"cause_txt":"x","channel":{"id":"{{{id}}}","state":"Down"}}""";

    [TestMethod]
    [DataRow("0312345678", "0312345678")]
    [DataRow("090-1234-5678", "09012345678")]
    [DataRow("(045) 123 4567", "0451234567")]
    [DataRow("110", null)]
    [DataRow("201", null)]
    [DataRow("1840312345678", null)]
    [DataRow("031234567", null)]
    [DataRow("031234567890", null)]
    [DataRow("03-1234-567a", null)]
    [DataRow(null, null)]
    public void 宛先は0から始まる10桁か11桁だけ(string? input, string? expected) => Assert.AreEqual(expected, FaxSender.Number(input));

    [TestMethod]
    public async Task 画像を送って相手が受けたら送ったと残す()
    {
        await using var rig = await StartAsync();
        Assert.IsTrue(Directory.Exists(Path.Combine(rig.Spool, "fax", "out")));

        var jpeg = FaxSendFileTests.Jpeg(0xC0, 100, 140, 3);
        using var res = await SendAsync(rig, "03-1234-5678", jpeg, Ct);
        Assert.AreEqual(HttpStatusCode.Redirect, res.StatusCode);
        Assert.AreEqual("/fax", res.Headers.Location!.ToString());

        var id = rig.Log.ListFax().Single().Id;
        Assert.AreEqual(Outcomes.FaxSending, rig.Log.Get(id)!.Outcome);
        Assert.AreEqual("0312345678", rig.Log.Get(id)!.Number);
        // JPEG は PDF に包まれ、TIFF が描かれている
        var pdf = await File.ReadAllBytesAsync(Path.Combine(rig.Spool, "fax", "out", $"{id}.pdf"), Ct);
        Assert.IsTrue(pdf.AsSpan().StartsWith("%PDF-"u8));
        Assert.IsTrue(File.Exists(Path.Combine(rig.Spool, "fax", "out", $"{id}.tif")));

        var originate = $"POST /channels?endpoint=Local%2F0312345678%40from-ext&app=koukan&appArgs=sendfax%2C{id}&channelId={id}&timeout=60";
        await rig.Ari.WaitForAsync(originate, Ct);
        Assert.AreEqual($$$"""{"variables":{"KOUKAN_OUTBOUND":"yes","KOUKAN_FAX":"{{{id}}}"}}""", rig.Ari.Bodies[originate]);

        // 相手が出たら sendfax へ移す
        await rig.Ari.SendAsync($$$"""{"type":"StasisStart","args":["sendfax","{{{id}}}"],"channel":{"id":"{{{id}}}","state":"Up"}}""", Ct);
        await rig.Ari.WaitForAsync($"POST /channels/{id}/continue?context=sendfax&extension=s&priority=1", Ct);

        // SendFAX は始めに失敗の値を書いてから、終わりに本当の値を書く
        await rig.Ari.SendAsync(Varset(id, "FAXSTATUS", "FAILED"), Ct);
        await rig.Ari.SendAsync(Varset(id, "FAXSTATUS", "SUCCESS"), Ct);
        await rig.Ari.SendAsync(Varset(id, "FAXPAGES", "2"), Ct);
        await rig.Ari.SendAsync(Varset(id, "FAXSTATUSSTRING", "OK"), Ct);
        await rig.Ari.SendAsync(Destroyed(id, 16), Ct);

        var call = await WaitOutcomeAsync(rig, id, Outcomes.FaxSent, Ct);
        await rig.FirstCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.AreEqual(2, call.Pages);
        Assert.IsNull(call.Error);
        Assert.IsNotNull(call.EndedAt);
        // TIFF は消し、PDF は画面から開ける
        Assert.IsFalse(File.Exists(Path.Combine(rig.Spool, "fax", "out", $"{id}.tif")));
        Assert.AreEqual("application/pdf", (await rig.Host.Http.GetAsync($"/fax/{id}.pdf", Ct)).Content.Headers.ContentType!.MediaType);
        lock (rig.Completed) Assert.AreEqual(id, rig.Completed.Single().Id);
    }

    [TestMethod]
    public async Task 回線は1つなので1通ずつ送り話し中と途中の失敗を残す()
    {
        await using var rig = await StartAsync();
        var pdf = "%PDF-1.4\n"u8.ToArray();
        using (var first = await SendAsync(rig, "0312345678", pdf, Ct)) Assert.AreEqual(HttpStatusCode.Redirect, first.StatusCode);
        await rig.Ari.WaitForAsync("POST /channels?endpoint=Local%2F0312345678", Ct);
        var firstId = rig.Log.ListFax().Single().Id;
        using (var second = await SendAsync(rig, "0451234567", pdf, Ct)) Assert.AreEqual(HttpStatusCode.Redirect, second.StatusCode);
        await Task.Delay(200, Ct);
        Assert.DoesNotContain(r => r.StartsWith("POST /channels?endpoint=Local%2F0451234567", StringComparison.Ordinal), rig.Ari.Requests);

        // 1 通目は話し中 (出ないまま cause 17)
        await rig.Ari.SendAsync(Destroyed(firstId, 17), Ct);
        await WaitOutcomeAsync(rig, firstId, Outcomes.FaxBusy, Ct);

        // 2 通目は出たが途中で切れた
        await rig.Ari.WaitForAsync("POST /channels?endpoint=Local%2F0451234567", Ct);
        var secondId = rig.Log.ListFax().Single(c => c.Number == "0451234567").Id;
        await rig.Ari.SendAsync($$$"""{"type":"StasisStart","args":["sendfax","{{{secondId}}}"],"channel":{"id":"{{{secondId}}}","state":"Up"}}""", Ct);
        await rig.Ari.SendAsync(Varset(secondId, "FAXSTATUS", "FAILED"), Ct);
        await rig.Ari.SendAsync(Varset(secondId, "FAXPAGES", "1"), Ct);
        await rig.Ari.SendAsync(Varset(secondId, "FAXSTATUSSTRING", "remote channel hungup"), Ct);
        await rig.Ari.SendAsync(Destroyed(secondId, 16), Ct);
        var call = await WaitOutcomeAsync(rig, secondId, Outcomes.FaxSendFailed, Ct);
        Assert.AreEqual(1, call.Pages);
        Assert.AreEqual("remote channel hungup", call.Error);
    }

    [TestMethod]
    public async Task 断られた発信は理由を残す()
    {
        await using var rig = await StartAsync();
        using (var res = await SendAsync(rig, "0570123456", "%PDF-1.4\n"u8.ToArray(), Ct)) Assert.AreEqual(HttpStatusCode.Redirect, res.StatusCode);
        var id = rig.Log.ListFax().Single().Id;
        await rig.Ari.WaitForAsync("POST /channels?endpoint=Local%2F0570123456", Ct);
        await rig.Ari.SendAsync(Destroyed(id, 21), Ct);
        Assert.AreEqual("発信を断られました", (await WaitOutcomeAsync(rig, id, Outcomes.FaxSendFailed, Ct)).Error);
    }

    [TestMethod]
    public async Task sendfaxへ移せなければ切る()
    {
        await using var rig = await StartAsync();
        using (var res = await SendAsync(rig, "0312345678", "%PDF-1.4\n"u8.ToArray(), Ct)) Assert.AreEqual(HttpStatusCode.Redirect, res.StatusCode);
        var id = rig.Log.ListFax().Single().Id;
        rig.Ari.Failing[$"POST /channels/{id}/continue"] = true;
        await rig.Ari.WaitForAsync("POST /channels?endpoint=Local%2F0312345678", Ct);
        await rig.Ari.SendAsync($$$"""{"type":"StasisStart","args":["sendfax","{{{id}}}"],"channel":{"id":"{{{id}}}","state":"Up"}}""", Ct);
        await rig.Ari.WaitForAsync($"DELETE /channels/{id}", Ct);
        await rig.Ari.SendAsync(Destroyed(id, 16), Ct);
        await WaitOutcomeAsync(rig, id, Outcomes.FaxSendFailed, Ct);
    }

    [TestMethod]
    public async Task 発信が失敗しても回線を返して次を送る()
    {
        await using var rig = await StartAsync();
        rig.Ari.Unreachable["Local/0312345678@from-ext"] = true;
        using (var res = await SendAsync(rig, "0312345678", "%PDF-1.4\n"u8.ToArray(), Ct)) Assert.AreEqual(HttpStatusCode.Redirect, res.StatusCode);
        var id = rig.Log.ListFax().Single().Id;
        Assert.AreEqual("発信できませんでした", (await WaitOutcomeAsync(rig, id, Outcomes.FaxSendFailed, Ct)).Error);

        using (var res = await SendAsync(rig, "0451234567", "%PDF-1.4\n"u8.ToArray(), Ct)) Assert.AreEqual(HttpStatusCode.Redirect, res.StatusCode);
        await rig.Ari.WaitForAsync("POST /channels?endpoint=Local%2F0451234567", Ct);
    }

    [TestMethod]
    public async Task 送れないファイルと番号はその場で断る()
    {
        await using var rig = await StartAsync("""echo "ページが多すぎます (51 ページ。50 ページまで)" >&2; exit 2""");
        async Task<string> Rejected(string number, byte[] file)
        {
            using var res = await SendAsync(rig, number, file, Ct);
            Assert.AreEqual(HttpStatusCode.BadRequest, res.StatusCode);
            return await res.Content.ReadAsStringAsync(Ct);
        }

        // 壊れたヘッダと、閉じの区切りが無い本文
        foreach (var body in new[] { "--x\r\nbroken", "--x\r\nContent-Disposition: form-data; name=\"number\"\r\n\r\n031" })
        {
            using var broken = new HttpRequestMessage(HttpMethod.Post, "/fax/send") { Content = new StringContent(body) };
            broken.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=x");
            broken.Headers.Add("Origin", rig.Host.Url);
            using var res = await rig.Host.Http.SendAsync(broken, Ct);
            Assert.AreEqual(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.AreEqual("フォームを読めませんでした", await res.Content.ReadAsStringAsync(Ct));
        }
        Assert.AreEqual("宛先は 0 から始まる 10 桁か 11 桁の番号にしてください", await Rejected("119", "%PDF-1.4\n"u8.ToArray()));
        Assert.AreEqual("PDF か画像を選んでください", await Rejected("0312345678", "hello"u8.ToArray()));
        // CMYK の JPEG は PDF に包めない
        Assert.AreEqual("画像を読めませんでした", await Rejected("0312345678", FaxSendFileTests.Jpeg(0xC0, 100, 140, 4)));
        Assert.AreEqual("ページが多すぎます (51 ページ。50 ページまで)", await Rejected("0312345678", "%PDF-1.4\n"u8.ToArray()));
        Assert.IsEmpty(rig.Log.ListFax());
        Assert.IsEmpty(Directory.GetFiles(Path.Combine(rig.Spool, "fax", "out")));
        Assert.DoesNotContain(r => r.StartsWith("POST /channels", StringComparison.Ordinal), rig.Ari.Requests);
    }

    [TestMethod]
    public void 止まる前の着信とFAXは起動のときに閉じる()
    {
        using var temp = new Temp();
        var log = new CallLog(new Db(temp.Path("koukan.db")));
        log.StartFax("f1", "0312345678", "fax/out/f1.pdf", 1);
        log.Start("in1", "0312345678", "", 1);
        log.Start("in2", "0312345678", "", 1);
        log.SetOutcome("in2", Outcomes.FaxReceiving);
        log.Start("in3", "0312345678", "", 1);
        log.Answer("in3", "201");
        log.End("in3", 1);
        log.CloseUnfinished(2);
        var call = log.Get("f1")!;
        Assert.AreEqual(Outcomes.FaxSendFailed, call.Outcome);
        Assert.AreEqual(2, call.EndedAt);
        Assert.AreEqual(Outcomes.Missed, log.Get("in1")!.Outcome);
        Assert.AreEqual(Outcomes.FaxFailed, log.Get("in2")!.Outcome);
        Assert.AreEqual(2, log.Get("in2")!.EndedAt);
        Assert.AreEqual(Outcomes.Answered, log.Get("in3")!.Outcome);
        Assert.AreEqual(1, log.Get("in3")!.EndedAt);
        // 決まった結果は後から変えない
        log.FinishFax("f1", Outcomes.FaxSent, 2, null, 3);
        Assert.AreEqual(Outcomes.FaxSendFailed, log.Get("f1")!.Outcome);
    }
}
