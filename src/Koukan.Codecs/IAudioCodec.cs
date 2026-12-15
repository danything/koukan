namespace Koukan.Codecs;

/// <summary>
/// 1 つの通話の音のコーデック。送る側 (Encode) と受ける側 (Decode・Conceal) は別の状態を持つので、別のスレッドから呼んでよい。
/// 同じ側を同時に 2 つ呼ばない
/// </summary>
public interface IAudioCodec : IDisposable
{
    CodecInfo Info { get; }

    /// <summary>1 枚 (<see cref="AudioFrame.Samples"/> 標本) を符号にする。書いたバイト数を返す (<paramref name="payload"/> は <see cref="AudioFrame.MaxPayloadBytes"/> あれば足りる)</summary>
    int Encode(ReadOnlySpan<short> frame, Span<byte> payload);

    /// <summary>届いたパケットを PCM に戻す。書いた標本の数 (20 ms なら 160) を返す (<paramref name="pcm"/> は <see cref="AudioFrame.MaxSamples"/> あれば足りる)</summary>
    int Decode(ReadOnlySpan<byte> payload, Span<short> pcm);

    /// <summary>
    /// 欠けた 1 枚 (<see cref="AudioFrame.Samples"/> 標本) を埋める。<paramref name="next"/> は欠けの次に届いたパケット (無ければ空)。
    /// Opus は次のパケットの FEC か PLC で埋め、ほかは無音で埋める
    /// </summary>
    void Conceal(ReadOnlySpan<byte> next, Span<short> frame);
}

/// <summary>SDP に書くコーデックの値</summary>
/// <param name="Name">rtpmap の名前 (opus・G722・PCMU)</param>
/// <param name="ClockRate">RTP の時計 (Opus は 48000、G.722 は RFC 3551 の決まりで 8000)</param>
/// <param name="Channels">rtpmap の音の数 (Opus は 2 と書く決まり。中身は mono)</param>
/// <param name="StaticPayloadType">決まったペイロード型 (PCMU は 0、G722 は 9)。Opus は null で、SDP で動的に決める</param>
/// <param name="Fmtp">a=fmtp の値。無ければ null</param>
public sealed record CodecInfo(string Name, int ClockRate, int Channels, int? StaticPayloadType, string? Fmtp)
{
    /// <summary>a=rtpmap の値 (ペイロード型の後ろ)</summary>
    public string Rtpmap => Channels == 1 ? $"{Name}/{ClockRate}" : $"{Name}/{ClockRate}/{Channels}";

    /// <summary>1 枚 (20 ms) ごとに RTP の timestamp を進める量</summary>
    public int TimestampStep => ClockRate * AudioFrame.Milliseconds / 1000;
}
