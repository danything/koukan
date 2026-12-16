using System.Text.RegularExpressions;
using Koukan.Ari;
using Koukan.Calls;
using Koukan.Data;

namespace Koukan.Fax;

/// <summary>
/// FAX を送る (docs/architecture.md の「FAX を送る」)。
/// <list type="number">
/// <item>受けたファイル (PDF か JPEG) を <c>fax/out/&lt;id&gt;.pdf</c> に置き、TIFF に描く (<see cref="FaxRenderer"/>)。ファイルの失敗はその場で返す</item>
/// <item>ARI で <c>Local/&lt;番号&gt;@from-ext</c> を呼ぶ (<c>KOUKAN_OUTBOUND=yes</c>。内線と同じ決まりを通る)。回線は 1 つなので 1 通ずつ</item>
/// <item>相手が出て Stasis に入ったら dialplan の <c>sendfax</c> へ移す (SendFAX)</item>
/// <item>res_fax が書く channel の変数を ChannelVarset で覚え、channel が無くなったら結果を履歴に書いて知らせる</item>
/// </list>
/// </summary>
public sealed partial class FaxSender(AriClient ari, CallLog calls, CallFlowConfig config, FaxRenderer renderer, IHostApplicationLifetime lifetime, ILogger<FaxSender> log)
{
    public const int MaxBytes = 20 << 20;
    /// <summary>相手を鳴らす秒数</summary>
    const int RingSeconds = 60;

    sealed class Sending(string id)
    {
        public string Id { get; } = id;
        /// <summary>originate が通った (つなぎ直したときに channel を確かめてよい)</summary>
        public bool Originated { get; set; }
        public bool Answered { get; set; }
        public string? Status { get; set; }
        public int? Pages { get; set; }
        public string? Error { get; set; }
    }

    readonly Lock gate = new();
    readonly Dictionary<string, Sending> sending = [];
    readonly SemaphoreSlim line = new(1, 1);
    /// <summary>PDFium の子は 1 つずつ動かす</summary>
    readonly SemaphoreSlim rendering = new(1, 1);

    /// <summary>結果が決まった FAX (知らせに使う)</summary>
    public event Func<Call, Task>? Completed;

    public static string PdfFile(string id) => $"fax/out/{id}.pdf";

    public static string TiffFile(string id) => $"fax/out/{id}.tif";

    [GeneratedRegex("^0[0-9]{9,10}$")]
    private static partial Regex Domestic();

    /// <summary>宛先の番号。区切り (- と空白と括弧) を落とし、0 から始まる 10 桁か 11 桁だけ通す (緊急通報・内線には送らない)</summary>
    public static string? Number(string? input)
    {
        var n = new string((input ?? "").Where(c => c is not ('-' or ' ' or '(' or ')')).ToArray());
        return Domestic().IsMatch(n) ? n : null;
    }

