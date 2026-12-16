using Koukan.Codecs;
using Koukan.Fax;
using Koukan.Media.Rtp;

namespace Koukan.Calls;

/// <summary>出た HGW の側の RTP の上で FAX を送り受けする (G.711 の音のまま。spandsp の T.30)</summary>
public static class FaxCall
{
    /// <summary>
    /// 20 ms ごとに届いた音を <see cref="IFaxSession.Process"/> に渡し、返った音を送る。手順が終わるか、相手が切ったら (<paramref name="ct"/>) 結果を返す。
    /// <paramref name="fax"/> はここで閉じる
    /// </summary>
    public static async Task<FaxResult> RunAsync(IRtpSession rtp, IFaxSession fax, CancellationToken ct)
    {
        using (fax)
        {
            var received = new short[AudioFrame.Samples];
            var send = new short[AudioFrame.Samples];
            try
            {
                while (!fax.Completed.IsCompleted)
                {
                    await rtp.ReadAsync(received, ct);
                    fax.Process(received, send);
                    rtp.Send(send);
                }
            }
            // 相手が切った・受けられなくなった (RTP が閉じた)。どちらもその時点の結果を返す
            catch (Exception ex) when (ex is IOException or ObjectDisposedException || (ex is OperationCanceledException && ct.IsCancellationRequested))
            {
            }
        }
        // 途中で閉じたら、その時点の結果 (T30_ERR_CALLDROPPED など)
        return await fax.Completed;
    }
}
