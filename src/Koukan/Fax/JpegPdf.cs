using System.Buffers.Binary;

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
                // CMYK は断る (画面の canvas が作る JPEG は灰色か RGB)
                if (components is not (1 or 3)) throw new InvalidDataException($"JPEG の色の数が読めません ({components})");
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
        var space = components == 1 ? "/DeviceGray" : "/DeviceRGB";
        var pdf = new PdfWriter();
        pdf.Object("/Type /Catalog /Pages 2 0 R");
        pdf.Object("/Type /Pages /Kids [3 0 R] /Count 1");
        pdf.Object($"/Type /Page /Parent 2 0 R /MediaBox [0 0 {PdfWriter.N(PageWidth)} {PdfWriter.N(pageHeight)}] /Resources << /XObject << /Im0 5 0 R >> >> /Contents 4 0 R");
        pdf.Content($"q {PdfWriter.N(PageWidth)} 0 0 {PdfWriter.N(pageHeight)} 0 0 cm /Im0 Do Q\n");
        pdf.Image($"/Width {width} /Height {height} /ColorSpace {space} /BitsPerComponent 8 /Filter /DCTDecode", jpeg);
        return pdf.End();
    }
}
