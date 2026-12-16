using System.Security.Cryptography;

namespace Koukan.Media.Rtp.Tests;

[TestClass]
public sealed class SrtpContextTests
{
    // RFC 3711 B.3 と libsrtp の test/srtp_driver.c (srtp_validate) の主鍵と塩
    static readonly byte[] MasterKey = Convert.FromHexString("E1F97A0D3E018BE0D64FA32C06DE4139");
    static readonly byte[] MasterSalt = Convert.FromHexString("0EC675AD498AFEEBB6960B3AABE6");

    static SrtpKey Key() => new(MasterKey, MasterSalt);

    [TestMethod]
    public void RFC3711_B2の鍵の列()
    {
        using var aes = Aes.Create();
        aes.Key = Convert.FromHexString("2B7E151628AED2A6ABF7158809CF4F3C");
        var stream = new byte[0xFF02 * 16];
        SrtpContext.Keystream(aes, Convert.FromHexString("F0F1F2F3F4F5F6F7F8F9FAFBFCFD0000"), stream);
        string Block(int i) => Convert.ToHexString(stream, i * 16, 16);
        Assert.AreEqual("E03EAD0935C95E80E166B16DD92B4EB4", Block(0));
        Assert.AreEqual("D23513162B02D0F72A43A2FE4A5F97AB", Block(1));
        Assert.AreEqual("41E95B3BB0A2E8DD477901E4FCA894C0", Block(2));
        Assert.AreEqual("EC8CDF7398607CB0F2D21675EA9EA1E4", Block(0xFEFF));
        Assert.AreEqual("362B7C3C6773516318A077D7FC5073AE", Block(0xFF00));
        Assert.AreEqual("6A2CC3787889374FBEB4C81B17BA6C44", Block(0xFF01));
    }

    [TestMethod]
    public void RFC3711_B3の鍵の導き()
    {
        using var master = Aes.Create();
        master.Key = MasterKey;
        var cipherKey = new byte[16];
        var salt = new byte[14];
        var authKey = new byte[94];
        SrtpContext.Derive(master, MasterSalt, 0, cipherKey);
        SrtpContext.Derive(master, MasterSalt, 2, salt);
        SrtpContext.Derive(master, MasterSalt, 1, authKey);
        Assert.AreEqual("C61E7A93744F39EE10734AFE3FF7A087", Convert.ToHexString(cipherKey));
        Assert.AreEqual("30CBBC08863D8C85D49DB34A9AE1", Convert.ToHexString(salt));
        Assert.AreEqual(
            "CEBE321F6FF7716B6FD4AB49AF256A156D38BAA48F0A0ACF3C34E2359E6CDBCEE049646C43D9327AD175578EF7227098"
            + "6371C10C9A369AC2F94A8C5FBCDDDC256D6E919A48B610EF17C2041E474035766B68642C59BBFC2F34DB60DBDFB2",
            Convert.ToHexString(authKey));
    }

    // libsrtp の srtp_validate の値 (SSRC cafebabe・seq 1234・中身は ab が 16 バイト)。32 の印は 80 の印 (HMAC-SHA1) の頭 4 バイト
    const string Plain = "800F1234DECAFBADCAFEBABEABABABABABABABABABABABABABABABAB";
    const string Cipher = "800F1234DECAFBADCAFEBABE4E55DC4CE79978D88CA4D215949D2402";
    const string Tag80 = "B78D6ACC99EA179B8DBB";

    [TestMethod]
    public void libsrtpと同じ暗号になり戻せる()
    {
        using var sender = new SrtpContext(Key());
        var packet = new byte[64];
        Convert.FromHexString(Plain).CopyTo(packet, 0);
        var length = sender.Protect(packet, Plain.Length / 2);
        Assert.AreEqual(Cipher + Tag80, Convert.ToHexString(packet, 0, length));

        using var receiver = new SrtpContext(Key());
        var received = packet[..length];
        Assert.IsTrue(receiver.Unprotect(received, out var plainLength, out _));
        Assert.AreEqual(Plain, Convert.ToHexString(received, 0, plainLength));
    }

    [TestMethod]
    public void 書き換えたものと再送は捨てる()
    {
        using var receiver = new SrtpContext(Key());
        var packet = Convert.FromHexString(Cipher + Tag80);
        var tampered = (byte[])packet.Clone();
        tampered[20] ^= 1;
        Assert.IsFalse(receiver.Unprotect(tampered, out _, out _));
        Assert.IsTrue(receiver.Unprotect((byte[])packet.Clone(), out _, out _));
        Assert.IsFalse(receiver.Unprotect((byte[])packet.Clone(), out _, out _));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("800F1234DECAFBADCAFEBABE")] // 印より短い
    [DataRow("900F1234DECAFBADCAFEBABE0000FFFF00000000000000000000")] // 拡張の長さが末尾を超える
    public void 壊れたものは戻さない(string hex)
    {
        using var receiver = new SrtpContext(Key());
        Assert.IsFalse(receiver.Unprotect(Convert.FromHexString(hex), out _, out _));
    }

    [TestMethod]
    public void 窓の中の入れ替わりは受け_古すぎるものは捨て_遅れたものは新しくない()
    {
        using var sender = new SrtpContext(Key());
        using var receiver = new SrtpContext(Key());
        var packets = Enumerable.Range(0, 200).Select(i => Protect(sender, (ushort)i)).ToList();
        Assert.IsTrue(receiver.Unprotect(packets[150], out _, out var newest));
        Assert.IsTrue(newest);
        Assert.IsTrue(receiver.Unprotect(packets[149], out _, out newest));
        Assert.IsFalse(newest);
        Assert.IsTrue(receiver.Unprotect(packets[23], out _, out _));
        Assert.IsFalse(receiver.Unprotect(packets[22], out _, out _));
        Assert.IsTrue(receiver.Unprotect(packets[199], out _, out newest));
        Assert.IsTrue(newest);
    }

    [TestMethod]
    public void seqが一周するとROCを進める()
    {
        using var sender = new SrtpContext(Key());
        using var receiver = new SrtpContext(Key());
        // 65530 から 10 個 (途中で 0 に戻る)。受ける側は 1 つ欠け、1 つ入れ替わる
        var packets = Enumerable.Range(65530, 10).Select(i => Protect(sender, (ushort)i)).ToList();
        foreach (var i in new[] { 0, 1, 2, 3, 4, 6, 5, 8, 9 })
        {
            var packet = packets[i];
            Assert.IsTrue(receiver.Unprotect(packet, out var length, out _), $"{i}");
            Assert.AreEqual((byte)i, packet[length - 1]);
        }
    }

    static byte[] Protect(SrtpContext sender, ushort seq)
    {
        var packet = new byte[RtpPacket.HeaderLength + 4 + 10];
        RtpPacket.Write(packet, new RtpHeader(false, 0, seq, seq * 160u, 0x1234));
        packet[RtpPacket.HeaderLength + 3] = (byte)(seq - 65530);
        var length = sender.Protect(packet, RtpPacket.HeaderLength + 4);
        return packet[..length];
    }
}
