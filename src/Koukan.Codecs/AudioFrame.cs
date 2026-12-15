namespace Koukan.Codecs;

/// <summary>
/// koukan の中で回す音の 1 枚: 8 kHz・16 bit の PCM・mono・20 ms (160 標本)。
/// コーデック・RTP・FAX・留守電の間は、この形の <c>Span&lt;short&gt;</c> で渡す
/// </summary>
public static class AudioFrame
{
    public const int SampleRate = 8000;

    public const int Milliseconds = 20;

    /// <summary>1 枚の標本の数</summary>
    public const int Samples = SampleRate * Milliseconds / 1000;

    /// <summary>1 つのパケットから戻せる標本の最大 (Opus の 120 ms)。<see cref="IAudioCodec.Decode"/> に渡す場所の大きさ</summary>
    public const int MaxSamples = SampleRate * 120 / 1000;

    /// <summary>1 枚を符号にしたときの最大のバイト数 (Opus の 1 パケットの最大)</summary>
    public const int MaxPayloadBytes = 1275;
}
