using Koukan.Calls;
using Koukan.Codecs;
using Koukan.Fax;
using Koukan.Media.Rtp;

namespace Koukan.Phones;

/// <summary>音を渡し終えたわけ</summary>
public enum PumpEnd
{
    /// <summary>止めた (ct)</summary>
    Stopped,

    /// <summary>受けられない・送れない</summary>
    Failed,

    /// <summary>FAX の CNG を聞いた</summary>
    Fax,
}

/// <summary>片側の音をもう片側へ渡す (受ける側の 20 ms の時計で回る)。DTMF も渡す</summary>
public static class MediaPump
{
    /// <param name="tone">渡した音を聞かせ、CNG を聞いたら <see cref="PumpEnd.Fax"/> で止める (HGW から内線へ)。null なら聞かない</param>
    /// <param name="held"><paramref name="from"/> の相手が保留にしている間 true。その間は受けた音の代わりに保留音を送る (みなし保留)。null なら見ない</param>
    public static async Task<PumpEnd> RunAsync(IRtpSession from, IRtpSession to, ILogger log, CancellationToken ct, IFaxToneDetector? tone = null, Func<bool>? held = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var dtmf = Task.Run(async () =>
        {
            await foreach (var d in from.Dtmf.ReadAllAsync(stop.Token))
            {
                try
                {
                    await to.SendDtmfAsync(d.Digit, stop.Token);
                }
                catch (InvalidOperationException ex)
                {
                    // 相手が telephone-event を持たない。ボタンは捨て、次も試す
                    log.LogInformation("DTMF を渡せませんでした: {Message}", LogText.Safe(ex.Message));
                }
            }
        }, stop.Token);
        var end = PumpEnd.Stopped;
        try
        {
            var frame = new short[AudioFrame.Samples];
            var hold = new HoldTone();
            while (!stop.IsCancellationRequested)
            {
                await from.ReadAsync(frame, stop.Token);
                if (tone?.Process(frame) == true)
                {
                    end = PumpEnd.Fax;
                    break;
                }
                if (held?.Invoke() == true) hold.Next(frame);
                to.Send(frame);
            }
        }
        catch (Exception) when (stop.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "音を渡せなくなりました");
            end = PumpEnd.Failed;
        }
        await stop.CancelAsync();
        try
        {
            await dtmf;
        }
        catch (Exception) when (stop.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "DTMF を渡せなくなりました");
        }
        return end;
    }
}
