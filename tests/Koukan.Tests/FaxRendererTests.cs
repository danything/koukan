using System.Diagnostics;
using Koukan.Fax;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koukan.Tests;

/// <summary>
/// PDFium を動かす子のプロセスの見張り。子は偽物 (sh のスクリプト) にする。引数は $1 が PDF、$2 が TIFF
/// </summary>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
public sealed class FaxRendererTests
{
    public TestContext TestContext { get; set; } = null!;

    static FaxRenderer Fake(string script, TimeSpan perPage) => new("/bin/sh", ["-c", script, "sh"], perPage, NullLogger<FaxRenderer>.Instance);

    [TestMethod]
    public async Task ページを描くたびに時間を測り直す()
    {
        using var temp = new Temp();
        var tiff = temp.Path("out.tif");
        // 全部で 1.2 秒かかるが、1 ページは 0.3 秒
        var pages = await Fake("""for i in 1 2 3 4; do sleep 0.3; echo "page $i"; done; printf x > "$2" """, TimeSpan.FromSeconds(1))
            .RenderAsync(temp.Path("in.pdf"), tiff, TestContext.CancellationToken);
        Assert.AreEqual(4, pages);
        Assert.IsTrue(File.Exists(tiff));
    }

    [TestMethod]
    public async Task 一つのページが長すぎたら子を殺す()
    {
        using var temp = new Temp();
        var tiff = temp.Path("out.tif");
        var watch = Stopwatch.StartNew();
        var ex = await Assert.ThrowsExactlyAsync<FaxRenderException>(() =>
            Fake("""printf x > "$2"; echo "page 1"; exec sleep 30""", TimeSpan.FromMilliseconds(500)).RenderAsync(temp.Path("in.pdf"), tiff, TestContext.CancellationToken));
        Assert.AreEqual("PDF を絵にするのに時間がかかりすぎました (2 ページ目)", ex.Message);
        Assert.IsLessThan(10, watch.Elapsed.TotalSeconds);
        // 書きかけの TIFF は残さない
        Assert.IsFalse(File.Exists(tiff));
    }

    [TestMethod]
    public async Task 子が落ちたら標準エラーは出さず決まった文で返す()
    {
        using var temp = new Temp();
        var tiff = temp.Path("out.tif");
        var ex = await Assert.ThrowsExactlyAsync<FaxRenderException>(() =>
            Fake("""printf x > "$2"; echo "page 1"; echo "Unhandled exception. /app/koukan" >&2; kill -SEGV $$""", TimeSpan.FromSeconds(5)).RenderAsync(temp.Path("in.pdf"), tiff, TestContext.CancellationToken));
        Assert.AreEqual("PDF を絵にできませんでした", ex.Message);
        Assert.IsFalse(File.Exists(tiff));
    }

    [TestMethod]
    public async Task 子を起こせなければ決まった文で返す()
    {
        using var temp = new Temp();
        var ex = await Assert.ThrowsExactlyAsync<FaxRenderException>(() =>
            new FaxRenderer(temp.Path("none"), [], TimeSpan.FromSeconds(5), NullLogger<FaxRenderer>.Instance).RenderAsync(temp.Path("in.pdf"), temp.Path("out.tif"), TestContext.CancellationToken));
        Assert.AreEqual("PDF を絵にできませんでした", ex.Message);
    }

    [TestMethod]
    public async Task 終了コード2は子の文をそのまま返す()
    {
        using var temp = new Temp();
        var ex = await Assert.ThrowsExactlyAsync<FaxRenderException>(() =>
            Fake("""echo "ページが多すぎます (51 ページ。50 ページまで)" >&2; exit 2""", TimeSpan.FromSeconds(5)).RenderAsync(temp.Path("in.pdf"), temp.Path("out.tif"), TestContext.CancellationToken));
        Assert.AreEqual("ページが多すぎます (51 ページ。50 ページまで)", ex.Message);
    }
}
