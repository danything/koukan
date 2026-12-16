namespace Koukan.Transcription;

/// <summary>灰色の絵 (1 点 1 バイト、0 が黒・255 が白)</summary>
public sealed record GrayImage(int Width, int Height, byte[] Pixels)
{
    public byte this[int x, int y] => Pixels[y * Width + x];
}

/// <summary>向きのある四角 (検出した文字の枠)。P0 から時計回り (左上・右上・右下・左下)</summary>
public readonly record struct Quad(PointF P0, PointF P1, PointF P2, PointF P3)
{
    public float Width => MathF.Max(PointF.Distance(P0, P1), PointF.Distance(P2, P3));
    public float Height => MathF.Max(PointF.Distance(P0, P3), PointF.Distance(P1, P2));
    public float CenterY => (P0.Y + P1.Y + P2.Y + P3.Y) / 4;
}

public readonly record struct PointF(float X, float Y)
{
    public static float Distance(PointF a, PointF b) => MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}

/// <summary>
/// 受けた FAX の OCR。PP-OCRv6 small の検出 (DB) と認識 (CTC) を ONNX Runtime で動かす。
/// 前後の処理は RapidOCR 3.10 の既定 (角度の分類なし) に合わせる: 長い辺を 2000 点まで縮め、検出は 32 の倍数の大きさで入れ、
/// 0.3 で白黒にして 2×2 で太らせ、つながった塊を最小の向きのある四角で囲み、平均の確からしさが 0.5 未満の枠を捨て、
/// 面積×1.6÷周の長さだけ広げる。認識は高さ 48 にそろえ、縦長の枠 (高さが幅の 1.5 倍以上) は左へ 90° 回して読む
/// </summary>
public sealed class FaxOcr(Func<string, IOcrModel> open, string modelsDir) : IDisposable
{
    const int MaxSide = 2000;
    const int DetMinSide = 736;
    const float Thresh = 0.3f;
    const float BoxThresh = 0.5f;
    const float UnclipRatio = 1.6f;
    const float TextScore = 0.5f;
    const int RecHeight = 48;

    /// <summary>1 ページ目のこの高さ (割合) より上に真ん中がある枠は、相手の機械が刷る日時と番号の帯として捨てる (A4 で 10 mm ほど)</summary>
    public const float HeaderBand = 0.035f;

    readonly IOcrModel det = open(Path.Combine(modelsDir, "ppocr", "PP-OCRv6_det_small.onnx"));
    readonly IOcrModel rec = open(Path.Combine(modelsDir, "ppocr", "PP-OCRv6_rec_small.onnx"));
    string[]? dict;

    /// <summary>1 ページを読み、上から順に行を返す</summary>
    public List<string> Read(GrayImage page, bool firstPage)
    {
        var img = Shrink(page, MaxSide);
        var found = new List<(Quad Box, string Text)>();
        foreach (var box in Detect(img))
        {
            if (firstPage && box.CenterY < img.Height * HeaderBand) continue;
            var (text, score) = Recognize(Crop(img, box));
            if (score >= TextScore && text.Trim() is { Length: > 0 } t) found.Add((box, t));
        }
        return Lines(found);
    }

    /// <summary>並べ直した枠を行にまとめる。ほぼ同じ高さの横書きの枠は空白で区切って 1 行に、縦書きの枠 (縦長) は 1 つで 1 行にする</summary>
    public static List<string> Lines(List<(Quad Box, string Text)> found)
    {
        var sorted = SortBoxes(found.Select(f => f.Box).ToList());
        var lines = new List<string>();
        Quad? last = null;
        foreach (var i in sorted)
        {
            var (box, text) = found[i];
            if (last is { } l && !Vertical(l) && !Vertical(box) && MathF.Abs(box.P0.Y - l.P0.Y) < 10) lines[^1] += " " + text;
            else lines.Add(text);
            last = box;
        }
        return lines;
    }

    static bool Vertical(Quad box) => box.Height >= box.Width * 1.5f;

