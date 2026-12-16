using Koukan.Codecs;
using Koukan.Fax;
using Koukan.Media.Rtp;

namespace Koukan.Calls;

/// <summary>留守電が終わったわけ</summary>
public enum VoicemailEnd
{
    /// <summary>録り終えた (長さ・無音・#) か、相手が切った (<c>ct</c> を止めた)</summary>
    Done,

    /// <summary>FAX の CNG を聞いた。続けて FAX を受ける</summary>
    Fax,
}

/// <summary>
/// 留守電 (docs/architecture.md の「留守電」)。出た HGW の側の RTP で、案内と「ピー」を送り、届いた音を WAV (8 kHz・16 bit・mono) に録る。
/// 20 ms の時計は <see cref="IRtpSession.ReadAsync"/> (相手が止まっても無音を返す)。WAV は録り始めたときに作る (案内の間に切れたら残らない)
/// </summary>
public static class Voicemail
{
    /// <summary>無音とみなす大きさ (16 bit の値の絶対値の平均)</summary>
    const int SilenceLevel = 256;

    /// <param name="greeting">案内 (8 kHz の μ-law の生のファイル)</param>
    /// <param name="fax">届いた音を渡し、CNG を聞いたら <see cref="VoicemailEnd.Fax"/> で返す (録った WAV は閉じて残す。FAX を受けられたら呼ぶ側が消す)</param>
    /// <param name="ct">相手が切ったら止める。WAV は閉じてから返る (RTP が閉じた・書けなくなったときも、そこまでで Done)</param>
    public static async Task<VoicemailEnd> RunAsync(IRtpSession rtp, byte[] greeting, string wavPath, int maxSeconds, TimeSpan silence, IFaxToneDetector fax, CancellationToken ct)
    {
        var play = new List<byte>(greeting);
        play.AddRange(VoicemailAudio.Beep());
        var maxSamples = maxSeconds * AudioFrame.SampleRate;
        var silenceSamples = (int)(silence.TotalSeconds * AudioFrame.SampleRate);
        var received = new short[AudioFrame.Samples];
        var send = new short[AudioFrame.Samples];
        var pcm = new byte[AudioFrame.Samples * 2];
        // 案内の間に押されたボタンは数えない
        while (rtp.Dtmf.TryRead(out _)) { }
        FileStream? wav = null;
        var written = 0;
        var silent = 0;
        try
        {
            for (var played = 0; ; played += AudioFrame.Samples)
            {
                await rtp.ReadAsync(received, ct);
                if (fax.Process(received)) return VoicemailEnd.Fax;
                if (played < play.Count)
                {
                    // 案内と「ピー」(端は無音で埋める)。終わるまでは録らない
                    for (var i = 0; i < send.Length; i++) send[i] = Ulaw.Decode(played + i < play.Count ? play[played + i] : Ulaw.Silence);
                    rtp.Send(send);
                    while (rtp.Dtmf.TryRead(out _)) { }
                    continue;
                }
                // 相手の機械の NAT と無音の見張りのため、無音を送り続ける
                Array.Clear(send);
                rtp.Send(send);
                if (rtp.Dtmf.TryRead(out var key) && key.Digit == '#') return VoicemailEnd.Done;
                if (wav is null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(wavPath)!);
                    wav = new FileStream(wavPath, FileMode.Create, FileAccess.Write, FileShare.Read);
                    await wav.WriteAsync(VoicemailAudio.WavHeader(0), CancellationToken.None);
                }
                long sum = 0;
                for (var i = 0; i < received.Length; i++)
                {
                    pcm[i * 2] = (byte)received[i];
                    pcm[i * 2 + 1] = (byte)(received[i] >> 8);
                    sum += Math.Abs((int)received[i]);
                }
                // 書きかけで止めると頭の大きさとずれるので、切れたことは次の ReadAsync で拾う
                await wav.WriteAsync(pcm, CancellationToken.None);
                written += received.Length;
                silent = sum / received.Length < SilenceLevel ? silent + received.Length : 0;
                if (written >= maxSamples || silent >= silenceSamples) return VoicemailEnd.Done;
            }
        }
        // 相手が切った・RTP が閉じた・書けなくなった (ディスクが満杯など)。そこまでで録り終える
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException || (ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            return VoicemailEnd.Done;
        }
        finally
        {
            // 無音で録り終えたら、その無音は落とす (黙っていた相手の 10 秒を留守電にしない)
            if (wav is not null) await CloseAsync(wav, (silent >= silenceSamples ? written - silent : written) * 2);
        }
    }

    /// <summary>声の分で切り詰め、頭に大きさを書いて閉じる。書けなくても投げない</summary>
    static async Task CloseAsync(FileStream wav, int bytes)
    {
        try
        {
            await using (wav)
            {
                wav.SetLength(44 + bytes);
                wav.Position = 0;
                await wav.WriteAsync(VoicemailAudio.WavHeader(bytes), CancellationToken.None);
            }
        }
        catch (IOException)
        {
        }
    }
}
