using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using Koukan.Fax;

namespace Koukan.Tests;

[TestClass]
public sealed partial class FaxPdfTests
{
    /// <summary>テストの TIFF を組む (little endian)。ページごとに (タグ, 値) とストリップのデータ</summary>
    static byte[] Tiff(params (Dictionary<ushort, uint[]> Tags, byte[] Data)[] pages)
    {
        var b = new List<byte> { (byte)'I', (byte)'I', 42, 0, 0, 0, 0, 0 };
        void U16(ushort v) => b.AddRange(BitConverter.GetBytes(v));
        void U32(uint v) => b.AddRange(BitConverter.GetBytes(v));
        var link = 4;
        foreach (var (tags, data) in pages)
        {
            var strip = (uint)b.Count;
            b.AddRange(data);
            if (b.Count % 2 == 1) b.Add(0);
            var all = new SortedDictionary<ushort, uint[]>(tags) { [273] = [strip], [279] = [(uint)data.Length] };
            // RATIONAL は IFD の後ろに置く
            var ifd = b.Count;
            BinaryPrimitives.WriteUInt32LittleEndian(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(b)[link..], (uint)ifd);
            var extra = ifd + 2 + all.Count * 12 + 4;
            var rationals = new List<uint>();
            U16((ushort)all.Count);
            foreach (var (tag, v) in all)
            {
                U16(tag);
                if (tag is 282 or 283)
                {
                    U16(5);
                    U32(1);
                    U32((uint)(extra + rationals.Count * 4));
                    rationals.AddRange(v);
                    continue;
                }
                U16(4);
                U32(1);
                U32(v[0]);
            }
            link = b.Count;
            U32(0);
            foreach (var r in rationals) U32(r);
        }
        return [.. b];
    }

    static byte Reverse(byte v)
    {
        byte r = 0;
        for (var i = 0; i < 8; i++) r |= (byte)(((v >> i) & 1) << (7 - i));
        return r;
    }

    // 幅 16 の 2 行 (G3 の 1 次元): 白 16 / 白 4・黒 8・白 4 → 101010 1011 000101 1011 (行の後ろを 0 で埋める)
    static readonly byte[] G3 = [0xAA, 0xC5, 0xB0];

    static Dictionary<ushort, uint[]> Tags(uint compression, uint photometric, uint fillOrder) => new()
    {
        [256] = [16],
        [257] = [2],
        [259] = [compression],
        [262] = [photometric],
        [266] = [fillOrder],
        [278] = [2],
        [282] = [204, 1],
        [283] = [98, 1],
    };

    [TestMethod]
    public void TIFFの1ページを1ページにし符号は描き直さない()
    {
        // FillOrder 2 (段階 3 の Asterisk の FAX が書いていた並び) は、バイトの中のビットの順を戻して入れる
        var tiff = Tiff(
            (Tags(3, 0, 2), G3.Select(Reverse).ToArray()),
            (Tags(4, 1, 1), [0x12, 0x34]));
        var pdf = FaxPdf.Convert(tiff);
        var text = Encoding.Latin1.GetString(pdf);

        Assert.StartsWith("%PDF-1.4\n", text);
        Assert.EndsWith("%%EOF\n", text);
        Assert.HasCount(2, PageRegex().Matches(text));
        Assert.Contains("/Count 2", text);
        // 204×98 dpi の点は縦長。16 点 → 5.647 pt、2 行 → 1.469 pt
        Assert.Contains("/MediaBox [0 0 5.647 1.469]", text);
        Assert.Contains("/DecodeParms << /K 0 /Columns 16 /Rows 2 /BlackIs1 false /EncodedByteAlign false >> /Length 3 >>\nstream\n" + Encoding.Latin1.GetString(G3) + "\nendstream", text);
        // G4 と BlackIsZero
        Assert.Contains("/DecodeParms << /K -1 /Columns 16 /Rows 2 /BlackIs1 true /EncodedByteAlign false >> /Length 2 >>\nstream\n\u00124\nendstream", text);

        // xref の場所は、どれもその番号の obj を指す
        var xref = int.Parse(StartXref().Match(text).Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        var entries = XrefEntry().Matches(text[xref..]);
        Assert.IsGreaterThan(5, entries.Count);
        for (var i = 0; i < entries.Count; i++)
            Assert.StartsWith($"{i + 1} 0 obj", text[int.Parse(entries[i].Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)..]);
    }

    /// <summary>ほかのテストで使う、1 ページの小さな TIFF</summary>
    internal static byte[] SmallTiff() => Tiff((Tags(3, 0, 1), G3));

    [TestMethod]
    public void 読めないTIFFは断る()
    {
        Assert.ThrowsExactly<InvalidDataException>(() => FaxPdf.Convert("GIF89a.."u8));
        Assert.ThrowsExactly<InvalidDataException>(() => FaxPdf.Convert(Tiff((Tags(1, 0, 1), [0]))));
        var tiff = Tiff((Tags(3, 0, 1), G3));
        Assert.ThrowsExactly<InvalidDataException>(() => FaxPdf.Convert(tiff.AsSpan(0, tiff.Length - 30)));
        // IFD が自分を指す
        var loop = Tiff((Tags(3, 0, 1), G3));
        var ifd = (int)BinaryPrimitives.ReadUInt32LittleEndian(loop.AsSpan(4));
        var count = BinaryPrimitives.ReadUInt16LittleEndian(loop.AsSpan(ifd));
        BinaryPrimitives.WriteUInt32LittleEndian(loop.AsSpan(ifd + 2 + count * 12), (uint)ifd);
        Assert.ThrowsExactly<InvalidDataException>(() => FaxPdf.Convert(loop));
        // RowsPerStrip 0・ストリップ無し
        var zero = Tags(3, 0, 1);
        zero[278] = [0];
        Assert.ThrowsExactly<InvalidDataException>(() => FaxPdf.Convert(Tiff((zero, G3))));
    }

    [GeneratedRegex("/Type /Page /")]
    private static partial Regex PageRegex();

    [GeneratedRegex(@"startxref\n(\d+)\n")]
    private static partial Regex StartXref();

    [GeneratedRegex(@"(\d{10}) 00000 n \n")]
    private static partial Regex XrefEntry();
}
