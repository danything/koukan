using System.Buffers.Binary;
using System.Text;
using Koukan.Fax;

namespace Koukan.Tests;

/// <summary>送る FAX のファイル: JPEG を PDF に包む・白黒にする・TIFF を書く</summary>
[TestClass]
public sealed class FaxSendFileTests
{
    /// <summary>SOF を持つ JPEG の頭 (APP0・SOF・SOS)。絵のデータは偽物でよい (包むだけで読まない)</summary>
    internal static byte[] Jpeg(byte sof, int width, int height, int components)
    {
        var b = new List<byte> { 0xFF, 0xD8 };
        b.AddRange([0xFF, 0xE0, 0x00, 0x10, .. "JFIF\0"u8, 1, 1, 0, 0, 1, 0, 1, 0, 0]);
        // 埋めの 0xFF を 1 つ挟む
        b.Add(0xFF);
        var len = 8 + components * 3;
        b.AddRange([0xFF, sof, (byte)(len >> 8), (byte)len, 8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, (byte)components]);
        for (var i = 0; i < components; i++) b.AddRange([(byte)(i + 1), 0x11, 0]);
        b.AddRange([0xFF, 0xDA, 0x00, 0x08, 1, 1, 0, 0, 0x3F, 0, 0x12, 0x34, 0xFF, 0xD9]);
        return [.. b];
    }

    [TestMethod]
    [DataRow((byte)0xC0, 3, "/DeviceRGB")]
    [DataRow((byte)0xC2, 1, "/DeviceGray")]
    public void JPEGは描き直さずにDCTDecodeで包む(byte sof, int components, string space)
    {
        var jpeg = Jpeg(sof, 1200, 1600, components);
        Assert.AreEqual((1200, 1600, components), JpegPdf.Size(jpeg));

        var pdf = JpegPdf.Wrap(jpeg);
        var text = Encoding.Latin1.GetString(pdf);
        Assert.StartsWith("%PDF-1.4", text);
        Assert.Contains($"/Width 1200 /Height 1600 /ColorSpace {space} /BitsPerComponent 8", text);
        Assert.Contains($"/Filter /DCTDecode /Length {jpeg.Length} >>\nstream\n", text);
        // JPEG のバイトがそのまま入っている
        Assert.IsGreaterThanOrEqualTo(0, pdf.AsSpan().IndexOf(jpeg));
        // 幅 595 pt、縦は絵の比のまま
        Assert.Contains("/MediaBox [0 0 595 793.333]", text);

        // xref の位置が、それぞれの obj の頭を指している
        var xref = int.Parse(text[(text.LastIndexOf("startxref\n", StringComparison.Ordinal) + 10)..].Split('\n')[0], System.Globalization.CultureInfo.InvariantCulture);
        var rows = text[xref..].Split('\n').Skip(3).Take(5).ToList();
        for (var i = 0; i < rows.Count; i++)
            Assert.StartsWith($"{i + 1} 0 obj", text[int.Parse(rows[i][..10], System.Globalization.CultureInfo.InvariantCulture)..]);
    }

    [TestMethod]
    public void JPEGでないものとSOFの無いものは断る()
    {
        Assert.ThrowsExactly<InvalidDataException>(() => JpegPdf.Wrap("%PDF-1.4"u8.ToArray()));
        Assert.IsFalse(JpegPdf.IsJpeg("%PDF-1.4"u8));
        // SOF の前に SOS が来る
        Assert.ThrowsExactly<InvalidDataException>(() => JpegPdf.Size([0xFF, 0xD8, 0xFF, 0xDA, 0x00, 0x02, 0xFF, 0xD9]));
        // マーカーの長さが外へ出る
        Assert.ThrowsExactly<InvalidDataException>(() => JpegPdf.Size([0xFF, 0xD8, 0xFF, 0xE0, 0x10, 0x00]));
        Assert.ThrowsExactly<InvalidDataException>(() => JpegPdf.Size(Jpeg(0xC0, 0, 10, 3)));
        // CMYK
        Assert.ThrowsExactly<InvalidDataException>(() => JpegPdf.Size(Jpeg(0xC0, 10, 10, 4)));
    }

    [TestMethod]
    public void しきい値より暗い点だけ黒にする()
    {
        // 幅 10・高さ 2、行の幅 (stride) は 12
        var gray = new byte[24];
        Array.Fill(gray, (byte)255);
        gray[0] = 0;
        gray[9] = 127;
        gray[8] = 128;
        gray[12 + 1] = 10;
        var page = FaxTiff.Threshold(gray, 10, 2, 12);
        Assert.AreEqual(2, page.Stride);
        Assert.AreSequenceEqual(new byte[] { 0b1000_0000, 0b0100_0000, 0b0100_0000, 0 }, page.Bits);
    }

    [TestMethod]
    public void TIFFは圧縮しない1ビットで204x196dpi()
    {
        var pages = new[]
        {
            new FaxPage(1728, 3, Enumerable.Range(0, 216 * 3).Select(i => (byte)i).ToArray()),
            // 奇数のバイト数でも次の IFD が偶数の位置に来る
            new FaxPage(9, 1, [0xFF, 0x80]),
            new FaxPage(8, 1, [0x81]),
        };
        using var ms = new MemoryStream();
        FaxTiff.Write(ms, pages);
        var t = ms.ToArray();

        Assert.AreEqual("II", Encoding.ASCII.GetString(t, 0, 2));
        Assert.AreEqual(42, BinaryPrimitives.ReadUInt16LittleEndian(t.AsSpan(2)));
        var ifd = BinaryPrimitives.ReadUInt32LittleEndian(t.AsSpan(4));
        foreach (var expected in pages)
        {
            Assert.AreEqual(0u, ifd % 2);
            var tags = new Dictionary<ushort, uint>();
            int count = BinaryPrimitives.ReadUInt16LittleEndian(t.AsSpan((int)ifd));
            ushort last = 0;
            for (var i = 0; i < count; i++)
            {
                var e = t.AsSpan((int)ifd + 2 + i * 12);
                var tag = BinaryPrimitives.ReadUInt16LittleEndian(e);
                Assert.IsGreaterThan(last, tag);
                last = tag;
                var type = BinaryPrimitives.ReadUInt16LittleEndian(e[2..]);
                tags[tag] = type == 3 ? BinaryPrimitives.ReadUInt16LittleEndian(e[8..]) : BinaryPrimitives.ReadUInt32LittleEndian(e[8..]);
            }
            uint Rational(ushort tag) => BinaryPrimitives.ReadUInt32LittleEndian(t.AsSpan((int)tags[tag])) / BinaryPrimitives.ReadUInt32LittleEndian(t.AsSpan((int)tags[tag] + 4));
            Assert.AreEqual((uint)expected.Width, tags[256]);
            Assert.AreEqual((uint)expected.Height, tags[257]);
            Assert.AreEqual(1u, tags[258]);
            Assert.AreEqual(1u, tags[259]);
            Assert.AreEqual(0u, tags[262]);
            Assert.AreEqual(2u, tags[296]);
            Assert.AreEqual(204u, Rational(282));
            Assert.AreEqual(196u, Rational(283));
            Assert.AreEqual((uint)expected.Bits.Length, tags[279]);
            Assert.AreSequenceEqual(expected.Bits, t.AsSpan((int)tags[273], (int)tags[279]).ToArray());
            ifd = BinaryPrimitives.ReadUInt32LittleEndian(t.AsSpan((int)ifd + 2 + count * 12));
        }
        Assert.AreEqual(0u, ifd);
    }
}