    /// <summary>ファイルを TIFF にして送り始める。送るのは裏で続ける。ファイルが送れないものなら <see cref="FaxRenderException"/></summary>
    public async Task<string> AcceptAsync(string number, byte[] file, CancellationToken ct)
    {
        var pdf = JpegPdf.IsJpeg(file) ? Wrap(file)
            : file.AsSpan().StartsWith("%PDF-"u8) ? file
            : throw new FaxRenderException("PDF か画像を選んでください");
        var id = Guid.NewGuid().ToString("N");
        var pdfPath = Path.Combine(config.SpoolDir, PdfFile(id));
        await rendering.WaitAsync(ct);
        try
        {
            await File.WriteAllBytesAsync(pdfPath, pdf, ct);
            await renderer.RenderAsync(pdfPath, Path.Combine(config.SpoolDir, TiffFile(id)), ct);
        }
        catch
        {
            File.Delete(pdfPath);
            throw;
        }
        finally
        {
            rendering.Release();
        }
        calls.StartFax(id, number, PdfFile(id), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _ = SendAsync(id, number, lifetime.ApplicationStopping);
        return id;
    }

    byte[] Wrap(byte[] jpeg)
    {
        try
        {
            return JpegPdf.Wrap(jpeg);
        }
        catch (InvalidDataException ex)
        {
            log.LogInformation("JPEG を PDF に包めませんでした: {Message}", ex.Message);
            throw new FaxRenderException("画像を読めませんでした");
        }
    }

    async Task SendAsync(string id, string number, CancellationToken ct)
    {
        try
        {
            await line.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        var s = new Sending(id);
        lock (gate) sending[id] = s;
        try
        {
            var variables = new Dictionary<string, string> { ["KOUKAN_OUTBOUND"] = "yes", ["KOUKAN_FAX"] = id };
            await ari.OriginateFaxAsync($"Local/{number}@from-ext", id, variables, RingSeconds, ct);
            s.Originated = true;
        }
        // どんな失敗でも回線を返す (返さないと次の FAX が送れない)
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("FAX {Id} を発信できませんでした: {Message}", id, ex.Message);
            Finish(id, Outcomes.FaxSendFailed, null, "発信できませんでした");
        }
    }

    /// <summary>送っている FAX のイベントなら扱って true。ほかは着信の流れに任せる</summary>
    public async Task<bool> HandleAsync(AriEvent e, CancellationToken ct)
    {
        if (e.Channel is not { } ch) return false;
        Sending? s;
        lock (gate) s = sending.GetValueOrDefault(ch.Id);
        if (s is null)
        {
            // 終わった後に遅れて出た (koukan が入れ替わったなど)。送るものが無いので切る
            if (e is not { Type: "StasisStart", Args: ["sendfax", ..] }) return false;
            await ari.HangupAsync(ch.Id, ct);
            return true;
        }
        switch (e.Type)
        {
            case "StasisStart":
                s.Answered = true;
                try
                {
                    await ari.ContinueAsync(ch.Id, "sendfax", "s", ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // 切らないと相手とつながったまま残る。結果は channel が無くなってから決まる (送れなかった)
                    log.LogWarning("FAX {Id} を sendfax へ移せませんでした。切ります: {Message}", s.Id, ex.Message);
                    await ari.HangupAsync(ch.Id, ct);
                }
                break;
            case "ChannelVarset" when e.Variable == "FAXSTATUS":
                s.Status = e.Value;
                break;
            case "ChannelVarset" when e.Variable == "FAXPAGES":
                s.Pages = int.TryParse(e.Value, out var pages) ? pages : null;
                break;
            case "ChannelVarset" when e.Variable == "FAXSTATUSSTRING":
                s.Error = e.Value;
                break;
            case "ChannelDestroyed":
                Complete(s, e.Cause);
                break;
        }
        return true;
    }

    /// <summary>WebSocket が切れている間に終わった FAX を片付ける (つなぎ直したとき)</summary>
    public async Task ResyncAsync(CancellationToken ct)
    {
        List<Sending> all;
        lock (gate) all = sending.Values.Where(s => s.Originated).ToList();
        foreach (var s in all)
            if (!await ari.ExistsAsync(s.Id, ct)) Complete(s, null);
    }

    void Complete(Sending s, int? cause)
    {
        if (s.Status == "SUCCESS") Finish(s.Id, Outcomes.FaxSent, s.Pages, null);
        else if (s.Answered) Finish(s.Id, Outcomes.FaxSendFailed, s.Pages, string.IsNullOrEmpty(s.Error) ? "送れませんでした" : s.Error);
        else if (cause == 17) Finish(s.Id, Outcomes.FaxBusy, null, null);
        else
            Finish(s.Id, Outcomes.FaxSendFailed, null, cause switch
            {
                18 or 19 => "相手が出ませんでした",
                21 => "発信を断られました",
                null => "結果が分かりません (ARI が切れていました)",
                _ => $"つながりませんでした (cause {cause})",
            });
    }

    void Finish(string id, string outcome, int? pages, string? error)
    {
        lock (gate)
            if (!sending.Remove(id)) return;
        line.Release();
        // 画面と知らせは短い日本語にするので、元の文はここに残す
        if (error is not null) log.LogInformation("FAX {Id} を送れませんでした: {Error}", id, error);
        calls.FinishFax(id, outcome, pages, error, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        // TIFF は送るためだけのもの。見るのは PDF
        File.Delete(Path.Combine(config.SpoolDir, TiffFile(id)));
        if (calls.Get(id) is { } row && Completed is { } handler) _ = NotifyAsync(handler, row);
    }

    async Task NotifyAsync(Func<Call, Task> handler, Call row)
    {
        try
        {
            await handler(row);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "FAX {Id} の知らせに失敗しました", row.Id);
        }
    }
}
