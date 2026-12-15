namespace Koukan.Codecs;

/// <summary>
/// Dockerfile の native の段でソースから組み、実行イメージの multiarch の場所に置く共有ライブラリの名前。
/// LibraryImport にこの名前を渡すと dlopen が見つける。代わりの実装に切り替える道は持たない (無ければ DllNotFoundException)
/// </summary>
public static class NativeLibraries
{
    /// <summary>libopus 1.6.1 (BSD-3)</summary>
    public const string Opus = "libopus.so.0";

    /// <summary>spandsp 3.1.2 (LGPL-2.1。G.722 と FAX)。Koukan.Fax もこの名前で呼ぶ</summary>
    public const string SpanDsp = "libspandsp.so.4";
}
