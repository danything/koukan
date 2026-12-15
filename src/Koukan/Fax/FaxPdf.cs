using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Koukan.Fax;

/// <summary>
/// FAX の TIFF (Asterisk の ReceiveFax が書く、CCITT G3/G4) を PDF にする。絵は描き直さず、圧縮したままのデータを
/// PDF の CCITTFaxDecode に入れる (設計の「依存」)。ビットの順 (FillOrder) だけは PDF に合わせて直す。
/// TIFF の IFD 1 つが 1 ページ。ストリップ 1 つを 1 枚の絵にして、ページの上から並べる (G4 はストリップごとに符号が切れるため)。
/// </summary>
public static class FaxPdf
{
    sealed record Strip(byte[] Data, int Rows);

    sealed record Page(int Width, int Height, double XDpi, double YDpi, int K, bool BlackIs1, bool ByteAlign, List<Strip> Strips);

    /// <summary>TIFF を PDF にする。読めない TIFF は <see cref="InvalidDataException"/></summary>
    public static byte[] Convert(ReadOnlySpan<byte> tiff) => Write(Read(tiff));

    // 壊れた TIFF で膨らませない (IFD どうしで同じストリップを指せる)。FAX は 1 ページ数十 KB
    const int MaxStrips = 10_000;
    const long MaxBytes = 64 << 20;

    static List<Page> Read(ReadOnlySpan<byte> t)
    {
        if (t.Length < 8) throw new InvalidDataException("TIFF が短すぎます");
        var little = t[0] == 'I' && t[1] == 'I';
        if (!little && !(t[0] == 'M' && t[1] == 'M')) throw new InvalidDataException("TIFF ではありません");
        ushort U16(ReadOnlySpan<byte> s, int at) => little ? BinaryPrimitives.ReadUInt16LittleEndian(s[at..]) : BinaryPrimitives.ReadUInt16BigEndian(s[at..]);
        uint U32(ReadOnlySpan<byte> s, int at) => little ? BinaryPrimitives.ReadUInt32LittleEndian(s[at..]) : BinaryPrimitives.ReadUInt32BigEndian(s[at..]);
        if (U16(t, 2) != 42) throw new InvalidDataException("TIFF ではありません (BigTIFF は読まない)");

        var pages = new List<Page>();
        var seen = new HashSet<uint>();
        var strips = 0;
        long total = 0;
        for (var ifd = U32(t, 4); ifd != 0;)
        {
            if (!seen.Add(ifd) || pages.Count >= 1000 || ifd > t.Length - 2) throw new InvalidDataException("TIFF の IFD が壊れています");
            int count = U16(t, (int)ifd);
            var end = (int)ifd + 2 + count * 12;
            if (end + 4 > t.Length) throw new InvalidDataException("TIFF の IFD が壊れています");
            var tags = new Dictionary<ushort, uint[]>();
            for (var i = 0; i < count; i++)
            {
                var e = (int)ifd + 2 + i * 12;
                var tag = U16(t, e);
                var type = U16(t, e + 2);
                var n = U32(t, e + 4);
                // 使う型は SHORT・LONG・RATIONAL だけ (RATIONAL は分子と分母の 2 つを並べる)
                var size = type switch { 3 => 2, 4 => 4, 5 => 8, _ => 0 };
                if (size == 0 || n > 100_000) continue;
                var bytes = (long)size * n;
                var at = bytes <= 4 ? e + 8 : (long)U32(t, e + 8);
                if (at + bytes > t.Length) throw new InvalidDataException("TIFF の値が範囲の外です");
                var values = new uint[type == 5 ? n * 2 : n];
                for (var j = 0; j < values.Length; j++)
                    values[j] = type == 3 ? U16(t, (int)at + j * 2) : U32(t, (int)at + j * 4);
                tags[tag] = values;
            }
            var page = ReadPage(t, tags);
            strips += page.Strips.Count;
            total += page.Strips.Sum(s => (long)s.Data.Length);
            if (strips > MaxStrips || total > MaxBytes) throw new InvalidDataException("TIFF が大きすぎます");
            pages.Add(page);
            ifd = U32(t, end);
        }
        if (pages.Count == 0) throw new InvalidDataException("TIFF にページがありません");
        return pages;
    }

