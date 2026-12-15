namespace Koukan.Fax;

/// <summary>
/// 音声 (G.711 を PCM に戻したもの) で送り受けする FAX 1 通 (spandsp の T.30。段階 4)。
/// 通話の制御が 20 ms ごとに <see cref="Process"/> を呼び、届いた音を渡して送る音を受け取る
/// </summary>
public interface IFaxSession : IDisposable
{
    /// <summary>届いた 1 枚と送る 1 枚 (どちらも <see cref="Codecs.AudioFrame.Samples"/> 標本)</summary>
    void Process(ReadOnlySpan<short> received, Span<short> transmit);

    /// <summary>T.30 の手順が終わったら結果 (相手が切ったときは、その時点の結果)</summary>
    Task<FaxResult> Completed { get; }
}

/// <param name="TiffPath">受けるなら書く先、送るなら読む TIFF (幅 1728・204×196 dpi。docs/architecture.md の FAX を送る)</param>
/// <param name="Sending">送るなら true</param>
/// <param name="LocalIdent">相手に見せる端末の ID (TSI・CSI)。無ければ null</param>
public sealed record FaxOptions(string TiffPath, bool Sending, string? LocalIdent = null);

/// <param name="Success">全ページを送れた・受けた</param>
/// <param name="Pages">送れた・受けたページの数</param>
/// <param name="Code">T.30 の完了コード (spandsp の <c>T30_ERR_*</c>。0 が成功)</param>
/// <param name="Message">完了コードの説明 (spandsp の t30_completion_code_to_str)</param>
/// <param name="RemoteIdent">相手の端末の ID。無ければ null</param>
public sealed record FaxResult(bool Success, int Pages, int Code, string Message, string? RemoteIdent);

/// <summary>FAX を作る</summary>
public interface IFaxSessionFactory
{
    IFaxSession Create(FaxOptions options);
}

/// <summary>着信の音から FAX の CNG (1100 Hz) を聞き分ける (spandsp の modem_connect_tones。段階 4)</summary>
public interface IFaxToneDetector : IDisposable
{
    /// <summary>1 枚を渡す。CNG を聞き分けたら true</summary>
    bool Process(ReadOnlySpan<short> frame);
}
