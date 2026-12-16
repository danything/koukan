using System.Runtime.InteropServices;

namespace Koukan.Codecs;

/// <summary>
/// Opus (libopus)。8 kHz・mono・20 ms で入れて出す (G.711 との間で標本化を変えない)。
/// 欠けに備えて FEC を入れて送り、欠けは次のパケットの FEC か PLC で埋める
/// </summary>
public sealed unsafe partial class OpusCodec : IAudioCodec
{
    /// <summary>ペイロード型は SDP で決める。8 kHz より上は要らないことを相手に伝える (RFC 7587)</summary>
    public static readonly CodecInfo Codec = new("opus", 48000, 2, null, "maxplaybackrate=8000;sprop-maxcapturerate=8000;useinbandfec=1");

    /// <summary>送る側が FEC に回す量の目安 (相手の欠けの割合、%)</summary>
    const int ExpectedLossPercent = 10;

    readonly nint encoder;
    readonly nint decoder;
    bool disposed;

    public OpusCodec()
    {
        encoder = Native.EncoderCreate(AudioFrame.SampleRate, 1, Native.ApplicationVoip, out var error);
        Check(error);
        try
        {
            Check(Native.EncoderCtl(encoder, Native.SetInbandFecRequest, 1));
            Check(Native.EncoderCtl(encoder, Native.SetPacketLossPercRequest, ExpectedLossPercent));
            decoder = Native.DecoderCreate(AudioFrame.SampleRate, 1, out error);
            Check(error);
        }
        catch
        {
            Native.EncoderDestroy(encoder);
            throw;
        }
    }

    public CodecInfo Info => Codec;

    /// <summary>libopus の版 (「libopus 1.6.1」など)</summary>
    public static string Version => Marshal.PtrToStringUTF8(Native.GetVersionString()) ?? "";

    public int Encode(ReadOnlySpan<short> frame, Span<byte> payload)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        fixed (short* pcm = frame)
        fixed (byte* data = payload)
            return Check(Native.Encode(encoder, pcm, frame.Length, data, payload.Length));
    }

    public int Decode(ReadOnlySpan<byte> payload, Span<short> pcm)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (payload.IsEmpty) throw new InvalidDataException("libopus: 空のパケット");
        fixed (byte* data = payload)
        fixed (short* output = pcm)
        {
            var samples = Native.Decode(decoder, data, payload.Length, output, pcm.Length, 0);
            return samples >= 0 ? samples : throw new InvalidDataException($"libopus: {Marshal.PtrToStringUTF8(Native.StrError(samples))}");
        }
    }

    public void Conceal(ReadOnlySpan<byte> next, Span<short> frame)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(frame.Length, AudioFrame.Samples);
        // FEC は次のパケットから、欠けた長さ (frame_size) の分だけを戻す。次が無いか読めなければ PLC (data を NULL にする)
        fixed (byte* data = next)
        fixed (short* output = frame)
            if (next.IsEmpty || Native.Decode(decoder, data, next.Length, output, AudioFrame.Samples, 1) < 0)
                Check(Native.Decode(decoder, null, 0, output, AudioFrame.Samples, 0));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Native.EncoderDestroy(encoder);
        Native.DecoderDestroy(decoder);
    }

    static int Check(int result) =>
        result >= 0 ? result : throw new InvalidOperationException($"libopus: {Marshal.PtrToStringUTF8(Native.StrError(result))}");

    /// <summary>opus.h のうち使うものだけ</summary>
    static partial class Native
    {
        public const int ApplicationVoip = 2048;
        public const int SetInbandFecRequest = 4012;
        public const int SetPacketLossPercRequest = 4014;

        [LibraryImport(NativeLibraries.Opus, EntryPoint = "opus_encoder_create")]
        public static partial nint EncoderCreate(int fs, int channels, int application, out int error);

        /// <summary>opus_encoder_ctl は可変長の引数だが、Linux (x64・arm64) では int を 1 つ足す呼び方でそのまま渡る</summary>
        [LibraryImport(NativeLibraries.Opus, EntryPoint = "opus_encoder_ctl")]
        public static partial int EncoderCtl(nint st, int request, int value);

        [LibraryImport(NativeLibraries.Opus, EntryPoint = "opus_encode")]
        public static partial int Encode(nint st, short* pcm, int frameSize, byte* data, int maxDataBytes);

        [LibraryImport(NativeLibraries.Opus, EntryPoint = "opus_encoder_destroy")]
        public static partial void EncoderDestroy(nint st);

        [LibraryImport(NativeLibraries.Opus, EntryPoint = "opus_decoder_create")]
        public static partial nint DecoderCreate(int fs, int channels, out int error);

        [LibraryImport(NativeLibraries.Opus, EntryPoint = "opus_decode")]
        public static partial int Decode(nint st, byte* data, int len, short* pcm, int frameSize, int decodeFec);

        [LibraryImport(NativeLibraries.Opus, EntryPoint = "opus_decoder_destroy")]
        public static partial void DecoderDestroy(nint st);

        [LibraryImport(NativeLibraries.Opus, EntryPoint = "opus_get_version_string")]
        public static partial nint GetVersionString();

        [LibraryImport(NativeLibraries.Opus, EntryPoint = "opus_strerror")]
        public static partial nint StrError(int error);
    }
}
