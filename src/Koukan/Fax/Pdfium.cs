using System.Runtime.InteropServices;

namespace Koukan.Fax;

/// <summary>
/// PDFium (bblanchon/pdfium-binaries の libpdfium.so) の関数のうち、PDF を絵にするのに使うものだけ (fpdfview.h)。
/// PDFium は 1 つのスレッドからだけ呼ぶ。koukan は自分を別のプロセスで起こして使う (<see cref="FaxRenderer"/>)
/// </summary>
internal static partial class Pdfium
{
    const string Lib = "pdfium";

    public const int Annot = 0x01;
    public const int Printing = 0x800;

    [LibraryImport(Lib, EntryPoint = "FPDF_InitLibrary")]
    public static partial void InitLibrary();

    [LibraryImport(Lib, EntryPoint = "FPDF_DestroyLibrary")]
    public static partial void DestroyLibrary();

    [LibraryImport(Lib, EntryPoint = "FPDF_LoadDocument", StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint LoadDocument(string path, string? password);

    [LibraryImport(Lib, EntryPoint = "FPDF_GetLastError")]
    public static partial CULong GetLastError();

    [LibraryImport(Lib, EntryPoint = "FPDF_GetPageCount")]
    public static partial int GetPageCount(nint document);

    [LibraryImport(Lib, EntryPoint = "FPDF_LoadPage")]
    public static partial nint LoadPage(nint document, int index);

    [LibraryImport(Lib, EntryPoint = "FPDF_GetPageWidthF")]
    public static partial float GetPageWidth(nint page);

    [LibraryImport(Lib, EntryPoint = "FPDF_GetPageHeightF")]
    public static partial float GetPageHeight(nint page);

    [LibraryImport(Lib, EntryPoint = "FPDF_RenderPageBitmap")]
    public static partial void RenderPageBitmap(nint bitmap, nint page, int x, int y, int width, int height, int rotate, int flags);

    [LibraryImport(Lib, EntryPoint = "FPDF_ClosePage")]
    public static partial void ClosePage(nint page);

    [LibraryImport(Lib, EntryPoint = "FPDF_CloseDocument")]
    public static partial void CloseDocument(nint document);

    /// <summary>alpha が 0 なら BGRx (1 点 4 バイト)</summary>
    [LibraryImport(Lib, EntryPoint = "FPDFBitmap_Create")]
    public static partial nint BitmapCreate(int width, int height, int alpha);

    [LibraryImport(Lib, EntryPoint = "FPDFBitmap_FillRect")]
    public static partial int BitmapFillRect(nint bitmap, int left, int top, int width, int height, CULong color);

    [LibraryImport(Lib, EntryPoint = "FPDFBitmap_GetBuffer")]
    public static partial nint BitmapGetBuffer(nint bitmap);

    [LibraryImport(Lib, EntryPoint = "FPDFBitmap_GetStride")]
    public static partial int BitmapGetStride(nint bitmap);

    [LibraryImport(Lib, EntryPoint = "FPDFBitmap_Destroy")]
    public static partial void BitmapDestroy(nint bitmap);
}
