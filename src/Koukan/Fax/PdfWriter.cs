using System.Globalization;
using System.Text;

namespace Koukan.Fax;

/// <summary>PDF を書く。物 (obj) の番号は書いた順に 1 から (1 は Catalog、2 は Pages にする)</summary>
sealed class PdfWriter
{
    readonly MemoryStream pdf = new();
    readonly List<long> offsets = [];

    /// <summary>頭の 2 行目は、ファイルが文字でないことを示す 4 バイト</summary>
    public PdfWriter() => pdf.Write([.. "%PDF-1.4\n%"u8, 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n']);

    /// <summary>次に書く物の番号</summary>
    public int Next => offsets.Count + 1;

    public static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    void Text(string s) => pdf.Write(Encoding.ASCII.GetBytes(s));

    void Begin()
    {
        offsets.Add(pdf.Position);
        Text($"{offsets.Count} 0 obj\n");
    }

    public void Object(string dictionary)
    {
        Begin();
        Text($"<< {dictionary} >>\nendobj\n");
    }

    /// <summary>ページの中身 (絵を置く命令)</summary>
    public void Content(string content)
    {
        Begin();
        Text($"<< /Length {content.Length} >>\nstream\n{content}endstream\nendobj\n");
    }

    public void Image(string dictionary, ReadOnlySpan<byte> data)
    {
        Begin();
        Text($"<< /Type /XObject /Subtype /Image {dictionary} /Length {data.Length} >>\nstream\n");
        pdf.Write(data);
        Text("\nendstream\nendobj\n");
    }

    /// <summary>目録 (xref) を書いて閉じる</summary>
    public byte[] End()
    {
        var xref = pdf.Position;
        Text($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) Text($"{o:D10} 00000 n \n");
        Text($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return pdf.ToArray();
    }
}
