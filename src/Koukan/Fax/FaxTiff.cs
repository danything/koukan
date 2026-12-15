using System.Buffers.Binary;

namespace Koukan.Fax;

/// <summary>白黒 1 ページ。1 行は (Width + 7) / 8 バイトで、ビットは上の桁から左。1 が黒</summary>
public sealed record FaxPage(int Width, int Height, byte[] Bits)
{
    public int Stride => (Width + 7) / 8;
}

/// <summary>
/// 送る FAX の TIFF。圧縮しない 1 ビットの TIFF を書く (符号は spandsp が相手と決めた方式で付け直す)。
/// 解像度は FAX の fine (204×196 dpi)。白は 0 (WhiteIsZero) で、FAX の TIFF の普通の形
/// </summary>
public static class FaxTiff
{
    public const int Width = 1728;
    public const int XDpi = 204;
    public const int YDpi = 196;

    /// <summary>灰色 (1 点 1 バイト、0 が黒) をしきい値で白黒にする。にじませない</summary>
    public static FaxPage Threshold(ReadOnlySpan<byte> gray, int width, int height, int stride, byte threshold = 128)
    {
        var page = new FaxPage(width, height, new byte[(width + 7) / 8 * height]);
        for (var y = 0; y < height; y++)
        {
            var row = gray.Slice(y * stride, width);
            var bits = page.Bits.AsSpan(y * page.Stride, page.Stride);
            for (var x = 0; x < width; x++)
                if (row[x] < threshold) bits[x >> 3] |= (byte)(0x80 >> (x & 7));
        }
        return page;
    }

    /// <summary>ページを順に 1 つの TIFF にする (リトルエンディアン、1 ページ 1 IFD・1 ストリップ)</summary>
    public static void Write(Stream output, IReadOnlyList<FaxPage> pages)
    {
        if (pages.Count == 0) throw new ArgumentException("ページがありません", nameof(pages));
        const int Entries = 12;
        const int IfdSize = 2 + Entries * 12 + 4;
        // 頭 8 バイト、その後はページごとに IFD・解像度 (RATIONAL 2 つ)・絵
        var offset = 8L;
        var ifds = new long[pages.Count];
        for (var i = 0; i < pages.Count; i++)
        {
            ifds[i] = offset;
            offset += IfdSize + 16 + pages[i].Bits.Length;
            // IFD は偶数の位置に置く
            if (offset % 2 == 1) offset++;
        }
        if (offset > uint.MaxValue) throw new ArgumentException("TIFF が大きすぎます", nameof(pages));

        Span<byte> head = stackalloc byte[8];
        "II"u8.CopyTo(head);
        BinaryPrimitives.WriteUInt16LittleEndian(head[2..], 42);
        BinaryPrimitives.WriteUInt32LittleEndian(head[4..], (uint)ifds[0]);
        output.Write(head);

        for (var i = 0; i < pages.Count; i++)
        {
            var p = pages[i];
            var at = (uint)ifds[i];
            var xres = at + IfdSize;
            var data = xres + 16;
            var ifd = new byte[IfdSize + 16];
            BinaryPrimitives.WriteUInt16LittleEndian(ifd, Entries);
            var n = 0;
            void Tag(ushort tag, ushort type, uint value)
            {
                var e = ifd.AsSpan(2 + n++ * 12, 12);
                BinaryPrimitives.WriteUInt16LittleEndian(e, tag);
                BinaryPrimitives.WriteUInt16LittleEndian(e[2..], type);
                BinaryPrimitives.WriteUInt32LittleEndian(e[4..], 1);
                if (type == 3) BinaryPrimitives.WriteUInt16LittleEndian(e[8..], (ushort)value);
                else BinaryPrimitives.WriteUInt32LittleEndian(e[8..], value);
            }
            // タグは番号の小さい順 (TIFF の決まり)。SHORT は 3、LONG は 4、RATIONAL は 5
            Tag(254, 4, 2); // NewSubfileType: 複数ページの 1 枚
            Tag(256, 4, (uint)p.Width);
            Tag(257, 4, (uint)p.Height);
            Tag(258, 3, 1); // BitsPerSample
            Tag(259, 3, 1); // Compression: なし
            Tag(262, 3, 0); // PhotometricInterpretation: WhiteIsZero
            Tag(273, 4, data); // StripOffsets
            Tag(278, 4, (uint)p.Height); // RowsPerStrip
            Tag(279, 4, (uint)p.Bits.Length); // StripByteCounts
            Tag(282, 5, xres);
            Tag(283, 5, xres + 8);
            Tag(296, 3, 2); // ResolutionUnit: inch
            var next = i + 1 < pages.Count ? (uint)ifds[i + 1] : 0;
            BinaryPrimitives.WriteUInt32LittleEndian(ifd.AsSpan(2 + Entries * 12), next);
            var r = ifd.AsSpan(IfdSize);
            BinaryPrimitives.WriteUInt32LittleEndian(r, XDpi);
            BinaryPrimitives.WriteUInt32LittleEndian(r[4..], 1);
            BinaryPrimitives.WriteUInt32LittleEndian(r[8..], YDpi);
            BinaryPrimitives.WriteUInt32LittleEndian(r[12..], 1);
            output.Write(ifd);
            output.Write(p.Bits);
            if ((IfdSize + 16 + p.Bits.Length) % 2 == 1) output.WriteByte(0);
        }
    }
}
