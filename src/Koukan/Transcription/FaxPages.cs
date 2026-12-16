using System.Runtime.InteropServices;

namespace Koukan.Transcription;

/// <summary>
/// 受けた FAX の TIFF (CCITT G3/G4) を libtiff で 1 ページずつ灰色の絵にする。
/// normal (縦 98 dpi) は縦に 2 倍にして、fine (196 dpi) と同じ縦横の比にする
/// </summary>
internal static unsafe partial class FaxPages
{
    const string Lib = "libtiff.so.6";
    const uint ImageWidth = 256;
    const uint ImageLength = 257;
    const uint YResolution = 283;
    const uint ResolutionUnit = 296;
    const int OrientationTopLeft = 1;

    [LibraryImport(Lib, EntryPoint = "TIFFOpen", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Open(string path, string mode);

    [LibraryImport(Lib, EntryPoint = "TIFFClose")]
    private static partial void Close(nint tif);

    [LibraryImport(Lib, EntryPoint = "TIFFReadDirectory")]
    private static partial int ReadDirectory(nint tif);

    /// <summary>TIFFGetField は可変長の引数。値は指す先に書く (x64 と aarch64 の Linux では普通の引数と同じ渡し方)</summary>
    [LibraryImport(Lib, EntryPoint = "TIFFGetField")]
    private static partial int GetField(nint tif, uint tag, void* value);

    [LibraryImport(Lib, EntryPoint = "TIFFReadRGBAImageOriented")]
    private static partial int ReadRgbaImageOriented(nint tif, uint width, uint height, uint* raster, int orientation, int stopOnError);

    /// <summary>ページを順に読む。読めなければ <see cref="InvalidDataException"/></summary>
    public static IEnumerable<GrayImage> Read(string path)
    {
        var tif = Open(path, "r");
        if (tif == 0) throw new InvalidDataException("TIFF を開けません");
        try
        {
            do yield return Page(tif);
            while (ReadDirectory(tif) == 1);
        }
        finally
        {
            Close(tif);
        }
    }

    static GrayImage Page(nint tif)
    {
        uint width = 0, height = 0;
        if (GetField(tif, ImageWidth, &width) != 1 || GetField(tif, ImageLength, &height) != 1 || width is 0 or > 10_000 || height is 0 or > 20_000)
            throw new InvalidDataException("TIFF の大きさがおかしいです");
        var raster = new uint[width * height];
        fixed (uint* r = raster)
            if (ReadRgbaImageOriented(tif, width, height, r, OrientationTopLeft, 0) != 1) throw new InvalidDataException("TIFF のページを読めません");
        var gray = new byte[raster.Length];
        // ABGR の R (白黒なので 3 色とも同じ)
        for (var i = 0; i < raster.Length; i++) gray[i] = (byte)raster[i];
        var page = new GrayImage((int)width, (int)height, gray);
        return Normal(tif) ? DoubleRows(page) : page;
    }

    /// <summary>縦の解像度が 150 dpi 未満 (normal)</summary>
    static bool Normal(nint tif)
    {
        float y = 0;
        ushort unit = 2;
        if (GetField(tif, YResolution, &y) != 1 || y <= 0) return false;
        GetField(tif, ResolutionUnit, &unit);
        return (unit == 3 ? y * 2.54f : y) < 150;
    }

    public static GrayImage DoubleRows(GrayImage page)
    {
        var p = new byte[page.Pixels.Length * 2];
        for (var y = 0; y < page.Height; y++)
        {
            var row = page.Pixels.AsSpan(y * page.Width, page.Width);
            row.CopyTo(p.AsSpan(2 * y * page.Width));
            row.CopyTo(p.AsSpan((2 * y + 1) * page.Width));
        }
        return new GrayImage(page.Width, page.Height * 2, p);
    }
}
