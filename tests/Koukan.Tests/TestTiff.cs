using System.Buffers.Binary;

namespace Koukan.Tests;

/// <summary>FAX で送る TIFF (Koukan.Fax.Tests と同じ形)</summary>
static class TestTiff
{
    /// <summary>
    /// 送る TIFF の形 (圧縮しない 1 ビット、幅 1728、204×196 dpi、WhiteIsZero) の縞模様。
    /// 1 ページ 1 IFD (タグ 11 個と解像度 16 バイト)・1 ストリップ
    /// </summary>
    public static void Write(string path, int pages)
    {
        const int Width = 1728;
        const int Height = 200;
        const int Stride = Width / 8;
        const int Entries = 11;
        const int IfdSize = 2 + Entries * 12 + 4 + 16;
        const int PageSize = IfdSize + Stride * Height;
        var file = new byte[8 + PageSize * pages];
        "II"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), 8);
        for (var p = 0; p < pages; p++)
        {
            var at = 8 + PageSize * p;
            var ifd = file.AsSpan(at, PageSize);
            var res = (uint)(at + IfdSize - 16);
            var data = (uint)(at + IfdSize);
            BinaryPrimitives.WriteUInt16LittleEndian(ifd, Entries);
            var n = 0;
            static void Entry(Span<byte> ifd, int n, ushort tag, ushort type, uint value)
            {
                var e = ifd.Slice(2 + n * 12, 12);
                BinaryPrimitives.WriteUInt16LittleEndian(e, tag);
                BinaryPrimitives.WriteUInt16LittleEndian(e[2..], type);
                BinaryPrimitives.WriteUInt32LittleEndian(e[4..], 1);
                if (type == 3) BinaryPrimitives.WriteUInt16LittleEndian(e[8..], (ushort)value);
                else BinaryPrimitives.WriteUInt32LittleEndian(e[8..], value);
            }
            Entry(ifd, n++, 256, 4, Width);
            Entry(ifd, n++, 257, 4, Height);
            Entry(ifd, n++, 258, 3, 1); // BitsPerSample
            Entry(ifd, n++, 259, 3, 1); // Compression: なし
            Entry(ifd, n++, 262, 3, 0); // WhiteIsZero
            Entry(ifd, n++, 273, 4, data);
            Entry(ifd, n++, 278, 4, Height);
            Entry(ifd, n++, 279, 4, Stride * Height);
            Entry(ifd, n++, 282, 5, res);
            Entry(ifd, n++, 283, 5, res + 8);
            Entry(ifd, n++, 296, 3, 2); // inch
            var next = p + 1 < pages ? (uint)(at + PageSize) : 0;
            BinaryPrimitives.WriteUInt32LittleEndian(ifd[(2 + Entries * 12)..], next);
            var r = ifd.Slice(IfdSize - 16, 16);
            BinaryPrimitives.WriteUInt32LittleEndian(r, 204);
            BinaryPrimitives.WriteUInt32LittleEndian(r[4..], 1);
            BinaryPrimitives.WriteUInt32LittleEndian(r[8..], 196);
            BinaryPrimitives.WriteUInt32LittleEndian(r[12..], 1);
            // 8 行ごとに黒と白の縞。ページごとにずらす
            for (var y = 0; y < Height; y++)
                if ((y / 8 + p) % 2 == 0) ifd.Slice(IfdSize + y * Stride, Stride).Fill(0xFF);
        }
        File.WriteAllBytes(path, file);
    }

    /// <summary>IFD の鎖をたどってページを数える (spandsp はリトルエンディアンで書く)</summary>
    public static int CountPages(string path)
    {
        var file = File.ReadAllBytes(path);
        Assert.AreEqual("II", System.Text.Encoding.ASCII.GetString(file, 0, 2));
        var count = 0;
        for (var at = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(4)); at != 0; count++)
        {
            var entries = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan((int)at));
            at = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan((int)at + 2 + entries * 12));
        }
        return count;
    }
}
