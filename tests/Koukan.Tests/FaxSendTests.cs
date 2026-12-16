using System.Net;
using System.Net.Http.Headers;
using Koukan.Data;
using Koukan.Fax;
using Koukan.Media.Rtp;
using Koukan.Phones;
using Koukan.Sip;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koukan.Tests;

/// <summary>FAX を送る流れ。画面の口 (/fax/send) から、偽の HGW (SIP と RTP と FAX は偽物) を相手に結果まで通す。PDFium の子も偽物 (sh)</summary>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
public sealed class FaxSendTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Ct => TestContext.CancellationToken;

    /// <summary>HGW の答え (μ-law)</summary>
    const string HgwAnswer = "v=0\r\no=- 1 1 IN IP4 192.168.1.1\r\ns=-\r\nc=IN IP4 192.168.1.1\r\nt=0 0\r\nm=audio 20000 RTP/AVP 0\r\na=rtpmap:0 PCMU/8000\r\n";

    sealed class Rig : IAsyncDisposable
    {
        public required AppHost Host { get; init; }
        public required FakeUserAgent Ua { get; init; }
        public required FakeFaxFactory Faxes { get; init; }
        public CallLog Log => Host.App.Services.GetRequiredService<CallLog>();
        public string Spool => Host.Config.Calls.SpoolDir;
        public List<Call> Completed { get; } = [];
        /// <summary>初めて Completed が呼ばれたら終わる。履歴の結果は TIFF を消して知らせる前に書かれるので、後片付けはこれで待つ</summary>
        public TaskCompletionSource FirstCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask DisposeAsync() => await Host.DisposeAsync();

        public async Task<(SipInvite Invite, FakeDialog Dialog)> NextInviteAsync(CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            return await Ua.Invites.Reader.ReadAsync(timeout.Token);
        }
    }

    async Task<Rig> StartAsync(string renderScript = """echo "page 1"; echo "page 2"; printf x > "$2" """)
    {
        var ua = new FakeUserAgent();
        var faxes = new FakeFaxFactory();
        var host = await AppHost.StartAsync(Ct,
            c => c with { Phones = new PhoneConfig(["201"], ["201"], IPAddress.Loopback, null, "secrets", (10000, 10039), IPAddress.Parse("192.168.1.1"), "3") },
            b =>
            {
                // HGW への登録 (本物の SIP の待ち受けを開く) は動かさない
                foreach (var d in b.Services.Where(d => d.ImplementationType == typeof(HgwRegistration)).ToList()) b.Services.Remove(d);
                b.Services.AddSingleton<ISipUserAgent>(ua);
                b.Services.AddSingleton<IRtpSessionFactory>(new FakeRtpFactory());
                b.Services.AddSingleton<IFaxSessionFactory>(faxes);
                b.Services.AddSingleton(new FaxRenderer("/bin/sh", ["-c", renderScript, "sh"], TimeSpan.FromSeconds(5), NullLogger<FaxRenderer>.Instance));
            });
        var rig = new Rig { Host = host, Ua = ua, Faxes = faxes };
        host.App.Services.GetRequiredService<FaxSender>().Completed += call =>
        {
            lock (rig.Completed) rig.Completed.Add(call);
            rig.FirstCompleted.TrySetResult();
            return Task.CompletedTask;
        };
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

        // HGW へ、登録と同じ名乗りと資格で INVITE する
        var (invite, hgw) = await rig.NextInviteAsync(Ct);
        Assert.AreEqual("sip:0312345678@192.168.1.1", invite.RequestUri);
        Assert.AreEqual("3", invite.FromUser);
        Assert.AreEqual("3", invite.Account!.User);

        // 出たら TIFF を送る
        hgw.Raise(new SipAnswered(HgwAnswer));
        var (options, fax) = await rig.Faxes.NextAsync(Ct);
        Assert.IsTrue(options.Sending);
        Assert.AreEqual(Path.Combine(rig.Spool, "fax", "out", $"{id}.tif"), options.TiffPath);
        fax.Complete(new FaxResult(true, 2, 0, null));
        Assert.AreEqual("hangup", (await hgw.NextAsync(Ct)).Action);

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
    public async Task 回線は1つなので1通ずつ送り話し中と途中で切れたのを残す()
    {
        await using var rig = await StartAsync();
        var pdf = "%PDF-1.4\n"u8.ToArray();
        using (var first = await SendAsync(rig, "0312345678", pdf, Ct)) Assert.AreEqual(HttpStatusCode.Redirect, first.StatusCode);
        var (_, busy) = await rig.NextInviteAsync(Ct);
        var firstId = rig.Log.ListFax().Single().Id;
        using (var second = await SendAsync(rig, "0451234567", pdf, Ct)) Assert.AreEqual(HttpStatusCode.Redirect, second.StatusCode);
        await Task.Delay(200, Ct);
        Assert.IsFalse(rig.Ua.Invites.Reader.TryRead(out _));

        // 1 通目は話し中
        busy.Raise(new SipEnded(SipEndReason.Rejected, 486));
        await WaitOutcomeAsync(rig, firstId, Outcomes.FaxBusy, Ct);

        // 2 通目は出たが途中で切れた
        var (invite, hgw) = await rig.NextInviteAsync(Ct);
        Assert.AreEqual("sip:0451234567@192.168.1.1", invite.RequestUri);
        var secondId = rig.Log.ListFax().Single(c => c.Number == "0451234567").Id;
        hgw.Raise(new SipAnswered(HgwAnswer));
        await rig.Faxes.NextAsync(Ct);
        hgw.Raise(new SipEnded(SipEndReason.RemoteHangUp));
        var call = await WaitOutcomeAsync(rig, secondId, Outcomes.FaxSendFailed, Ct);
        Assert.AreEqual(T30.Describe(49), call.Error);
    }

    [TestMethod]
    public async Task 断られた発信と送れない番号は理由を残す()
    {
        await using var rig = await StartAsync();
        using (var res = await SendAsync(rig, "0312345678", "%PDF-1.4\n"u8.ToArray(), Ct)) Assert.AreEqual(HttpStatusCode.Redirect, res.StatusCode);
        var id = rig.Log.ListFax().Single().Id;
        (await rig.NextInviteAsync(Ct)).Dialog.Raise(new SipEnded(SipEndReason.Rejected, 403));
        Assert.AreEqual("発信を断られました", (await WaitOutcomeAsync(rig, id, Outcomes.FaxSendFailed, Ct)).Error);

        // 0570 は内線と同じ決まりで断り、HGW へ出さない
        using (var res = await SendAsync(rig, "0570123456", "%PDF-1.4\n"u8.ToArray(), Ct)) Assert.AreEqual(HttpStatusCode.Redirect, res.StatusCode);
        var blocked = rig.Log.ListFax().Single(c => c.Number == "0570123456").Id;
        Assert.AreEqual("この番号には送れません", (await WaitOutcomeAsync(rig, blocked, Outcomes.FaxSendFailed, Ct)).Error);

        // 外線を使っている間はかけない (話し中と残さない)
        using (rig.Host.App.Services.GetRequiredService<OutsideLine>().Use())
        {
            using (var res = await SendAsync(rig, "0451234567", "%PDF-1.4\n"u8.ToArray(), Ct)) Assert.AreEqual(HttpStatusCode.Redirect, res.StatusCode);
            var inUse = rig.Log.ListFax().Single(c => c.Number == "0451234567").Id;
            Assert.AreEqual("回線を使っています", (await WaitOutcomeAsync(rig, inUse, Outcomes.FaxSendFailed, Ct)).Error);
        }
        Assert.IsFalse(rig.Ua.Invites.Reader.TryRead(out _));
    }

    [TestMethod]
    public async Task 発信が失敗しても回線を返して次を送る()
    {
        await using var rig = await StartAsync();
        rig.Ua.Unreachable.Add(new IPEndPoint(IPAddress.Parse("192.168.1.1"), 5060));
        using (var res = await SendAsync(rig, "0312345678", "%PDF-1.4\n"u8.ToArray(), Ct)) Assert.AreEqual(HttpStatusCode.Redirect, res.StatusCode);
        var id = rig.Log.ListFax().Single().Id;
        Assert.AreEqual("送れませんでした", (await WaitOutcomeAsync(rig, id, Outcomes.FaxSendFailed, Ct)).Error);

        rig.Ua.Unreachable.Clear();
        using (var res = await SendAsync(rig, "0451234567", "%PDF-1.4\n"u8.ToArray(), Ct)) Assert.AreEqual(HttpStatusCode.Redirect, res.StatusCode);
        Assert.AreEqual("sip:0451234567@192.168.1.1", (await rig.NextInviteAsync(Ct)).Invite.RequestUri);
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
        Assert.IsFalse(rig.Ua.Invites.Reader.TryRead(out _));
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

    [TestMethod]
    public void 切れた時刻と結果は一緒に書く()
    {
        using var temp = new Temp();
        var log = new CallLog(new Db(temp.Path("koukan.db")));
        log.Start("in1", "0312345678", "", 1);
        log.SetOutcome("in1", Outcomes.FaxReceiving);
        log.End("in1", 5, Outcomes.Fax, "fax/in1.tif");
        var call = log.Get("in1")!;
        Assert.AreEqual(Outcomes.Fax, call.Outcome);
        Assert.AreEqual("fax/in1.tif", call.File);
        Assert.AreEqual(5, call.EndedAt);
        // 結果を渡さなければ、鳴っていた着信は missed
        log.Start("in2", "0312345678", "", 1);
        log.End("in2", 6);
        Assert.AreEqual(Outcomes.Missed, log.Get("in2")!.Outcome);
    }
}
