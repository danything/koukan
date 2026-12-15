using System.Buffers.Binary;

namespace Koukan.Calls;

/// <summary>G.711 μ-law と 16 bit の PCM の行き来 (ITU-T G.711)、と WAV の頭</summary>
public static class Ulaw
{
    /// <summary>8 kHz。20 ms は 160 標本 (μ-law で 160 バイト)</summary>
    public const int Rate = 8000;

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

    /// <summary>録音の前の「ピー」(1 kHz・0.5 秒)</summary>
    public static byte[] Beep()
    {
        var beep = new byte[Rate / 2];
        for (var i = 0; i < beep.Length; i++) beep[i] = Encode((short)(8000 * Math.Sin(2 * Math.PI * 1000 * i / Rate)));
        return beep;
    }

    /// <summary>8 kHz・mono・16 bit の WAV の頭 (44 バイト)。<paramref name="dataBytes"/> は音の部分の大きさ</summary>
    public static byte[] WavHeader(int dataBytes)
    {
        var h = new byte[44];
        "RIFF"u8.CopyTo(h);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(4), 36 + dataBytes);
        "WAVEfmt "u8.CopyTo(h.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(h.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(h.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(24), Rate);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(28), Rate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(h.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(h.AsSpan(34), 16);
        "data"u8.CopyTo(h.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(40), dataBytes);
        return h;
    }
}
