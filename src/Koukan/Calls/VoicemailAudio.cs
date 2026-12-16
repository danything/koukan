using System.Buffers.Binary;
using Koukan.Codecs;

namespace Koukan.Calls;

/// <summary>留守電の「ピー」と WAV の頭 (μ-law の行き来は Koukan.Codecs の <see cref="Ulaw"/>)</summary>
public static class VoicemailAudio
{
    /// <summary>録音の前の「ピー」(1 kHz・0.5 秒、μ-law)</summary>
    public static byte[] Beep()
    {
        var beep = new byte[AudioFrame.SampleRate / 2];
        for (var i = 0; i < beep.Length; i++) beep[i] = Ulaw.Encode((short)(8000 * Math.Sin(2 * Math.PI * 1000 * i / AudioFrame.SampleRate)));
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
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(24), AudioFrame.SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(28), AudioFrame.SampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(h.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(h.AsSpan(34), 16);
        "data"u8.CopyTo(h.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(40), dataBytes);
        return h;
    }
}
