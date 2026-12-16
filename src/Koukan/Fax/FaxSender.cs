using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Koukan.Calls;
using Koukan.Codecs;
using Koukan.Data;
using Koukan.Media.Rtp;
using Koukan.Phones;
using Koukan.Sip;

namespace Koukan.Fax;

/// <summary>
/// FAX を送る (docs/architecture.md の「FAX を送る」)。
/// <list type="number">
/// <item>受けたファイル (PDF か JPEG) を <c>fax/out/&lt;id&gt;.pdf</c> に置き、TIFF に描く (<see cref="FaxRenderer"/>)。ファイルの失敗はその場で返す</item>
/// <item>HGW へ INVITE する (内線と同じ決まりを通す)。回線は 1 つなので 1 通ずつ。60 秒で出なければ切る</item>
/// <item>出たら HGW の側の RTP の上で送り (<see cref="FaxCall"/>)、結果を履歴に書いて知らせる</item>
/// </list>
/// </summary>
public sealed partial class FaxSender(ISipUserAgent ua, IRtpSessionFactory rtp, IFaxSessionFactory faxes, PhoneConfig phones, CallLog calls, CallFlowConfig config,
    FaxRenderer renderer, IHostApplicationLifetime lifetime, ILogger<FaxSender> log, OutsideLine? outsideLine = null)
{
    public const int MaxBytes = 20 << 20;
    /// <summary>相手を鳴らす秒数 (端末設備等規則 32 条の 3 の 2 分より短く)</summary>
    const int RingSeconds = 60;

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
            log.LogInformation("JPEG を PDF に包めませんでした: {Message}", LogText.Safe(ex.Message));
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
        var (outcome, pages, error) = (Outcomes.FaxSendFailed, (int?)null, (string?)"送れませんでした");
        try
        {
            (outcome, pages, error) = await CallAsync(id, number, ct);
        }
        // どんな失敗でも回線を返す (返さないと次の FAX が送れない)
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "FAX {Id} を送れませんでした", id);
        }
        catch (OperationCanceledException)
        {
            error = "送っている途中で koukan が止まりました";
        }
        finally
        {
            line.Release();
        }
        Finish(id, outcome, pages, error);
    }

    /// <summary>HGW へかけ (60 秒まで鳴らす)、出たら送る。結果は履歴の値</summary>
    async Task<(string Outcome, int? Pages, string? Error)> CallAsync(string id, string number, CancellationToken ct)
    {
        // 内線と同じ決まりを、外線を許した内線として通す (0570 などは断る)
        if (DialPlan.Route(number, phones.Extensions, outbound: true) is not ToHgw { Emergency: false })
            return (Outcomes.FaxSendFailed, null, "この番号には送れません");
        var outside = outsideLine ?? new OutsideLine(phones);
        // 外線を使っている間はかけない (かけると相手の話し中と見分けられない)
        if (outside.Busy) return (Outcomes.FaxSendFailed, null, "回線を使っています");
        using var busy = outside.Use();
        await using var media = await outside.MediaAsync(rtp, ct);
        var dialog = await ua.InviteAsync(outside.Invite(number, media.Offer()), ct);
        await using (dialog)
        {
            using var ring = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ring.CancelAfter(TimeSpan.FromSeconds(RingSeconds));
            // 信頼できる 1xx の答え (網)。2xx の SDP は見ない
            var early = false;
            try
            {
                while (true)
                {
                    switch (await dialog.Events.ReadAsync(ring.Token))
                    {
                        case SipProvisional { Sdp: { } sdp }:
                            early = media.ApplyAnswer(sdp);
                            break;
                        case SipReoffered r:
                            // 出る前の UPDATE (網のトーキ) に答える。FAX の音はまだ出さない
                            try
                            {
                                if (media.Answer(r.Sdp) is { } answer) await dialog.AnswerReofferAsync(answer, ring.Token);
                                else await dialog.RejectReofferAsync(488, media.Refusal, ring.Token);
                            }
                            catch (InvalidOperationException)
                            {
                                // 相手が取り消した・もう終わった。終わりは SipEnded で届く
                            }
                            break;
                        case SipAnswered a when a.Early ? early : media.ApplyAnswer(a.Sdp):
                            return await TransmitAsync(id, dialog, media, ct);
                        case SipAnswered:
                            return (Outcomes.FaxSendFailed, null, "相手の音の形が合いませんでした");
                        case SipEnded { StatusCode: 486 or 600 }:
                            return (Outcomes.FaxBusy, null, null);
                        case SipEnded { StatusCode: 403 or 603 }:
                            return (Outcomes.FaxSendFailed, null, "発信を断られました");
                        case SipEnded { StatusCode: 480 or 408 }:
                            return (Outcomes.FaxSendFailed, null, "相手が出ませんでした");
                        case SipEnded e:
                            return (Outcomes.FaxSendFailed, null, $"つながりませんでした ({e.StatusCode?.ToString(CultureInfo.InvariantCulture) ?? e.Reason.ToString()})");
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return (Outcomes.FaxSendFailed, null, "相手が出ませんでした");
            }
            catch (ChannelClosedException)
            {
                return (Outcomes.FaxSendFailed, null, "つながりませんでした");
            }
        }
    }

    /// <summary>出た相手へ送る。相手が切ったらその時点の結果</summary>
    async Task<(string Outcome, int? Pages, string? Error)> TransmitAsync(string id, ISipDialog dialog, MediaLeg media, CancellationToken ct)
    {
        using var hangup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // 相手が切ったら止める (re-INVITE は受けない。T.38 (m=image) への切り替えは 488 と Warning 304 で断る)
        var watch = Task.Run(async () =>
        {
            await foreach (var e in dialog.Events.ReadAllAsync(CancellationToken.None))
            {
                if (e is SipEnded) break;
                // 断れなくても (取り消された・切れた) 送るのは続ける
                if (e is SipReoffered)
                    try
                    {
                        await dialog.RejectReofferAsync(488, 304, CancellationToken.None);
                    }
                    catch (Exception)
                    {
                    }
            }
            await hangup.CancelAsync();
        }, CancellationToken.None);
        var result = await FaxCall.RunAsync(media.Rtp, faxes.Create(new FaxOptions(Path.Combine(config.SpoolDir, TiffFile(id)), Sending: true)), hangup.Token);
        await dialog.HangUpAsync(CancellationToken.None);
        await watch;
        return result.Success ? (Outcomes.FaxSent, result.Pages, null) : (Outcomes.FaxSendFailed, result.Pages, T30.Describe(result.Code));
    }

    void Finish(string id, string outcome, int? pages, string? error)
    {
        // 画面と知らせは短い日本語にするので、元の文はここに残す
        if (error is not null) log.LogInformation("FAX {Id} を送れませんでした: {Error}", id, error);
        try
        {
            calls.FinishFax(id, outcome, pages, error, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (calls.Get(id) is { } row && Completed is { } handler) _ = NotifyAsync(handler, row);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "FAX {Id} の履歴を書けませんでした", id);
        }
        // TIFF は送るためだけのもの (見るのは PDF)。履歴に書けなくても消す
        try
        {
            File.Delete(Path.Combine(config.SpoolDir, TiffFile(id)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "FAX {Id} の TIFF を消せませんでした", id);
        }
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
