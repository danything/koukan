using System.Runtime.InteropServices;

namespace Koukan.Codecs;

/// <summary>
/// G.722 (spandsp)。<c>G722_SAMPLE_RATE_8000</c> で 8 kHz の PCM を入れて出す (64 kbit/s、20 ms で 160 バイト)。
/// 欠けは無音で埋める
/// </summary>
public sealed unsafe partial class G722Codec : IAudioCodec
{
    /// <summary>RTP の時計は 8000 と書く決まり (RFC 3551 の 4.5.2。中身は 16 kHz)</summary>
    public static readonly CodecInfo Codec = new("G722", 8000, 1, 9, null);

    const int Bitrate = 64000;
    const int SampleRate8000 = 0x0001;

    readonly nint encoder;
    readonly nint decoder;
    bool disposed;

    public G722Codec()
    {
        encoder = Native.EncodeInit(0, Bitrate, SampleRate8000);
        decoder = Native.DecodeInit(0, Bitrate, SampleRate8000);
        if (encoder == 0 || decoder == 0)
        {
            Dispose();
            throw new InvalidOperationException("spandsp: G.722 を作れない");
        }
    }

    public CodecInfo Info => Codec;

    public int Encode(ReadOnlySpan<short> frame, Span<byte> payload)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(payload.Length, frame.Length);
        fixed (short* amp = frame)
        fixed (byte* data = payload)
            return Native.Encode(encoder, data, amp, frame.Length);
    }

    public int Decode(ReadOnlySpan<byte> payload, Span<short> pcm)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (payload.Length > pcm.Length) throw new InvalidDataException("G.722: パケットが長すぎる");
        fixed (byte* data = payload)
        fixed (short* amp = pcm)
            return Native.Decode(decoder, amp, data, payload.Length);
    }

    public void Conceal(ReadOnlySpan<byte> next, Span<short> frame) => frame[..AudioFrame.Samples].Clear();

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (encoder != 0) Native.EncodeFree(encoder);
        if (decoder != 0) Native.DecodeFree(decoder);
    }

    /// <summary>spandsp/g722.h のうち使うものだけ。状態は spandsp が確保する (最初の引数を NULL にする)</summary>
    static partial class Native
    {
        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "g722_encode_init")]
        public static partial nint EncodeInit(nint s, int rate, int options);

        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "g722_encode")]
        public static partial int Encode(nint s, byte* g722Data, short* amp, int len);

        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "g722_encode_free")]
        public static partial int EncodeFree(nint s);

        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "g722_decode_init")]
        public static partial nint DecodeInit(nint s, int rate, int options);

        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "g722_decode")]
        public static partial int Decode(nint s, short* amp, byte* g722Data, int len);

        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "g722_decode_free")]
        public static partial int DecodeFree(nint s);
    }
}
