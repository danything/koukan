namespace Koukan.Media.Rtp.Tests;

[TestClass]
public sealed class JitterBufferTests
{
    static void Push(JitterBuffer buffer, params int[] seqs)
    {
        foreach (var seq in seqs) buffer.Push((ushort)seq, [(byte)seq]);
    }

    static string Pop(JitterBuffer buffer) => buffer.Pop(out var packet) switch
    {
        JitterResult.Silence => "-",
        JitterResult.Packet => $"{packet![0]}",
        _ => packet is null ? "x" : $"x{packet[0]}",
    };

    static string Pop(JitterBuffer buffer, int count) => string.Join(" ", Enumerable.Range(0, count).Select(_ => Pop(buffer)));

    [TestMethod]
    public void 三枚溜まるまで待ち_並べ直して出す()
    {
        var buffer = new JitterBuffer();
        Push(buffer, 11, 10);
        Assert.AreEqual("-", Pop(buffer));
        Push(buffer, 12);
        Push(buffer, 14);
        Push(buffer, 13);
        // 読み始めが遅れて 5 枚溜まっていても、遅れは 3 枚にする
        Assert.AreEqual("12 13 14", Pop(buffer, 3));
    }

    [TestMethod]
    public void 欠けは次のパケットと一緒に知らせ_遅れたものは捨てる()
    {
        var buffer = new JitterBuffer();
        Push(buffer, 2, 4);
        Push(buffer, 1);
        Assert.AreEqual("2 x4 4", Pop(buffer, 3));
        Push(buffer, 5);
        Push(buffer, 3);
        Assert.AreEqual("5", Pop(buffer));
    }

    [TestMethod]
    public void 相手が止まったら一枚埋めて溜め直す()
    {
        var buffer = new JitterBuffer();
        Push(buffer, 1, 2, 3);
        Assert.AreEqual("1 2 3 x - -", Pop(buffer, 6));
        Push(buffer, 2, 10, 11);
        Assert.AreEqual("-", Pop(buffer));
        Push(buffer, 12);
        Assert.AreEqual("10 11 12", Pop(buffer, 3));
    }

    [TestMethod]
    public void 溜まりすぎたら古いものを捨てる()
    {
        var buffer = new JitterBuffer();
        Push(buffer, 1, 2, 3);
        Assert.AreEqual("1", Pop(buffer));
        Push(buffer, [.. Enumerable.Range(4, 12)]);
        Assert.AreEqual("6 7", Pop(buffer, 2));
    }

    [TestMethod]
    public void 出し始める前も溜めすぎない()
    {
        var buffer = new JitterBuffer();
        Push(buffer, [.. Enumerable.Range(0, 1000).Select(i => i * 100)]);
        Assert.IsLessThanOrEqualTo(JitterBuffer.MaxDepth, buffer.Count);
    }

    [TestMethod]
    public void seqが一周しても続く()
    {
        var buffer = new JitterBuffer();
        Push(buffer, 65534, 65535, 0);
        Assert.AreEqual("254 255 0", Pop(buffer, 3));
        Push(buffer, 1);
        Assert.AreEqual("1", Pop(buffer));
    }

    [TestMethod]
    public void 流れが飛んだら溜め直す()
    {
        var buffer = new JitterBuffer();
        Push(buffer, 1, 2, 3);
        Assert.AreEqual("1", Pop(buffer));
        Push(buffer, 30000, 30001, 30002);
        Assert.AreEqual("48 49 50", Pop(buffer, 3));
    }
}