    static Page ReadPage(ReadOnlySpan<byte> t, Dictionary<ushort, uint[]> tags)
    {
        uint One(ushort tag, uint fallback) => tags.TryGetValue(tag, out var v) && v.Length > 0 ? v[0] : fallback;
        double Dpi(ushort tag)
        {
            if (!tags.TryGetValue(tag, out var v) || v.Length < 2 || v[1] == 0 || v[0] == 0) return 200;
            var dpi = (double)v[0] / v[1];
            return One(296, 2) == 3 ? dpi * 2.54 : dpi;
        }

        var width = (int)One(256, 0);
        var height = (int)One(257, 0);
        if (width is <= 0 or > 20_000 || height is <= 0 or > 100_000) throw new InvalidDataException("TIFF の大きさがおかしいです");
        // 3: T.4 (G3)、4: T.6 (G4)。T4Options の 1 ビット目は 2 次元の符号、3 ビット目は行の頭をバイトにそろえる埋め
        var compression = One(259, 1);
        var t4 = One(292, 0);
        var k = compression switch
        {
            3 => (t4 & 1) != 0 ? 1 : 0,
            4 => -1,
            _ => throw new InvalidDataException($"CCITT G3/G4 ではない TIFF です (Compression {compression})"),
        };
        var lsbFirst = One(266, 1) == 2;
        var offsets = tags.GetValueOrDefault((ushort)273) ?? throw new InvalidDataException("TIFF に StripOffsets がありません");
        var counts = tags.GetValueOrDefault((ushort)279) ?? throw new InvalidDataException("TIFF に StripByteCounts がありません");
        if (offsets.Length != counts.Length) throw new InvalidDataException("TIFF のストリップの数が合いません");
        var rowsPerStrip = (int)Math.Min(One(278, uint.MaxValue), (uint)height);
        if (rowsPerStrip <= 0 || offsets.Length > MaxStrips) throw new InvalidDataException("TIFF のストリップがおかしいです");

        var strips = new List<Strip>();
        for (var i = 0; i < offsets.Length; i++)
        {
            var rows = Math.Min(rowsPerStrip, height - i * rowsPerStrip);
            if (rows <= 0) break;
            if ((long)offsets[i] + counts[i] > t.Length) throw new InvalidDataException("TIFF のストリップが範囲の外です");
            var data = t.Slice((int)offsets[i], (int)counts[i]).ToArray();
            if (lsbFirst)
                for (var j = 0; j < data.Length; j++) data[j] = Reverse(data[j]);
            strips.Add(new Strip(data, rows));
        }
        if (strips.Count == 0) throw new InvalidDataException("TIFF のページに絵がありません");
        // PhotometricInterpretation 1 (BlackIsZero) は、符号の「白」が黒になる
        return new Page(width, height, Dpi(282), Dpi(283), k, One(262, 0) == 1, compression == 3 && (t4 & 4) != 0, strips);
    }

    static byte Reverse(byte b)
    {
        b = (byte)((b & 0xF0) >> 4 | (b & 0x0F) << 4);
        b = (byte)((b & 0xCC) >> 2 | (b & 0x33) << 2);
        return (byte)((b & 0xAA) >> 1 | (b & 0x55) << 1);
    }

    static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    static byte[] Write(List<Page> pages)
    {
        using var pdf = new MemoryStream();
        var offsets = new List<long>();
        void Text(string s) => pdf.Write(Encoding.ASCII.GetBytes(s));
        // 番号は 1 から。1 は Catalog、2 は Pages、その後はページごとに Page・中身・絵の順
        int Begin()
        {
            offsets.Add(pdf.Position);
            Text($"{offsets.Count} 0 obj\n");
            return offsets.Count;
        }

        // 頭の 2 行目は、ファイルが文字でないことを示す 4 バイト
        pdf.Write([.. "%PDF-1.4\n%"u8, 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n']);
        Begin();
        Text("<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        var kids = new List<int>();
        var next = 3;
        foreach (var p in pages)
        {
            kids.Add(next);
            next += 2 + p.Strips.Count;
        }
        Begin();
        Text($"<< /Type /Pages /Kids [{string.Join(" ", kids.Select(k => $"{k} 0 R"))}] /Count {pages.Count} >>\nendobj\n");

        foreach (var p in pages)
        {
            // 点の大きさは縦と横で違う (普通の FAX は 204×98 dpi)。1 pt = 1/72 インチ
            var w = p.Width / p.XDpi * 72;
            var h = p.Height / p.YDpi * 72;
            var page = Begin();
            var images = string.Join(" ", p.Strips.Select((_, i) => $"/Im{i} {page + 2 + i} 0 R"));
            Text($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {N(w)} {N(h)}] /Resources << /XObject << {images} >> >> /Contents {page + 1} 0 R >>\nendobj\n");

            var content = new StringBuilder();
            var top = h;
            for (var i = 0; i < p.Strips.Count; i++)
            {
                var sh = p.Strips[i].Rows / p.YDpi * 72;
                top -= sh;
                content.Append(CultureInfo.InvariantCulture, $"q {N(w)} 0 0 {N(sh)} 0 {N(top)} cm /Im{i} Do Q\n");
            }
            Begin();
            Text($"<< /Length {content.Length} >>\nstream\n{content}endstream\nendobj\n");

            foreach (var s in p.Strips)
            {
                Begin();
                Text($"<< /Type /XObject /Subtype /Image /Width {p.Width} /Height {s.Rows} /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /CCITTFaxDecode " +
                    $"/DecodeParms << /K {p.K} /Columns {p.Width} /Rows {s.Rows} /BlackIs1 {(p.BlackIs1 ? "true" : "false")} /EncodedByteAlign {(p.ByteAlign ? "true" : "false")} >> /Length {s.Data.Length} >>\nstream\n");
                pdf.Write(s.Data);
                Text("\nendstream\nendobj\n");
            }
        }

        var xref = pdf.Position;
        Text($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) Text($"{o:D10} 00000 n \n");
        Text($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return pdf.ToArray();
    }
}
