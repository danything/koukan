using System.Net;
using Koukan.Calls;
using Koukan.Codecs;
using Koukan.Data;
using Koukan.Fax;
using Koukan.Media.Rtp;

namespace Koukan.Tests;

/// <summary>通話の部品: 発信の決まり・緊急通報の時刻・留守電と FAX (RTP は偽物)</summary>
[TestClass]
public sealed class CallPartsTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Ct => TestContext.CancellationToken;

    static readonly string[] Extensions = ["201", "202"];

    [TestMethod]
    [DataRow("202", true, "ext 202")]
    [DataRow("0312345678", true, "hgw 0312345678")]
    [DataRow("117", true, "hgw 117")]
    [DataRow("117", false, "403")]
    [DataRow("1840312345678", true, "hgw 1840312345678")]
    [DataRow("0312345678", false, "403")]
    [DataRow("110", false, "emergency 110")]
    [DataRow("186119", false, "emergency 186119")]
    [DataRow("184118", true, "emergency 184118")]
    [DataRow("0101234567", true, "403")]
    [DataRow("0570123456", true, "403")]
    [DataRow("0990123456", true, "403")]
    [DataRow("1860101234567", true, "403")]
    [DataRow("1840570123456", true, "403")]
    [DataRow("1861840570123456", true, "403")]
    [DataRow("186001234", true, "403")]
    [DataRow("001234", true, "403")]
    [DataRow("203", true, "404")]
    [DataRow("10", true, "404")]
    [DataRow("011", true, "404")]
    [DataRow("*21", true, "404")]
    [DataRow("0312345678\n", true, "404")]
    [DataRow("110\n", false, "404")]
    public void 発信の決まり(string number, bool outbound, string expected)
    {
        Assert.AreEqual(expected, Route(number, Extensions, outbound));
    }

    [TestMethod]
    public void 緊急通報は内線の番号より先に見る() => Assert.AreEqual("emergency 110", Route("110", ["110", "201"], outbound: false));

    static string Route(string number, IReadOnlyCollection<string> extensions, bool outbound)
    {
        return DialPlan.Route(number, extensions, outbound) switch
        {
            ToExtension e => $"ext {e.Extension}",
            ToHgw { Emergency: true } h => $"emergency {h.Number}",
            ToHgw h => $"hgw {h.Number}",
            Refused r => r.StatusCode.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => "?",
        };
    }

    sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [TestMethod]
    public void 緊急通報の後30分だけRecent()
    {
        using var temp = new Temp();
        var time = new ManualTime();
        var log = new EmergencyLog(new Db(temp.Path("k.db")), time);
        Assert.IsFalse(log.Recent());
        log.Mark();
        time.Now += TimeSpan.FromMinutes(29);
        Assert.IsTrue(log.Recent());
        // 切れたときにまた残すと、そこから 30 分
        log.Mark();
        time.Now += TimeSpan.FromMinutes(29);
        Assert.IsTrue(log.Recent());
        time.Now += TimeSpan.FromMinutes(2);
        Assert.IsFalse(log.Recent());
        // 時計が進んでいた間に残した時刻は、戻った後も 30 分を超えて効かない
        time.Now += TimeSpan.FromHours(2);
        log.Mark();
        time.Now -= TimeSpan.FromHours(2);
        Assert.IsFalse(log.Recent());
    }

    /// <summary>決めた枚数目で CNG を聞いたことにする</summary>
    sealed class FakeTone(int at = int.MaxValue) : IFaxToneDetector
    {
        int frames;

        public bool Process(ReadOnlySpan<short> frame) => ++frames >= at;

        public void Dispose()
        {
        }
    }

    /// <summary>20 ms の 1 枚を 2 ms で流す (留守電の長さと無音は枚数で数える)</summary>
    static readonly FastTime Fast = new(10);

    static FakeRtp Rtp(short level) => new(new IPEndPoint(IPAddress.Loopback, 10000), level, Fast);

    /// <summary>案内 (40 ms) と「ピー」(0.5 秒) は 27 枚</summary>
    static readonly byte[] Greeting = Enumerable.Repeat((byte)0x80, 320).ToArray();

    const int GreetingFrames = (320 + 4000 + 159) / 160;

    static List<short> Sent(FakeRtp rtp)
    {
        var sent = new List<short>();
        while (rtp.Sent.Reader.TryRead(out var s)) sent.Add(s);
        return sent;
    }

    [TestMethod]
    public async Task 留守電は案内とピーを送ってから録り無音が続いたら終える()
    {
        using var temp = new Temp();
        var rtp = Rtp(100);
        var wav = temp.Path("voicemail/v.wav");
        var end = await Voicemail.RunAsync(rtp, Greeting, wav, 180, TimeSpan.FromMilliseconds(200), new FakeTone(), Ct);
        Assert.AreEqual(VoicemailEnd.Done, end);
        var sent = Sent(rtp);
        // 案内 (0x80 は大きい正の値) を送り、録る間は無音
        Assert.AreEqual(Ulaw.Decode(0x80), sent[0]);
        Assert.IsTrue(sent.Skip(GreetingFrames).All(s => s == 0));
        // 無音 (100 は 256 未満) 200 ms = 10 枚で終える
        Assert.HasCount(GreetingFrames + 10, sent);
        // 終わりの無音は残さない
        var bytes = await File.ReadAllBytesAsync(wav, Ct);
        Assert.HasCount(44, bytes);
        Assert.AreEqual(0, BitConverter.ToInt32(bytes, 40));
    }

    [TestMethod]
    public async Task 留守電は長さかシャープで録り終え案内の間のボタンは数えない()
    {
        using var temp = new Temp();
        var loud = Rtp(1000);
        await Voicemail.RunAsync(loud, Greeting, temp.Path("a.wav"), 1, TimeSpan.FromSeconds(10), new FakeTone(), Ct);
        var a = await File.ReadAllBytesAsync(temp.Path("a.wav"), Ct);
        Assert.HasCount(44 + 8000 * 2, a);
        Assert.AreEqual(8000 * 2, BitConverter.ToInt32(a, 40));
        Assert.AreEqual(1000, BitConverter.ToInt16(a, 44));

        var pressed = Rtp(1000);
        pressed.DtmfIn.Writer.TryWrite(new DtmfEvent('#', TimeSpan.FromMilliseconds(100)));
        var run = Voicemail.RunAsync(pressed, Greeting, temp.Path("b.wav"), 180, TimeSpan.FromSeconds(10), new FakeTone(), Ct);
        // 案内の後に押す
        await AfterGreetingAsync(pressed);
        await Task.Delay(100, Ct);
        Assert.IsFalse(run.IsCompleted);
        pressed.DtmfIn.Writer.TryWrite(new DtmfEvent('#', TimeSpan.FromMilliseconds(100)));
        Assert.AreEqual(VoicemailEnd.Done, await run.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.IsTrue(File.Exists(temp.Path("b.wav")));
    }

    [TestMethod]
    public async Task 留守電の途中でCNGを聞いたらFAXで返し相手が切ったら閉じる()
    {
        using var temp = new Temp();
        Assert.AreEqual(VoicemailEnd.Fax, await Voicemail.RunAsync(Rtp(1000), Greeting, temp.Path("a.wav"), 180, TimeSpan.FromSeconds(10), new FakeTone(at: 3), Ct));
        // 案内の間なので WAV は無い
        Assert.IsFalse(File.Exists(temp.Path("a.wav")));
        // 録り始めてから聞いたら、録った分は閉じて残す (FAX を受けられなければ留守電になる)
        Assert.AreEqual(VoicemailEnd.Fax, await Voicemail.RunAsync(Rtp(1000), Greeting, temp.Path("c.wav"), 180, TimeSpan.FromSeconds(10), new FakeTone(at: GreetingFrames + 60), Ct));
        var faxed = await File.ReadAllBytesAsync(temp.Path("c.wav"), Ct);
        Assert.AreEqual(faxed.Length - 44, BitConverter.ToInt32(faxed, 40));

        using var hangup = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var rtp = Rtp(1000);
        var run = Voicemail.RunAsync(rtp, Greeting, temp.Path("b.wav"), 180, TimeSpan.FromSeconds(10), new FakeTone(), hangup.Token);
        await AfterGreetingAsync(rtp);
        await hangup.CancelAsync();
        Assert.AreEqual(VoicemailEnd.Done, await run);
        var bytes = await File.ReadAllBytesAsync(temp.Path("b.wav"), Ct);
        Assert.AreEqual(bytes.Length - 44, BitConverter.ToInt32(bytes, 40));
    }

    [TestMethod]
    public async Task 案内の間に切れたらWAVを残さず受けられなくなったらそこまでで終える()
    {
        using var temp = new Temp();
        using var hangup = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var rtp = Rtp(1000);
        // 案内を長く (50 秒。時計を速めて 5 秒) して、確かに案内の間に切る
        var run = Voicemail.RunAsync(rtp, new byte[400_000], temp.Path("a.wav"), 180, TimeSpan.FromSeconds(10), new FakeTone(), hangup.Token);
        await rtp.Sent.Reader.ReadAsync(Ct);
        await hangup.CancelAsync();
        Assert.AreEqual(VoicemailEnd.Done, await run);
        Assert.IsFalse(File.Exists(temp.Path("a.wav")));

        var broken = Rtp(1000);
        run = Voicemail.RunAsync(broken, Greeting, temp.Path("b.wav"), 180, TimeSpan.FromSeconds(10), new FakeTone(), Ct);
        await AfterGreetingAsync(broken);
        broken.ReadFails = true;
        Assert.AreEqual(VoicemailEnd.Done, await run.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        var bytes = await File.ReadAllBytesAsync(temp.Path("b.wav"), Ct);
        Assert.AreEqual(bytes.Length - 44, BitConverter.ToInt32(bytes, 40));
    }

    /// <summary>案内とピーを送り終え、録り始めた (無音を 2 枚送った) のを待つ</summary>
    async Task AfterGreetingAsync(FakeRtp rtp)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        for (var i = 0; i < GreetingFrames + 2; i++) await rtp.Sent.Reader.ReadAsync(timeout.Token);
    }

    /// <summary>決めた枚数で手順を終える偽の FAX。届いた音を足して返す</summary>
    sealed class FakeFax(int frames) : IFaxSession
    {
        readonly TaskCompletionSource<FaxResult> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int count;

        public bool Disposed { get; private set; }

        public Task<FaxResult> Completed => done.Task;

        public void Process(ReadOnlySpan<short> received, Span<short> transmit)
        {
            transmit.Fill((short)(received[0] + 1));
            if (++count == frames) done.TrySetResult(new FaxResult(true, 2, 0, null));
        }

        public void Dispose()
        {
            Disposed = true;
            done.TrySetResult(new FaxResult(false, 0, 49, null));
        }
    }

    [TestMethod]
    public async Task FAXは届いた音を渡して返った音を送り終わったら閉じる()
    {
        var rtp = Rtp(7);
        var fax = new FakeFax(5);
        Assert.AreEqual(new FaxResult(true, 2, 0, null), await FaxCall.RunAsync(rtp, fax, Ct));
        Assert.IsTrue(fax.Disposed);
        Assert.AreSequenceEqual(Enumerable.Repeat((short)8, 5).ToList(), Sent(rtp));

        using var hangup = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var run = FaxCall.RunAsync(Rtp(7), new FakeFax(int.MaxValue), hangup.Token);
        await hangup.CancelAsync();
        Assert.AreEqual(49, (await run).Code);

        // 受けられなくなっても (RTP が閉じた) その時点の結果
        var broken = Rtp(7);
        broken.ReadFails = true;
        Assert.AreEqual(49, (await FaxCall.RunAsync(broken, new FakeFax(int.MaxValue), Ct)).Code);
    }
}