    /// <summary>RapidOCR の sorted_boxes。左上の点で上から並べ、高さの差が 10 点未満なら左から (縦書きの枠どうしは右から)</summary>
    public static List<int> SortBoxes(List<Quad> boxes)
    {
        var order = Enumerable.Range(0, boxes.Count).OrderBy(i => boxes[i].P0.Y).ThenBy(i => boxes[i].P0.X).ToList();
        for (var i = 0; i < order.Count - 1; i++)
            for (var j = i; j >= 0; j--)
            {
                PointF a = boxes[order[j]].P0, b = boxes[order[j + 1]].P0;
                var rightFirst = Vertical(boxes[order[j]]) && Vertical(boxes[order[j + 1]]);
                if (MathF.Abs(b.Y - a.Y) < 10 && (rightFirst ? b.X > a.X : b.X < a.X)) (order[j], order[j + 1]) = (order[j + 1], order[j]);
                else break;
            }
        return order;
    }

    List<Quad> Detect(GrayImage img)
    {
        var ratio = Math.Min(img.Width, img.Height) < DetMinSide ? (double)DetMinSide / Math.Min(img.Width, img.Height) : 1;
        int h = Math.Max(32, (int)Math.Round((int)(img.Height * ratio) / 32.0) * 32), w = Math.Max(32, (int)Math.Round((int)(img.Width * ratio) / 32.0) * 32);
        var input = Resize(img, w, h);
        var plane = w * h;
        var x = new float[plane * 3];
        for (var i = 0; i < plane; i++) x[i] = x[plane + i] = x[2 * plane + i] = input.Pixels[i] / 127.5f - 1;
        var (prob, _) = det.Run(x, [1, 3, h, w]);
        var boxes = new List<Quad>();
        foreach (var points in Components(Dilate(prob, w, h), w, h))
        {
            var (rect, shortSide) = MinAreaRect(points);
            if (shortSide < 3 || Score(prob, w, h, rect) < BoxThresh) continue;
            var (grown, side) = Unclip(rect);
            if (side < 5) continue;
            // 検出の大きさから絵の大きさへ戻し、はみ出しを切る
            PointF Back(PointF p) => new(Math.Clamp(MathF.Round(p.X / w * img.Width), 0, img.Width), Math.Clamp(MathF.Round(p.Y / h * img.Height), 0, img.Height));
            var box = new Quad(Back(grown.P0), Back(grown.P1), Back(grown.P2), Back(grown.P3));
            if (box.Width > 3 && box.Height > 3) boxes.Add(box);
        }
        return boxes;
    }

    /// <summary>しきい値で白黒にし、2×2 で太らせる (cv2.dilate の既定の基準点と同じく、左上の 3 点も見る)</summary>
    static bool[] Dilate(float[] prob, int w, int h)
    {
        var mask = new bool[w * h];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                mask[y * w + x] = prob[y * w + x] > Thresh
                    || x > 0 && prob[y * w + x - 1] > Thresh
                    || y > 0 && prob[(y - 1) * w + x] > Thresh
                    || x > 0 && y > 0 && prob[(y - 1) * w + x - 1] > Thresh;
        return mask;
    }

