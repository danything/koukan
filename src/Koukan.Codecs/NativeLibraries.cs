namespace Koukan.Codecs;

/// <summary>
/// Dockerfile の native の段で組む共有ライブラリのうち、Koukan.Codecs と Koukan.Fax が読むものの名前 (libtiff は Transcription/FaxPages.cs)。
/// LibraryImport にこの名前を渡すと dlopen が見つける。代わりの実装に切り替える道は持たない (無ければ DllNotFoundException)
/// </summary>
public static class NativeLibraries
{
    /// <summary>libopus (BSD-3)</summary>
    public const string Opus = "libopus.so.0";

    /// <summary>spandsp (LGPL-2.1。FAX)。Koukan.Fax がこの名前で呼ぶ</summary>
    public const string SpanDsp = "libspandsp.so.4";
}
