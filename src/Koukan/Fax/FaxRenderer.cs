using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Koukan.Fax;

/// <summary>PDF を FAX の TIFF にできなかった。Message には画面にそのまま出す文だけを入れる</summary>
public sealed class FaxRenderException(string message) : Exception(message);

/// <summary>
/// PDF を FAX の TIFF にする (204×196 dpi、幅 1728 点、しきい値で白黒)。
/// PDFium は別のプロセス (koukan 自身を <c>render-fax &lt;pdf&gt; &lt;tiff&gt;</c> で起こす) で動かし、
/// 壊れた PDF で落ちても、1 ページに <c>perPage</c> より長くかかっても、koukan は落ちない。
/// 子は 1 ページ描くたびに標準出力に <c>page &lt;n&gt;</c> と書き、親はそのたびに時間を測り直す
/// </summary>
public sealed class FaxRenderer(string fileName, IReadOnlyList<string> prefix, TimeSpan perPage, ILogger<FaxRenderer> log)
{
    public const string Command = "render-fax";
    /// <summary>思わぬ失敗のときに画面に出す文 (中の様子はログにだけ書く)</summary>
    const string Failed = "PDF を絵にできませんでした";
    public const int MaxPages = 50;
    /// <summary>1 ページの縦の点の数の上限 (A4 で 2347 点。おかしな縦長のページで大きな絵を作らない)</summary>
    const int MaxRows = 4096;

    /// <summary>koukan 自身を子にする</summary>
    public static FaxRenderer Self(ILogger<FaxRenderer> log) => new(Environment.ProcessPath ?? throw new InvalidOperationException("実行ファイルの場所が分かりません"), [Command], TimeSpan.FromSeconds(10), log);

