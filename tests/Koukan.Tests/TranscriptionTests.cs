using System.Diagnostics;
using Koukan.Calls;
using Koukan.Data;
using Koukan.Transcription;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koukan.Tests;

/// <summary>
/// 文字起こしの前後の処理と順番待ち。モデルと sherpa-onnx はテストの中で動かさない
/// (実物はコンテナの中で合成の音と紙で確かめる。docs/architecture.md の「文字起こし」)
/// </summary>
[TestClass]
public sealed class TranscriptionTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Ct => TestContext.CancellationToken;

    [TestMethod]
    [DataRow("〇三の四六七八の九〇一二まで", "03-4678-9012まで")]
    [DataRow("三の四千六百七十八の九千十二", "03-4678-9012")]
    [DataRow("三−四千六百七十八−九千十二まで", "03-4678-9012まで")]
    [DataRow("九十の千二百三十四、五千六百七十八に", "090-1234-5678に")]
    [DataRow("ゼロ九〇 一二三四 五六七八", "090-1234-5678")]
    [DataRow("番号は〇三四六七八九〇一二です", "番号は0346789012です")]
    [DataRow("03の4678の9012", "03-4678-9012")]
    [DataRow("03‐4678‐9012です。", "03-4678-9012です。")]
    [DataRow("1,234,567円です。", "1,234,567円です。")]
    [DataRow("三万五千円になります", "三万五千円になります")]
    [DataRow("十時半から一年近く二日ほど", "十時半から一年近く二日ほど")]
    [DataRow("三の倉庫", "三の倉庫")]
    [DataRow("03-1234.5678まで", "03-1234-5678まで")]
    [DataRow("192.168.10.1", "192.168.10.1")]
    public void 番号らしい数の並びを数字にし落ちた頭の0を足す(string text, string expected) => Assert.AreEqual(expected, PhoneNumbers.Normalize(text));

    [TestMethod]
    public void CTCは続く同じ文字と空をまとめて確からしさを平均する()
    {
        string[] dict = ["", "あ", "い", " "];
        // あ あ 空 あ い い (4 つの文字の候補)
        float[][] steps = [[0.1f, 0.9f, 0, 0], [0.2f, 0.8f, 0, 0], [0.9f, 0.1f, 0, 0], [0.3f, 0.7f, 0, 0], [0, 0, 0.6f, 0.4f], [0, 0, 1, 0]];
        var (text, score) = FaxOcr.CtcDecode([.. steps.SelectMany(s => s)], steps.Length, 4, dict);
        Assert.AreEqual("ああい", text);
        Assert.AreEqual((0.9f + 0.7f + 0.6f) / 3, score, 1e-5f);
        Assert.AreEqual(("", 0f), FaxOcr.CtcDecode([1, 0, 1, 0], 2, 2, dict));
    }

    [TestMethod]
    public void 文字の一覧は空と空白を前後に足す()
    {
        Assert.AreSequenceEqual(new[] { "", "a", "b", " " }, FaxOcr.Dictionary("a\r\nb"));
    }

    [TestMethod]
    public void 傾いた塊を向きのある四角で囲み広げる()
    {
        // 幅 40・高さ 6 の帯を 0.1 ラジアン傾けた点
        var points = new List<PointF>();
        for (var u = 0; u <= 40; u++)
            for (var v = 0; v <= 6; v++)
                points.Add(new(100 + u * MathF.Cos(0.1f) - v * MathF.Sin(0.1f), 50 + u * MathF.Sin(0.1f) + v * MathF.Cos(0.1f)));
        var (rect, shortSide) = FaxOcr.MinAreaRect(points);
        Assert.AreEqual(6, shortSide, 0.01f);
        Assert.AreEqual(40, rect.Width, 0.01f);
        // 左上から時計回り
        Assert.AreEqual(100, rect.P0.X, 0.01f);
        Assert.AreEqual(50, rect.P0.Y, 0.01f);
        Assert.IsGreaterThan(rect.P0.Y, rect.P1.Y);

        // 面積 × 1.6 ÷ 周の長さ = 40×6×1.6÷92 だけ各辺を外へ
        var (grown, side) = FaxOcr.Unclip(rect);
        var d = 40 * 6 * 1.6f / 92;
        Assert.AreEqual(6 + 2 * d, side, 0.01f);
        Assert.AreEqual(40 + 2 * d, grown.Width, 0.01f);
    }

    [TestMethod]
    public void つながった塊を8近傍で分ける()
    {
        var mask = new bool[5 * 3];
        mask[0] = mask[6] = true; // (0,0) と斜めの (1,1)
        mask[4] = mask[14] = true; // (4,0) と離れた (4,2)
        var parts = FaxOcr.Components(mask, 5, 3);
        Assert.HasCount(3, parts);
        Assert.HasCount(2, parts[0]);
    }

    static Quad Box(float x, float y, float w = 50, float h = 20) => new(new(x, y), new(x + w, y), new(x + w, y + h), new(x, y + h));

    [TestMethod]
    public void 枠は上から並べほぼ同じ高さなら左から一行にする()
    {
        var lines = FaxOcr.Lines([(Box(300, 105), "右"), (Box(10, 100), "左"), (Box(10, 10), "見出し"), (Box(10, 200), "下")]);
        Assert.AreSequenceEqual(new[] { "見出し", "左 右", "下" }, lines);
    }

    [TestMethod]
    public void 縦書きの枠は右から一つずつ行にする()
    {
        var lines = FaxOcr.Lines([(Box(10, 100, 20, 300), "二行目"), (Box(40, 102, 20, 200), "一行目")]);
        Assert.AreSequenceEqual(new[] { "一行目", "二行目" }, lines);
    }

    [TestMethod]
    public void 縦長の枠は左へ回して切り出す()
    {
        // 上半分が黒、下半分が白の 10×30
        var pixels = new byte[10 * 30];
        Array.Fill(pixels, (byte)255, 150, 150);
        var crop = FaxOcr.Crop(new GrayImage(10, 30, pixels), Box(0, 0, 10, 30));
        Assert.AreEqual((30, 10), (crop.Width, crop.Height));
        // 左へ 90° 回すと、上が左に来る
        Assert.AreEqual(0, crop[2, 5]);
        Assert.AreEqual(255, crop[27, 5]);
    }

    [TestMethod]
    public void normalのFAXは縦に2倍にする()
    {
        var page = FaxPages.DoubleRows(new GrayImage(2, 2, [1, 2, 3, 4]));
        Assert.AreSequenceEqual(new byte[] { 1, 2, 1, 2, 3, 4, 3, 4 }, page.Pixels);
    }

    [TestMethod]
    public void 声の区間を前後に延ばし隣との間の真ん中で止める()
    {
        var segments = VoicemailStt.Extend([(100, 200), (5000, 6000), (6500, 7000), (9800, 9900)], 400, 10_000);
        Assert.AreSequenceEqual(new[] { (0, 600), (4600, 6250), (6250, 7400), (9400, 10_000) }, segments);
    }

    [TestMethod]
    public void 八kHzをSciPyと同じ値で16kHzにする()
    {
        var x = Enumerable.Range(0, 24).Select(i => (i * 7919 % 101 - 50) / 100f).ToArray();
        var wide = VoicemailStt.Upsample(x);
        Assert.HasCount(48, wide);
        // scipy.signal.resample_poly(x, 2, 1)
        float[] middle = [-0.04477f, 0.16008f, -0.03813f, -0.44023f, -0.48577f, -0.03002f, 0.4258f, 0.3802f, -0.02184f, -0.22011f];
        for (var i = 0; i < middle.Length; i++) Assert.AreEqual(middle[i], wide[17 + i], 2e-5f);
        float[] end = [0.09976f, -0.16008f, -0.14118f];
        for (var i = 0; i < end.Length; i++) Assert.AreEqual(end[i], wide[45 + i], 2e-5f);
    }

    [TestMethod]
    public void 特徴量はHaasのPythonと同じ値になる()
    {
        // 窓とメルの束ねは、モデルのものの代わりに式で作る
        var window = Enumerable.Range(0, 400).Select(i => (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / 400))).ToArray();
        var bank = new float[128 * 257];
        for (var m = 0; m < 128; m++) (bank[m * 257 + 2 * m], bank[m * 257 + 2 * m + 1], bank[m * 257 + 2 * m + 2]) = (0.5f, 1, 0.5f);
        var x = Enumerable.Range(0, 850).Select(i => (float)(0.3 * Math.Sin(0.2 * i) + (i * 7919 % 101 - 50) / 500.0)).ToArray();
        var (mel, frames) = new LogMel(window, bank).Compute(x);
        Assert.AreEqual(5, frames);
        // ondevice/common/runtime.py の MelFrontend
        (int Mel, float[] Values)[] expected =
        [
            (0, [1.6728f, 0.1848f, -0.5394f, -0.5966f, -0.7216f]),
            (8, [-1.7866f, 0.4646f, 0.4818f, 0.3609f, 0.4793f]),
            (127, [-1.5934f, 1.1844f, 0.1477f, 0.1185f, 0.1428f]),
        ];
        foreach (var (m, values) in expected)
            for (var t = 0; t < frames; t++) Assert.AreEqual(values[t], mel[m * frames + t], 1e-3f);
    }

    [TestMethod]
    public void TDTは幅だけ進み空は必ず一コマ進む()
    {
        const int Blank = 9;
        var asked = new List<string>();
        // コマ 0 で 1 (幅 0) と 2 (幅 2)、コマ 2 は空 (幅 0)、コマ 3 で 3 (幅 4、終わりを越える)
        var labels = Haas.Greedy(5, Blank, 10,
            t =>
            {
                asked.Add($"joint {t}");
                return (3, 4);
            },
            (label, t) =>
            {
                asked.Add($"step {label} {t}");
                return label switch { Blank => (1, 0), 1 => (2, 2), _ => (Blank, 0) };
            });
        Assert.AreSequenceEqual(new[] { 1, 2, 3 }, labels);
        Assert.AreSequenceEqual(new[] { "step 9 0", "step 1 0", "step 2 2", "joint 3" }, asked);
    }

    [TestMethod]
    public void TDTは一コマで出し続けたら次のコマへ進む()
    {
        // 幅 0 の字を出し続けるモデル
        Assert.HasCount(2 * 3, Haas.Greedy(2, 9, 3, _ => (1, 0), (_, _) => (1, 0)));
        Assert.IsEmpty(Haas.Greedy(0, 9, 3, _ => (1, 0), (_, _) => (1, 0)));
    }

    [TestMethod]
    public void 片をつなぎ句読点の前の空白を消す()
    {
        Assert.AreEqual("もしもし、山田です 髙", Haas.Detokenize(["▁もし", "もし", "▁", "、", "山田", "です", "▁", "<0xE9>", "<0xAB>", "<0x99>"]));
        Assert.AreEqual("", Haas.Detokenize([]));
    }

    [TestMethod]
    public void 三十秒を超える音は静かなところで切る()
    {
        const int Rate = Haas.SampleRate;
        var x = new float[70 * Rate];
        Array.Fill(x, 0.1f);
        x.AsSpan(29 * Rate, 3200).Fill(0.01f);
        x.AsSpan(61 * Rate, 3200).Clear();
        // ondevice/common/runtime.py の split_at_quiet_points
        Assert.AreSequenceEqual(new[] { (0, 464_800), (464_800, 976_800), (976_800, 70 * Rate) }, Haas.Split(x));
        Assert.AreSequenceEqual(new[] { (0, 30 * Rate) }, Haas.Split(x.AsSpan(0, 30 * Rate)));
    }

    [TestMethod]
    public void 留守電のWAVを読む()
    {
        short[] pcm = [0, 16384, -32768];
        var wav = VoicemailAudio.WavHeader(pcm.Length * 2).Concat(pcm.SelectMany(BitConverter.GetBytes)).ToArray();
        Assert.AreSequenceEqual(new[] { 0f, 0.5f, -1f }, VoicemailStt.ReadWav(wav));
        Assert.ThrowsExactly<InvalidDataException>(() => VoicemailStt.ReadWav("RIFF\0\0\0\0WAVE"u8));
    }

    static TranscribeProcess Fake(string script, TimeSpan voicemail, TimeSpan perPage) => new("/bin/sh", ["-c", script, "sh"], voicemail, perPage);

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task 子の行を集め一行目をすぐ渡す()
    {
        var first = new List<string>();
        var lines = await Fake("""[ "$1" = voicemail ] && [ "$3" = /m ] && echo "text もしもし" && echo "noise" && echo "text 山田です" """, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5))
            .RunAsync(TranscribeProcess.Voicemail, "a.wav", "/m", first.Add, Ct);
        Assert.AreSequenceEqual(new[] { "もしもし", "山田です" }, lines);
        Assert.AreSequenceEqual(lines, first);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task FAXはページを終えるたびに時間を測り直す()
    {
        var lines = await Fake("""for i in 1 2 3 4; do sleep 0.3; echo "text $i"; echo "page $i"; done""", TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1))
            .RunAsync(TranscribeProcess.Fax, "a.tif", "/m", _ => { }, Ct);
        Assert.HasCount(4, lines);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task 留守電は行が読めるたびに時間を測り直す()
    {
        var lines = await Fake("""for i in 1 2 3 4; do sleep 0.3; echo "text $i"; done""", TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(100))
            .RunAsync(TranscribeProcess.Voicemail, "a.wav", "/m", _ => { }, Ct);
        Assert.HasCount(4, lines);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task 長すぎるか落ちたら子を殺して例外にする()
    {
        var watch = Stopwatch.StartNew();
        var slow = await Assert.ThrowsExactlyAsync<TranscribeException>(() =>
            Fake("echo 'text a'; exec sleep 30", TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(30)).RunAsync(TranscribeProcess.Voicemail, "a.wav", "/m", _ => { }, Ct));
        Assert.AreEqual("時間がかかりすぎました", slow.Message);
        Assert.IsLessThan(10, watch.Elapsed.TotalSeconds);
        var crash = await Assert.ThrowsExactlyAsync<TranscribeException>(() =>
            Fake("echo 'TIFF を開けません' >&2; exit 2", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)).RunAsync(TranscribeProcess.Fax, "a.tif", "/m", _ => { }, Ct));
        Assert.AreEqual("終了コード 2 TIFF を開けません", crash.Message);
    }

    sealed class Setup : IDisposable
    {
        public Temp Temp { get; } = new();
        public CallLog Calls { get; }

        public Setup() => Calls = new CallLog(new Db(Temp.Path("koukan.db")));

        public Call Add(string id, string outcome, long at, string? transcript = null)
        {
            Calls.Start(id, "0312345678", "", at);
            Calls.End(id, at, outcome, $"{(outcome == Outcomes.Fax ? "fax" : "voicemail")}/{id}");
            if (transcript is not null) Calls.SetTranscript(id, transcript);
            return Calls.Get(id)!;
        }

        /// <summary>子の代わり。$2 (ファイル) の名前を順に log に書き、"bad" なら落ちる</summary>
        public Transcriber Transcriber(string script) => new(Calls, Temp.Path("spool"), Temp.Dir,
            Fake($"echo \"$2\" >> {Temp.Path("log")}; " + script, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)), NullLogger<Transcriber>.Instance);

        public string[] Log() => File.Exists(Temp.Path("log")) ? [.. File.ReadAllLines(Temp.Path("log")).Select(l => Path.GetFileName(l))] : [];

        public void Dispose() => Temp.Dispose();
    }

    static async Task UntilAsync(Func<bool> done, CancellationToken ct)
    {
        while (!done()) await Task.Delay(20, ct);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task 起動のときNULLのものを新しい順に文字にし失敗は空にする()
    {
        using var s = new Setup();
        s.Add("old", Outcomes.Voicemail, 1);
        s.Add("new", Outcomes.Fax, 3);
        s.Add("bad", Outcomes.Voicemail, 2);
        s.Add("done", Outcomes.Voicemail, 4, "済み");
        s.Add("missed", Outcomes.Missed, 5);
        using var t = s.Transcriber("""case "$2" in *bad) exit 1;; esac; echo "text $(basename "$2") の中身" """);
        await t.StartAsync(Ct);
        await UntilAsync(() => s.Calls.ListUntranscribed().Count == 0, Ct);
        await t.StopAsync(Ct);
        Assert.AreSequenceEqual(new[] { "new", "bad", "old" }, s.Log());
        Assert.AreEqual("new の中身", s.Calls.Get("new")!.Transcript);
        Assert.AreEqual("", s.Calls.Get("bad")!.Transcript);
        Assert.AreEqual("済み", s.Calls.Get("done")!.Transcript);
        Assert.IsNull(s.Calls.Get("missed")!.Transcript);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task 一行目を待ち間に合わなければnull()
    {
        using var s = new Setup();
        using var t = s.Transcriber("""echo "text 一行目"; echo "text 二行目"; sleep 1""");
        await t.StartAsync(Ct);
        var call = s.Add("vm", Outcomes.Voicemail, 1);
        t.Enqueue(call);
        Assert.AreEqual("一行目", await t.FirstLineAsync("vm", TimeSpan.FromSeconds(5), Ct));
        await UntilAsync(() => s.Calls.Get("vm")!.Transcript is not null, Ct);
        Assert.AreEqual("一行目\n二行目", s.Calls.Get("vm")!.Transcript);

        // 順番待ちに無いもの・待ちきれないもの
        Assert.IsNull(await t.FirstLineAsync("vm", TimeSpan.FromSeconds(5), Ct));
        using var slow = s.Transcriber("sleep 3");
        await slow.StartAsync(Ct);
        slow.Enqueue(s.Add("vm2", Outcomes.Voicemail, 2));
        Assert.IsNull(await slow.FirstLineAsync("vm2", TimeSpan.FromMilliseconds(200), Ct));
        await slow.StopAsync(Ct);
        await t.StopAsync(Ct);
    }
}
