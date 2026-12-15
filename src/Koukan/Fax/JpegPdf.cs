using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Koukan.Fax;

/// <summary>
/// JPEG を 1 ページの PDF に包む。絵は描き直さず、JPEG のまま PDF の DCTDecode に入れる。
/// 大きさと色の数は SOF のマーカーから読む。ページは絵の縦横の比のまま、幅を A4 (595 pt) にそろえる
/// </summary>
public static class JpegPdf
{
    public static bool IsJpeg(ReadOnlySpan<byte> data) => data.Length > 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;

    /// <summary>SOF の幅・高さ・色の数。JPEG でないか SOF が無ければ <see cref="InvalidDataException"/></summary>
    public static (int Width, int Height, int Components) Size(ReadOnlySpan<byte> jpeg)
    {
        if (!IsJpeg(jpeg)) throw new InvalidDataException("JPEG ではありません");
        var at = 2;
        while (at + 4 <= jpeg.Length)
        {
            if (jpeg[at] != 0xFF) throw new InvalidDataException("JPEG のマーカーが壊れています");
            var marker = jpeg[at + 1];
            // 埋めの 0xFF は飛ばす
            if (marker == 0xFF)
            {
                at++;
                continue;
            }
            // 長さを持たないマーカー (RSTn・TEM)
            if (marker is >= 0xD0 and <= 0xD7 or 0x01)
            {
                at += 2;
                continue;
            }
            int length = BinaryPrimitives.ReadUInt16BigEndian(jpeg[(at + 2)..]);
            if (length < 2 || at + 2 + length > jpeg.Length) throw new InvalidDataException("JPEG のマーカーが範囲の外です");
            // SOF0〜SOF15 (DHT の C4・JPG の C8・DAC の CC を除く)
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                if (length < 8) throw new InvalidDataException("JPEG の SOF が短すぎます");
                var sof = jpeg.Slice(at + 4, length - 2);
                int height = BinaryPrimitives.ReadUInt16BigEndian(sof[1..]);
                int width = BinaryPrimitives.ReadUInt16BigEndian(sof[3..]);
                int components = sof[5];
                if (width == 0 || height == 0) throw new InvalidDataException("JPEG の大きさが 0 です");
                if (components is not (1 or 3 or 4)) throw new InvalidDataException($"JPEG の色の数が読めません ({components})");
                return (width, height, components);
            }
            // 絵のデータ (SOS) に着く前に SOF があるはず
            if (marker == 0xDA) break;
            at += 2 + length;
        }
        throw new InvalidDataException("JPEG に SOF がありません");
    }

    public static byte[] Wrap(ReadOnlySpan<byte> jpeg)
    {
        var (width, height, components) = Size(jpeg);
        const double PageWidth = 595;
        var pageHeight = PageWidth * height / width;
        var space = components switch { 1 => "/DeviceGray", 3 => "/DeviceRGB", _ => "/DeviceCMYK" };
        // Adobe の CMYK の JPEG は値が反転している (Photoshop などが書く形)
        var decode = components == 4 ? " /Decode [1 0 1 0 1 0 1 0]" : "";
        static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        using var pdf = new MemoryStream();
        var offsets = new List<long>();
        void Text(string s) => pdf.Write(Encoding.ASCII.GetBytes(s));
        void Begin()
        {
            offsets.Add(pdf.Position);
            Text($"{offsets.Count} 0 obj\n");
        }

        pdf.Write([.. "%PDF-1.4\n%"u8, 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n']);
        Begin();
        Text("<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        Begin();
        Text("<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n");
        Begin();
        Text($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {N(PageWidth)} {N(pageHeight)}] /Resources << /XObject << /Im0 5 0 R >> >> /Contents 4 0 R >>\nendobj\n");
        var content = $"q {N(PageWidth)} 0 0 {N(pageHeight)} 0 0 cm /Im0 Do Q\n";
        Begin();
        Text($"<< /Length {content.Length} >>\nstream\n{content}endstream\nendobj\n");
        Begin();
        Text($"<< /Type /XObject /Subtype /Image /Width {width} /Height {height} /ColorSpace {space} /BitsPerComponent 8{decode} /Filter /DCTDecode /Length {jpeg.Length} >>\nstream\n");
        pdf.Write(jpeg);
        Text("\nendstream\nendobj\n");

        var xref = pdf.Position;
        Text($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) Text($"{o:D10} 00000 n \n");
        Text($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return pdf.ToArray();
    }
}
