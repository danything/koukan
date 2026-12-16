using System.Runtime.InteropServices;
using Koukan.Codecs;

namespace Koukan.Fax;

/// <summary>spandsp の T.30 (FAX の手順)。spandsp は Koukan.Codecs と同じものを読む (<see cref="NativeLibraries.SpanDsp"/>)</summary>
public static partial class T30
{
    /// <summary>完了コード (<c>T30_ERR_*</c>) の説明</summary>
    public static string Describe(int code) => Marshal.PtrToStringUTF8(CompletionCodeToStr(code)) ?? code.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>返すのは spandsp の中の固定の文字列 (解放しない)</summary>
    [LibraryImport(NativeLibraries.SpanDsp, EntryPoint = "t30_completion_code_to_str")]
    private static partial nint CompletionCodeToStr(int result);
}
