namespace Koukan.Codecs;

/// <summary>G.711 μ-law と 16 bit の PCM の行き来 (ITU-T G.711)。HGW と Asterisk との間の音</summary>
public static class Ulaw
{
    /// <summary>無音の μ-law</summary>
    public const byte Silence = 0xFF;

    const int Bias = 0x84;

    public static short Decode(byte u)
    {
        u = (byte)~u;
        var t = (((u & 0x0F) << 3) + Bias) << ((u & 0x70) >> 4);
        return (short)((u & 0x80) != 0 ? Bias - t : t - Bias);
    }

    public static byte Encode(short pcm)
    {
        var sign = pcm < 0 ? 0x80 : 0;
        var v = Math.Min(Math.Abs((int)pcm), 32635) + Bias;
        var exponent = 7;
        for (var mask = 0x4000; (v & mask) == 0 && exponent > 0; mask >>= 1) exponent--;
        var mantissa = (v >> (exponent + 3)) & 0x0F;
        return (byte)~(sign | (exponent << 4) | mantissa);
    }
}

/// <summary>PCMU (ペイロード型 0)</summary>
public sealed class UlawCodec : IAudioCodec
{
    public static readonly CodecInfo Codec = new("PCMU", AudioFrame.SampleRate, 1, 0, null);

    public CodecInfo Info => Codec;

    public int Encode(ReadOnlySpan<short> frame, Span<byte> payload)
    {
        for (var i = 0; i < frame.Length; i++) payload[i] = Ulaw.Encode(frame[i]);
        return frame.Length;
    }

    public int Decode(ReadOnlySpan<byte> payload, Span<short> pcm)
    {
        if (payload.Length > pcm.Length) throw new InvalidDataException("μ-law: パケットが長すぎる");
        for (var i = 0; i < payload.Length; i++) pcm[i] = Ulaw.Decode(payload[i]);
        return payload.Length;
    }

    public void Conceal(ReadOnlySpan<byte> next, Span<short> frame) => frame[..AudioFrame.Samples].Clear();

    public void Dispose()
    {
    }
}
