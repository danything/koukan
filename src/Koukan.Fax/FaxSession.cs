using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Koukan.Codecs;

namespace Koukan.Fax;

/// <summary>spandsp で FAX を作る</summary>
public sealed class FaxSessionFactory : IFaxSessionFactory
{
    public IFaxSession Create(FaxOptions options) => new FaxSession(options);

    public IFaxToneDetector CreateToneDetector() => new FaxToneDetector();
}

/// <summary>
/// spandsp の fax_state (音声の上の T.30)。送るときは呼ぶ側、受けるときは出る側になる。
/// 速さは V.17・V.29・V.27ter、ECM は使う。Phase E (手順の終わり) で <see cref="Completed"/> を終える
/// </summary>
sealed unsafe partial class FaxSession : IFaxSession
{
    const int ModemsV27terV29V17 = 0x01 | 0x02 | 0x04;

    readonly Lock gate = new();
    readonly TaskCompletionSource<FaxResult> completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly bool sending;
    readonly nint fax;
    readonly nint t30;
    GCHandle self;
    bool disposed;

    public FaxSession(FaxOptions options)
    {
        sending = options.Sending;
        fax = Native.FaxInit(0, options.Sending);
        if (fax == 0) throw new InvalidOperationException("spandsp: FAX を作れない");
        t30 = Native.FaxGetT30State(fax);
        self = GCHandle.Alloc(this);
        try
        {
            if (options.Sending) Native.T30SetTxFile(t30, options.TiffPath, -1, -1);
            else Native.T30SetRxFile(t30, options.TiffPath, -1);
            if (options.LocalIdent is { } ident && Native.T30SetTxIdent(t30, ident) < 0)
                throw new ArgumentException("端末の ID は 20 文字までの数字・+・空白", nameof(options));
            Native.T30SetEcmCapability(t30, true);
            Native.T30SetSupportedModems(t30, ModemsV27terV29V17);
            Native.T30SetPhaseEHandler(t30, &OnPhaseE, GCHandle.ToIntPtr(self));
        }
        catch
        {
            Native.FaxFree(fax);
            self.Free();
            throw;
        }
    }

    public Task<FaxResult> Completed => completed.Task;

    public void Process(ReadOnlySpan<short> received, Span<short> transmit)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            fixed (short* rx = received)
                Native.FaxRx(fax, rx, received.Length);
            int n;
            fixed (short* tx = transmit)
                n = Native.FaxTx(fax, tx, transmit.Length);
            // 送るものが無い間は 0 を返す
            transmit[n..].Clear();
        }
    }

    /// <summary>手順の途中なら T30_ERR_CALLDROPPED で終える (t30_terminate が Phase E を呼ぶ)</summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            Native.T30Terminate(t30);
            Native.FaxFree(fax);
            self.Free();
        }
    }

    /// <summary>fax_rx・fax_tx・t30_terminate の中から同じスレッドで呼ばれる。例外を spandsp へ投げ返さない</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnPhaseE(nint user, int code)
    {
        try
        {
            var session = (FaxSession)GCHandle.FromIntPtr(user).Target!;
            session.Complete(code);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"FAX の終わりを受けられない: {e}");
        }
    }

    void Complete(int code)
    {
        Native.Stats stats;
        Native.T30GetTransferStatistics(t30, &stats);
        var remote = Marshal.PtrToStringUTF8(Native.T30GetRxIdent(t30));
        completed.TrySetResult(new FaxResult(
            code == 0,
            sending ? stats.PagesTx : stats.PagesRx,
            code,
            string.IsNullOrWhiteSpace(remote) ? null : remote.Trim()));
    }

    /// <summary>spandsp/fax.h・t30.h・t30_api.h のうち使うものだけ。状態は spandsp が確保する (最初の引数を NULL にする)</summary>
    static partial class Native
    {
        /// <summary>t30_stats_t (int が 25 個)。使うのは頭の 4 つだけ</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct Stats
        {
            public int BitRate;
            public int ErrorCorrectingMode;
            public int PagesTx;
            public int PagesRx;
            public fixed int Rest[21];
        }

        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "fax_init")]
        public static partial nint FaxInit(nint s, [MarshalAs(UnmanagedType.U1)] bool callingParty);

        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "fax_free")]
        public static partial int FaxFree(nint s);

        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "fax_rx")]
        public static partial int FaxRx(nint s, short* amp, int len);

        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "fax_tx")]
        public static partial int FaxTx(nint s, short* amp, int maxLen);

        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "fax_get_t30_state")]
        public static partial nint FaxGetT30State(nint s);

        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "t30_set_tx_file", StringMarshalling = StringMarshalling.Utf8)]
        public static partial void T30SetTxFile(nint s, string file, int startPage, int stopPage);

        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "t30_set_rx_file", StringMarshalling = StringMarshalling.Utf8)]
        public static partial void T30SetRxFile(nint s, string file, int stopPage);

        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "t30_set_tx_ident", StringMarshalling = StringMarshalling.Utf8)]
        public static partial int T30SetTxIdent(nint s, string id);

        /// <summary>返すのは t30_state の中の文字列 (解放しない)</summary>
        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "t30_get_rx_ident")]
        public static partial nint T30GetRxIdent(nint s);

        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "t30_set_ecm_capability")]
        public static partial int T30SetEcmCapability(nint s, [MarshalAs(UnmanagedType.U1)] bool enabled);

        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "t30_set_supported_modems")]
        public static partial int T30SetSupportedModems(nint s, int supportedModems);

        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "t30_set_phase_e_handler")]
        public static partial void T30SetPhaseEHandler(nint s, delegate* unmanaged[Cdecl]<nint, int, void> handler, nint userData);

        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "t30_terminate")]
        public static partial void T30Terminate(nint s);

        [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "t30_get_transfer_statistics")]
        public static partial void T30GetTransferStatistics(nint s, Stats* t);
    }
}
