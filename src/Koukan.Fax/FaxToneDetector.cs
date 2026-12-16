using System.Runtime.InteropServices;
using Koukan.Codecs;

namespace Koukan.Fax;

/// <summary>spandsp の modem_connect_tones_rx で CNG を聞く。modem_connect_tones_rx_get は読むと消えるので、true は聞き分けた枚でだけ返る</summary>
sealed unsafe partial class FaxToneDetector : IFaxToneDetector
{
    const int FaxCng = 1;

    readonly Lock gate = new();
    readonly nint state;
    bool disposed;

    public FaxToneDetector()
    {
        state = Native.Init(0, FaxCng, 0, 0);
        if (state == 0) throw new InvalidOperationException("spandsp: CNG の聞き分けを作れない");
    }

    public bool Process(ReadOnlySpan<short> frame)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            fixed (short* amp = frame)
                Native.Rx(state, amp, frame.Length);
            return Native.Get(state) == FaxCng;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            Native.Free(state);
        }
    }

    /// <summary>spandsp/modem_connect_tones.h のうち使うものだけ。知らせの callback は使わない (NULL)</summary>
    static partial class Native
    {
        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "modem_connect_tones_rx_init")]
        public static partial nint Init(nint s, int toneType, nint callback, nint userData);

        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "modem_connect_tones_rx")]
        public static partial int Rx(nint s, short* amp, int len);

        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "modem_connect_tones_rx_get")]
        public static partial int Get(nint s);

        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "modem_connect_tones_rx_free")]
        public static partial int Free(nint s);
    }
}
