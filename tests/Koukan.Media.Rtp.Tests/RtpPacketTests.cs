namespace Koukan.Media.Rtp.Tests;

[TestClass]
public sealed class RtpPacketTests
{
    [TestMethod]
    public void 書いた頭を読める()
    {
        var packet = new byte[RtpPacket.HeaderLength + 3];
        RtpPacket.Write(packet, new RtpHeader(true, 101, 0xFFFE, 0x89ABCDEF, 0xCAFEBABE));
        Assert.IsTrue(RtpPacket.TryRead(packet, out var header, out var payload));
        Assert.AreEqual(new RtpHeader(true, 101, 0xFFFE, 0x89ABCDEF, 0xCAFEBABE), header);
        Assert.HasCount(3, packet[payload]);
    }

    [TestMethod]
    public void CSRCと拡張と詰め物を飛ばす()
    {
        // CSRC 1 つ・拡張 (4 バイト 1 つ)・中身 2 バイト・詰め物 2 バイト
        var packet = Convert.FromHexString("B100000100000002000000030000000ABEDE00010102030411220002");
        Assert.IsTrue(RtpPacket.TryRead(packet, out var header, out var payload));
        Assert.AreEqual(3u, header.Ssrc);
        Assert.AreEqual("1122", Convert.ToHexString(packet[payload]));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("4000000100000002000000")] // 短い
    [DataRow("400000010000000200000003")] // 版が 1
    [DataRow("8F0000010000000200000003")] // CSRC の分が無い
    [DataRow("A00000010000000200000003")] // 詰め物が中身より長い
    public void 壊れたものは読まない(string hex) =>
        Assert.IsFalse(RtpPacket.TryRead(Convert.FromHexString(hex), out _, out _));
}