    /// <summary>描いたページの数を返す。できなければ <see cref="FaxRenderException"/> (TIFF は残さない)</summary>
    public async Task<int> RenderAsync(string pdf, string tiff, CancellationToken ct)
    {
        var start = new ProcessStartInfo(fileName) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        // 子は外から来たファイルを読むので、秘密 (OIDC_CLIENT_SECRET など) の入った環境変数を渡さない
        start.Environment.Clear();
        foreach (var a in prefix.Append(pdf).Append(tiff)) start.ArgumentList.Add(a);
        using var child = Start(start);
        var stderr = child.StandardError.ReadToEndAsync(CancellationToken.None);
        var pages = 0;
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            while (true)
            {
                timer.CancelAfter(perPage);
                // パイプの読みが取り消しで止まらなくても待ちは切る (子を殺せばパイプは閉じる)
                var line = await child.StandardOutput.ReadLineAsync(timer.Token).AsTask().WaitAsync(timer.Token);
                if (line is null) break;
                if (line.StartsWith("page ", StringComparison.Ordinal) && int.TryParse(line.AsSpan(5), CultureInfo.InvariantCulture, out var n)) pages = n;
            }
            await child.WaitForExitAsync(timer.Token);
        }
        catch (OperationCanceledException)
        {
            child.Kill(entireProcessTree: true);
            child.WaitForExit();
            File.Delete(tiff);
            if (ct.IsCancellationRequested) throw;
            log.LogWarning("PDF を絵にする子が {Page} ページ目で時間切れになったので殺しました", pages + 1);
            throw new FaxRenderException($"PDF を絵にするのに時間がかかりすぎました ({pages + 1} ページ目)");
        }
        if (child.ExitCode == 0) return pages;
        File.Delete(tiff);
        var message = (await stderr).Trim();
        if (child.ExitCode == 2 && message != "") throw new FaxRenderException(message.Length > 300 ? message[..300] : message);
        log.LogError("PDF を絵にする子が終了コード {ExitCode} で終わりました: {Stderr}", child.ExitCode, LogText.Safe(message));
        throw new FaxRenderException(Failed);
    }

    Process Start(ProcessStartInfo start)
    {
        try
        {
            // nosemgrep: csharp_injection_rule-CommandInjection -- シェルを通さない (UseShellExecute=false + ArgumentList)。実行ファイルは koukan 自身
            return Process.Start(start)!;
        }
        catch (Win32Exception ex)
        {
            log.LogError(ex, "PDF を絵にする子のプロセスを起こせませんでした");
            throw new FaxRenderException(Failed);
        }
    }

    /// <summary>
    /// 子のプロセスの本体 (Program.cs の <c>render-fax</c>)。PDFium はこのスレッドからだけ呼ぶ。
    /// 送り手に見せる失敗 (ページが多い・PDF でない) は終了コード 2 で、文は標準エラーに書く
    /// </summary>
    public static int RunChild(string pdf, string tiff)
    {
        try
        {
            var pages = Render(pdf, Console.Out);
            using var file = File.Create(tiff);
            FaxTiff.Write(file, pages);
            return 0;
        }
        catch (InvalidDataException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
    }

    static List<FaxPage> Render(string path, TextWriter progress)
    {
        Pdfium.InitLibrary();
        var doc = Pdfium.LoadDocument(path, null);
        if (doc == 0)
            throw new InvalidDataException(Pdfium.GetLastError().Value switch
            {
                3 => "PDF ではないか、壊れています",
                4 or 5 => "パスワードの掛かった PDF は送れません",
                var e => $"PDF を開けません (PDFium のエラー {e})",
            });
        try
        {
            var count = Pdfium.GetPageCount(doc);
            if (count <= 0) throw new InvalidDataException("PDF にページがありません");
            if (count > MaxPages) throw new InvalidDataException($"ページが多すぎます ({count} ページ。{MaxPages} ページまで)");
            var pages = new List<FaxPage>(count);
            for (var i = 0; i < count; i++)
            {
                var page = Pdfium.LoadPage(doc, i);
                if (page == 0) throw new InvalidDataException($"{i + 1} ページ目を読めません");
                try
                {
                    pages.Add(RenderPage(page));
                }
                finally
                {
                    Pdfium.ClosePage(page);
                }
                progress.WriteLine($"page {i + 1}");
                progress.Flush();
            }
            return pages;
        }
        finally
        {
            Pdfium.CloseDocument(doc);
        }
    }

    static FaxPage RenderPage(nint page)
    {
        double w = Pdfium.GetPageWidth(page), h = Pdfium.GetPageHeight(page);
        if (!(w > 0 && h > 0)) throw new InvalidDataException("ページの大きさが 0 です");
        // 横長のページは 90° 回して縦にする (幅を 1728 点にそろえると小さくなりすぎる)
        var rotate = w > h ? 1 : 0;
        if (rotate == 1) (w, h) = (h, w);
        const int Width = FaxTiff.Width;
        var height = Math.Max(1, (int)Math.Round(h / w * Width * FaxTiff.YDpi / FaxTiff.XDpi));
        if (height > MaxRows) throw new InvalidDataException("ページが縦に長すぎます");
        var bitmap = Pdfium.BitmapCreate(Width, height, 0);
        if (bitmap == 0) throw new InvalidDataException("絵の場所を取れません");
        try
        {
            Pdfium.BitmapFillRect(bitmap, 0, 0, Width, height, new CULong(0xFFFFFFFF));
            Pdfium.RenderPageBitmap(bitmap, page, 0, 0, Width, height, rotate, Pdfium.Annot | Pdfium.Printing);
            var stride = Pdfium.BitmapGetStride(bitmap);
            var bgrx = new byte[stride * height];
            Marshal.Copy(Pdfium.BitmapGetBuffer(bitmap), bgrx, 0, bgrx.Length);
            var gray = new byte[Width * height];
            for (var y = 0; y < height; y++)
                for (var x = 0; x < Width; x++)
                {
                    var p = y * stride + x * 4;
                    // BT.601 の明るさ (B・G・R の順)
                    gray[y * Width + x] = (byte)((bgrx[p] * 29 + bgrx[p + 1] * 150 + bgrx[p + 2] * 77) >> 8);
                }
            return FaxTiff.Threshold(gray, Width, height, Width);
        }
        finally
        {
            Pdfium.BitmapDestroy(bitmap);
        }
    }
}
