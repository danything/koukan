using System.Buffers.Binary;
using Koukan.Codecs;

namespace Koukan.Fax.Tests;

/// <summary>spandsp の FAX を 2 つ、音の 1 枚ずつ互いに渡してつなぐ (Dockerfile の test の段で流す)</summary>
[TestClass]
public sealed class FaxSessionTests
{
    readonly FaxSessionFactory factory = new();

    /// <summary>3 分 (FAX の手順の時計は音の枚数で進む)</summary>
    const int MaxFrames = 3 * 60 * 1000 / AudioFrame.Milliseconds;

    [TestMethod]
    public async Task 送り手から受け手へTIFFが届く()
    {
        using var dir = new TempDir();
        var sendPath = Path.Combine(dir.Path, "send.tif");
        var receivePath = Path.Combine(dir.Path, "receive.tif");
        WriteTestTiff(sendPath, pages: 2);

        using var sender = factory.Create(new FaxOptions(sendPath, Sending: true, LocalIdent: "0123"));
        using var receiver = factory.Create(new FaxOptions(receivePath, Sending: false, LocalIdent: "4567"));
        Connect(sender, receiver, MaxFrames);

        Assert.IsTrue(sender.Completed.IsCompleted, "送り手が終わらない");
        Assert.IsTrue(receiver.Completed.IsCompleted, "受け手が終わらない");
        var sent = await sender.Completed;
        var received = await receiver.Completed;
        Assert.AreEqual(new FaxResult(true, 2, 0, "4567"), sent, T30.Describe(sent.Code));
        Assert.AreEqual(new FaxResult(true, 2, 0, "0123"), received, T30.Describe(received.Code));
        Assert.AreEqual(2, CountTiffPages(receivePath));
    }

    [TestMethod]
    public async Task 途中で切るとその時点の結果で終わる()
    {
        using var dir = new TempDir();
        var sendPath = Path.Combine(dir.Path, "send.tif");
        WriteTestTiff(sendPath, pages: 1);

        using var sender = factory.Create(new FaxOptions(sendPath, Sending: true));
        using var receiver = factory.Create(new FaxOptions(Path.Combine(dir.Path, "receive.tif"), Sending: false));
        // 3 秒では手順の頭 (CNG・CED・DIS) までしか進まない
        Connect(sender, receiver, 3000 / AudioFrame.Milliseconds);
        Assert.IsFalse(sender.Completed.IsCompleted);
        sender.Dispose();
        receiver.Dispose();

        var sent = await sender.Completed;
        Assert.IsFalse(sent.Success);
        Assert.AreEqual(0, sent.Pages);
        Assert.AreNotEqual(0, sent.Code);
        Assert.IsFalse((await receiver.Completed).Success);
        Assert.ThrowsExactly<ObjectDisposedException>(() => sender.Process(new short[AudioFrame.Samples], new short[AudioFrame.Samples]));
        // 2 度目の Dispose は何もしない
        sender.Dispose();
    }

    [TestMethod]
    public void 送り手の音からCNGを聞き分ける()
    {
        using var dir = new TempDir();
        var sendPath = Path.Combine(dir.Path, "send.tif");
        WriteTestTiff(sendPath, pages: 1);

        using var sender = factory.Create(new FaxOptions(sendPath, Sending: true));
        using var detector = factory.CreateToneDetector();
        var silence = new short[AudioFrame.Samples];
        var tone = new short[AudioFrame.Samples];
        // CNG は 0.5 秒鳴って 3 秒休む
        for (var i = 0; i < 4000 / AudioFrame.Milliseconds; i++)
        {
            sender.Process(silence, tone);
            if (detector.Process(tone)) return;
        }
        Assert.Fail("4 秒の間に CNG を聞き分けない");
    }

    [TestMethod]
    public void 話し声の高さの音はCNGとしない()
    {
        using var detector = factory.CreateToneDetector();
        var frame = new short[AudioFrame.Samples];
        for (var i = 0; i < 5000 / AudioFrame.Milliseconds; i++)
        {
            // 440 Hz を 0.5 秒鳴らして 0.5 秒休む
            var on = i % 50 < 25;
            for (var n = 0; n < frame.Length; n++)
            {
                var t = (i * frame.Length + n) / (double)AudioFrame.SampleRate;
                frame[n] = on ? (short)(8000 * Math.Sin(2 * Math.PI * 440 * t)) : (short)0;
            }
            Assert.IsFalse(detector.Process(frame), $"{i} 枚目");
        }
    }

    /// <summary>a の送る音を b が、b の送る音を a が次の枚で受ける。両方が終わるか frames 枚で止める</summary>
    static void Connect(IFaxSession a, IFaxSession b, int frames)
    {
        var aOut = new short[AudioFrame.Samples];
        var bOut = new short[AudioFrame.Samples];
        var aNext = new short[AudioFrame.Samples];
        var bNext = new short[AudioFrame.Samples];
        for (var i = 0; i < frames && !(a.Completed.IsCompleted && b.Completed.IsCompleted); i++)
        {
            a.Process(bOut, aNext);
            b.Process(aOut, bNext);
            (aOut, aNext) = (aNext, aOut);
            (bOut, bNext) = (bNext, bOut);
        }
    }

    /// <summary>
    /// 送る TIFF の形 (圧縮しない 1 ビット、幅 1728、204×196 dpi、WhiteIsZero) の縞模様。
    /// 1 ページ 1 IFD (タグ 11 個と解像度 16 バイト)・1 ストリップ
    /// </summary>
    static void WriteTestTiff(string path, int pages)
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
    static int CountTiffPages(string path)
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

    sealed class TempDir : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("koukan-fax-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