    /// <summary>8 近傍でつながった塊ごとの点 (多すぎる塊は 1000 個で打ち切る。RapidOCR の max_candidates)</summary>
    public static List<List<PointF>> Components(bool[] mask, int w, int h)
    {
        var seen = new bool[mask.Length];
        var result = new List<List<PointF>>();
        var stack = new Stack<int>();
        for (var start = 0; start < mask.Length && result.Count < 1000; start++)
        {
            if (!mask[start] || seen[start]) continue;
            var points = new List<PointF>();
            seen[start] = true;
            stack.Push(start);
            while (stack.TryPop(out var p))
            {
                int px = p % w, py = p / w;
                points.Add(new(px, py));
                for (var dy = -1; dy <= 1; dy++)
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        int nx = px + dx, ny = py + dy;
                        if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                        var n = ny * w + nx;
                        if (mask[n] && !seen[n])
                        {
                            seen[n] = true;
                            stack.Push(n);
                        }
                    }
            }
            result.Add(points);
        }
        return result;
    }

    /// <summary>点を囲む面積が最小の向きのある四角 (凸包の辺ごとに試す) と、その短い辺</summary>
    public static (Quad Rect, float ShortSide) MinAreaRect(List<PointF> points)
    {
        var hull = Hull(points);
        if (hull.Count == 1) return (new Quad(hull[0], hull[0], hull[0], hull[0]), 0);
        var best = (Area: float.MaxValue, Ux: 0f, Uy: 0f, MinU: 0f, MaxU: 0f, MinV: 0f, MaxV: 0f);
        for (var i = 0; i < hull.Count; i++)
        {
            PointF a = hull[i], b = hull[(i + 1) % hull.Count];
            var len = PointF.Distance(a, b);
            if (len == 0) continue;
            float ux = (b.X - a.X) / len, uy = (b.Y - a.Y) / len;
            float minU = float.MaxValue, maxU = float.MinValue, minV = float.MaxValue, maxV = float.MinValue;
            foreach (var p in hull)
            {
                float u = p.X * ux + p.Y * uy, v = -p.X * uy + p.Y * ux;
                minU = MathF.Min(minU, u); maxU = MathF.Max(maxU, u);
                minV = MathF.Min(minV, v); maxV = MathF.Max(maxV, v);
            }
            var area = (maxU - minU) * (maxV - minV);
            if (area < best.Area) best = (area, ux, uy, minU, maxU, minV, maxV);
        }
        PointF At(float u, float v) => new(u * best.Ux - v * best.Uy, u * best.Uy + v * best.Ux);
        var corners = new[] { At(best.MinU, best.MinV), At(best.MaxU, best.MinV), At(best.MaxU, best.MaxV), At(best.MinU, best.MaxV) };
        return (Order(corners), MathF.Min(best.MaxU - best.MinU, best.MaxV - best.MinV));
    }

    /// <summary>RapidOCR の get_mini_boxes と同じ順 (x の小さい 2 点のうち上を左上に) で、左上・右上・右下・左下にする</summary>
    static Quad Order(PointF[] corners)
    {
        var p = corners.OrderBy(c => c.X).ToArray();
        var (topLeft, bottomLeft) = p[1].Y > p[0].Y ? (p[0], p[1]) : (p[1], p[0]);
        var (topRight, bottomRight) = p[3].Y > p[2].Y ? (p[2], p[3]) : (p[3], p[2]);
        return new Quad(topLeft, topRight, bottomRight, bottomLeft);
    }

    /// <summary>凸包 (Andrew の方法)。時計回りか反時計回りかは問わない</summary>
    static List<PointF> Hull(List<PointF> points)
    {
        var p = points.Distinct().OrderBy(q => q.X).ThenBy(q => q.Y).ToList();
        if (p.Count < 3) return p;
        static float Cross(PointF o, PointF a, PointF b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        var hull = new List<PointF>();
        foreach (var pass in new[] { p, Enumerable.Reverse(p).ToList() })
        {
            var start = hull.Count;
            foreach (var q in pass)
            {
                while (hull.Count >= start + 2 && Cross(hull[^2], hull[^1], q) <= 0) hull.RemoveAt(hull.Count - 1);
                hull.Add(q);
            }
            hull.RemoveAt(hull.Count - 1);
        }
        return hull;
    }

    /// <summary>四角の中の確からしさの平均 (RapidOCR の box_score_fast)</summary>
    static float Score(float[] prob, int w, int h, Quad q)
    {
        PointF[] c = [q.P0, q.P1, q.P2, q.P3];
        int x0 = Math.Clamp((int)MathF.Floor(c.Min(p => p.X)), 0, w - 1), x1 = Math.Clamp((int)MathF.Ceiling(c.Max(p => p.X)), 0, w - 1);
        int y0 = Math.Clamp((int)MathF.Floor(c.Min(p => p.Y)), 0, h - 1), y1 = Math.Clamp((int)MathF.Ceiling(c.Max(p => p.Y)), 0, h - 1);
        double sum = 0;
        var n = 0;
        for (var y = y0; y <= y1; y++)
            for (var x = x0; x <= x1; x++)
                if (Inside(c, x, y))
                {
                    sum += prob[y * w + x];
                    n++;
                }
        return n == 0 ? 0 : (float)(sum / n);
    }

    /// <summary>点が凸の四角の中か辺の上にあるか</summary>
    static bool Inside(PointF[] c, float x, float y)
    {
        var sign = 0;
        for (var i = 0; i < 4; i++)
        {
            PointF a = c[i], b = c[(i + 1) % 4];
            var cross = (b.X - a.X) * (y - a.Y) - (b.Y - a.Y) * (x - a.X);
            if (MathF.Abs(cross) < 0.5f) continue;
            var s = Math.Sign(cross);
            if (sign == 0) sign = s;
            else if (s != sign) return false;
        }
        return true;
    }

    /// <summary>四角を面積×比÷周の長さだけ外へ広げる (角を丸めて広げてから囲み直すのと同じ四角になる)</summary>
    public static (Quad Rect, float ShortSide) Unclip(Quad q)
    {
        float w = PointF.Distance(q.P0, q.P1), h = PointF.Distance(q.P0, q.P3);
        if (w + h == 0) return (q, 0);
        var d = w * h * UnclipRatio / (2 * (w + h));
        // 幅の向きと高さの向きの単位の長さ
        float ux = w == 0 ? 1 : (q.P1.X - q.P0.X) / w, uy = w == 0 ? 0 : (q.P1.Y - q.P0.Y) / w;
        float vx = h == 0 ? -uy : (q.P3.X - q.P0.X) / h, vy = h == 0 ? ux : (q.P3.Y - q.P0.Y) / h;
        PointF Move(PointF p, float su, float sv) => new(p.X + (su * ux + sv * vx) * d, p.Y + (su * uy + sv * vy) * d);
        PointF[] grown = [Move(q.P0, -1, -1), Move(q.P1, 1, -1), Move(q.P2, 1, 1), Move(q.P3, -1, 1)];
        return (Order(grown), MathF.Min(w, h) + 2 * d);
    }

    /// <summary>枠の中を真っすぐに切り出す (外は端の点を延ばす)。縦長なら左へ 90° 回す</summary>
    public static GrayImage Crop(GrayImage img, Quad q)
    {
        int w = Math.Max(1, (int)q.Width), h = Math.Max(1, (int)q.Height);
        var pixels = new byte[w * h];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                float u = (x + 0.5f) / w, v = (y + 0.5f) / h;
                // 四角の中の (u, v) を、左上・右上・右下・左下の 4 点から双線形で求める
                var sx = (1 - v) * ((1 - u) * q.P0.X + u * q.P1.X) + v * ((1 - u) * q.P3.X + u * q.P2.X) - 0.5f;
                var sy = (1 - v) * ((1 - u) * q.P0.Y + u * q.P1.Y) + v * ((1 - u) * q.P3.Y + u * q.P2.Y) - 0.5f;
                pixels[y * w + x] = Sample(img, sx, sy);
            }
        var crop = new GrayImage(w, h, pixels);
        return h >= w * 1.5 ? RotateLeft(crop) : crop;
    }

    static GrayImage RotateLeft(GrayImage img)
    {
        var p = new byte[img.Pixels.Length];
        for (var y = 0; y < img.Height; y++)
            for (var x = 0; x < img.Width; x++)
                p[(img.Width - 1 - x) * img.Height + y] = img[x, y];
        return new GrayImage(img.Height, img.Width, p);
    }

    (string Text, float Score) Recognize(GrayImage crop)
    {
        var ratio = (float)crop.Width / crop.Height;
        // 幅は 320 以上にそろえ、足りない右は 0 (正規化した後の灰色) で埋める
        var width = (int)(RecHeight * MathF.Max(320f / RecHeight, ratio));
        var resized = Resize(crop, Math.Min(width, (int)MathF.Ceiling(RecHeight * ratio)), RecHeight);
        var x = new float[3 * RecHeight * width];
        var plane = RecHeight * width;
        for (var y = 0; y < RecHeight; y++)
            for (var i = 0; i < resized.Width; i++)
            {
                var v = resized[i, y] / 127.5f - 1;
                x[y * width + i] = x[plane + y * width + i] = x[2 * plane + y * width + i] = v;
            }
        var (probs, shape) = rec.Run(x, [1, 3, RecHeight, width]);
        dict ??= Dictionary(rec.Metadata("character") ?? throw new InvalidDataException("認識のモデルに文字の一覧 (character) がありません"));
        return CtcDecode(probs, (int)shape[1], (int)shape[2], dict);
    }

    /// <summary>モデルの文字の一覧。0 番は空 (blank)、最後に空白を足す (PaddleOCR の use_space_char)</summary>
    public static string[] Dictionary(string character) => ["", .. character.Split('\n').Select(c => c.TrimEnd('\r')), " "];

    /// <summary>CTC の貪欲な復号。続く同じ文字と空をまとめて消し、残した文字の確からしさの平均を返す</summary>
    public static (string Text, float Score) CtcDecode(float[] probs, int steps, int classes, string[] dict)
    {
        var text = new System.Text.StringBuilder();
        var last = -1;
        float sum = 0;
        var n = 0;
        for (var t = 0; t < steps; t++)
        {
            var row = probs.AsSpan(t * classes, classes);
            var best = 0;
            for (var c = 1; c < classes; c++)
                if (row[c] > row[best]) best = c;
            if (best != 0 && best != last && best < dict.Length)
            {
                text.Append(dict[best]);
                sum += row[best];
                n++;
            }
            last = best;
        }
        return (text.ToString(), n == 0 ? 0 : sum / n);
    }

    /// <summary>長い辺を <paramref name="max"/> 点までに縮める</summary>
    static GrayImage Shrink(GrayImage img, int max)
    {
        if (Math.Max(img.Width, img.Height) <= max) return img;
        var ratio = (double)max / Math.Max(img.Width, img.Height);
        return Resize(img, (int)(img.Width * ratio), (int)(img.Height * ratio));
    }

    /// <summary>双線形で大きさを変える (cv2.resize の INTER_LINEAR と同じく、点の真ん中をそろえる)</summary>
    public static GrayImage Resize(GrayImage img, int w, int h)
    {
        if (w == img.Width && h == img.Height) return img;
        var p = new byte[w * h];
        float sx = (float)img.Width / w, sy = (float)img.Height / h;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                p[y * w + x] = Sample(img, (x + 0.5f) * sx - 0.5f, (y + 0.5f) * sy - 0.5f);
        return new GrayImage(w, h, p);
    }

    /// <summary>双線形で 1 点を拾う。外は端の点を延ばす</summary>
    static byte Sample(GrayImage img, float x, float y)
    {
        x = Math.Clamp(x, 0, img.Width - 1);
        y = Math.Clamp(y, 0, img.Height - 1);
        int x0 = (int)x, y0 = (int)y, x1 = Math.Min(x0 + 1, img.Width - 1), y1 = Math.Min(y0 + 1, img.Height - 1);
        float fx = x - x0, fy = y - y0;
        var top = img[x0, y0] * (1 - fx) + img[x1, y0] * fx;
        var bottom = img[x0, y1] * (1 - fx) + img[x1, y1] * fx;
        return (byte)MathF.Round(top * (1 - fy) + bottom * fy);
    }

    public void Dispose()
    {
        det.Dispose();
        rec.Dispose();
    }
}

/// <summary>入力 1 つ・出力 1 つのモデル (<see cref="Ort.Session"/>。テストでは偽物)</summary>
public interface IOcrModel : IDisposable
{
    (float[] Data, long[] Shape) Run(float[] input, long[] shape);

    string? Metadata(string key);
}
