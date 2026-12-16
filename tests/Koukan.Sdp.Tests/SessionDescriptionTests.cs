namespace Koukan.Sdp.Tests;

[TestClass]
public sealed class SessionDescriptionTests
{
    // Groundwire に似せた申し出 (SRTP。住所は文書用、鍵は作り物)
    const string Groundwire =
        "v=0\r\n" +
        "o=- 3920349111 3920349112 IN IP4 192.0.2.10\r\n" +
        "s=-\r\n" +
        "c=IN IP4 192.0.2.10\r\n" +
        "t=0 0\r\n" +
        "m=audio 4000 RTP/SAVP 111 9 0 8 101 102\r\n" +
        "a=rtpmap:111 opus/48000/2\r\n" +
        "a=fmtp:111 useinbandfec=1; stereo=0\r\n" +
        "a=rtpmap:9 G722/8000\r\n" +
        "a=rtpmap:0 PCMU/8000\r\n" +
        "a=rtpmap:8 PCMA/8000\r\n" +
        "a=rtpmap:101 telephone-event/48000\r\n" +
        "a=fmtp:101 0-15\r\n" +
        "a=rtpmap:102 telephone-event/8000\r\n" +
        "a=fmtp:102 0-15\r\n" +
        "a=crypto:1 AES_CM_128_HMAC_SHA1_32 inline:QUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFB|2^31\r\n" +
        "a=crypto:2 AES_CM_128_HMAC_SHA1_80 inline:QkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJC|2^31\r\n" +
        "a=ptime:20\r\n" +
        "a=sendrecv\r\n" +
        "m=video 4002 RTP/SAVP 96\r\n" +
        "a=rtpmap:96 H264/90000\r\n";

    // RTP/AVP と μ-law だけの申し出 (HGW のようなもの。行の終わりは LF だけにしてある)
    const string Plain =
        "v=0\n" +
        "o=- 1234567 1234568 IN IP4 127.0.0.1\n" +
        "s=-\n" +
        "c=IN IP4 127.0.0.1\n" +
        "t=0 0\n" +
        "m=audio 10000 RTP/AVP 0 101\n" +
        "a=rtpmap:0 PCMU/8000\n" +
        "a=rtpmap:101 telephone-event/8000\n" +
        "a=fmtp:101 0-16\n" +
        "a=ptime:20\n" +
        "a=maxptime:150\n" +
        "a=sendrecv\n";

    static readonly PayloadFormat Opus = new(111, "opus", 48000, 2, "useinbandfec=1");
    static readonly PayloadFormat Pcmu = new(0, "PCMU", 8000);
    static readonly PayloadFormat[] Supported = [Opus, Pcmu];
    static readonly SdpCrypto Ours = new(1, "AES_CM_128_HMAC_SHA1_80", "Q0NDQ0NDQ0NDQ0NDQ0NDQ0NDQ0NDQ0NDQ0NDQ0ND");

    [TestMethod]
    public void rtpmapは音の数が1なら書かない()
    {
        Assert.AreEqual("opus/48000/2", new PayloadFormat(111, "opus", 48000, 2).Rtpmap);
        Assert.AreEqual("telephone-event/8000", new PayloadFormat(101, "telephone-event", 8000, Fmtp: "0-16").Rtpmap);
    }

    [TestMethod]
    public void Groundwireの申し出を読む()
    {
        var sdp = SessionDescription.Parse(Groundwire);
        Assert.AreEqual(3920349111UL, sdp.SessionId);
        Assert.AreEqual(3920349112UL, sdp.Version);
        Assert.AreEqual("192.0.2.10", sdp.Address);
        Assert.HasCount(2, sdp.Media);
        var audio = sdp.Media[0];
        Assert.AreEqual("audio", audio.Kind);
        Assert.AreEqual(4000, audio.Port);
        Assert.AreEqual("RTP/SAVP", audio.Protocol);
        Assert.AreSequenceEqual(new[] { 111, 9, 0, 8, 101, 102 }, audio.Formats.Select(f => f.PayloadType).ToArray());
        Assert.AreEqual(new PayloadFormat(111, "opus", 48000, 2, "useinbandfec=1; stereo=0"), audio.Formats[0]);
        Assert.AreEqual(new PayloadFormat(102, "telephone-event", 8000, 1, "0-15"), audio.Formats[5]);
        Assert.HasCount(2, audio.Crypto!);
        Assert.AreEqual(new SdpCrypto(2, "AES_CM_128_HMAC_SHA1_80", "QkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJC|2^31"), audio.Crypto![1]);
        Assert.AreEqual(20, audio.Ptime);
        Assert.AreEqual(MediaDirection.SendRecv, audio.Direction);
        Assert.IsNull(audio.Address);
        Assert.AreSequenceEqual(new[] { "96" }, sdp.Media[1].FormatTokens.ToArray());
    }

    [TestMethod]
    public void rtpmapの無いPCMUは補う_崩れた属性は読み捨てる()
    {
        var sdp = SessionDescription.Parse(
            "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=-\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\nm=audio 5000 RTP/AVP 0 8 97\r\n" +
            "a=rtpmap:97 opus\r\na=fmtp:* x\r\na=ptime:0.5\r\n");
        // 8 (PCMA) と 97 は読める a=rtpmap が無いので Formats に入れない (字句には残す)
        Assert.IsNull(sdp.Media[0].Ptime);
        Assert.AreEqual(new PayloadFormat(0, "PCMU", 8000) { Unmapped = true }, sdp.Media[0].Formats[0]);
        Assert.HasCount(1, sdp.Media[0].Formats);
        Assert.AreSequenceEqual(new[] { "0", "8", "97" }, sdp.Media[0].FormatTokens.ToArray());
    }

    [TestMethod]
    public void メディアごとのc_と向きを読む()
    {
        var sdp = SessionDescription.Parse(
            "v=0\r\no=- 1 1 IN IP6 2001:db8::1\r\ns=-\r\nt=0 0\r\na=sendonly\r\n" +
            "m=audio 5000 RTP/AVP 0\r\nc=IN IP6 2001:db8::2\r\n" +
            "m=audio 5002 RTP/AVP 0\r\nc=IN IP4 192.0.2.3/127\r\na=inactive\r\n");
        // セッションの c= が無ければ最初の m= のもの
        Assert.AreEqual("2001:db8::2", sdp.Address);
        Assert.AreEqual(MediaDirection.SendOnly, sdp.Media[0].Direction);
        Assert.AreEqual("192.0.2.3", sdp.Media[1].Address);
        Assert.AreEqual(MediaDirection.Inactive, sdp.Media[1].Direction);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("o=- 1 1 IN IP4 192.0.2.1\r\nc=IN IP4 192.0.2.1\r\n")]
    [DataRow("v=0\r\nc=IN IP4 192.0.2.1\r\n")]
    [DataRow("v=1\r\no=- 1 1 IN IP4 192.0.2.1\r\nc=IN IP4 192.0.2.1\r\n")]
    [DataRow("v=0\r\no=- x 1 IN IP4 192.0.2.1\r\nc=IN IP4 192.0.2.1\r\n")]
    [DataRow("v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\nc=IN IP4 192.0.2.1\r\nm=audio\r\n")]
    [DataRow("v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\nc=IN IP4 192.0.2.1\r\nm=audio x RTP/AVP 0\r\n")]
    [DataRow("v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\nc=IN IP4 192.0.2.1\r\nm=audio 70000 RTP/AVP 0\r\n")]
    [DataRow("v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\nm=audio 5000 RTP/AVP 0\r\n")]
    [DataRow("v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\nc=IN IP4 192.0.2.1\r\nbad\r\n")]
    public void 読めないものはFormatException(string text) =>
        Assert.ThrowsExactly<FormatException>(() => SessionDescription.Parse(text));

    [TestMethod]
    public void 書いて読み直すと同じ()
    {
        var sdp = SessionDescription.Parse(Groundwire);
        var text = sdp.Format();
        Assert.IsFalse(text.Replace("\r\n", "", StringComparison.Ordinal).Contains('\n', StringComparison.Ordinal));
        Assert.EndsWith("\r\n", text);
        var again = SessionDescription.Parse(text);
        Assert.AreEqual(sdp.Address, again.Address);
        for (var i = 0; i < sdp.Media.Count; i++)
        {
            Assert.AreSequenceEqual(sdp.Media[i].Formats.ToArray(), again.Media[i].Formats.ToArray());
            Assert.AreSequenceEqual(sdp.Media[i].FormatTokens.ToArray(), again.Media[i].FormatTokens.ToArray());
            Assert.AreSequenceEqual(sdp.Media[i].Crypto ?? [], again.Media[i].Crypto ?? []);
        }
    }

    [TestMethod]
    public void 書き方()
    {
        var sdp = new SessionDescription(5, 2, "192.0.2.1",
        [
            new MediaDescription("audio", 6000, "RTP/AVP", [Pcmu, new PayloadFormat(101, "telephone-event", 8000, Fmtp: "0-15")], ["0", "101"],
                MediaDirection.RecvOnly, "192.0.2.9", Ptime: 20),
            new MediaDescription("video", 0, "RTP/AVP", [], ["96"], MediaDirection.SendRecv),
        ]);
        Assert.AreEqual(
            "v=0\r\n" +
            "o=- 5 2 IN IP4 192.0.2.1\r\n" +
            "s=-\r\n" +
            "c=IN IP4 192.0.2.1\r\n" +
            "t=0 0\r\n" +
            "m=audio 6000 RTP/AVP 0 101\r\n" +
            "c=IN IP4 192.0.2.9\r\n" +
            "a=rtpmap:0 PCMU/8000\r\n" +
            "a=rtpmap:101 telephone-event/8000\r\n" +
            "a=fmtp:101 0-15\r\n" +
            "a=ptime:20\r\n" +
            "a=recvonly\r\n" +
            "m=video 0 RTP/AVP 96\r\n",
            sdp.Format());
    }

    [TestMethod]
    public void Groundwireへの答えはOpusとSRTP()
    {
        var answer = SessionDescription.Parse(Groundwire).Answer(Supported, "198.51.100.1", 20000, Ours);
        Assert.IsNotNull(answer);
        Assert.AreEqual("198.51.100.1", answer.Address);
        Assert.HasCount(2, answer.Media);
        var audio = answer.Media[0];
        Assert.AreEqual(20000, audio.Port);
        Assert.AreEqual("RTP/SAVP", audio.Protocol);
        // a=fmtp はこちらのもの。telephone-event は Opus と同じ 48000 のもの
        Assert.AreSequenceEqual(
            new[] { new PayloadFormat(111, "opus", 48000, 2, "useinbandfec=1"), new PayloadFormat(101, "telephone-event", 48000, 1, "0-15") },
            audio.Formats.ToArray());
        Assert.AreSequenceEqual(new[] { "111", "101" }, audio.FormatTokens.ToArray());
        // _80 を選び、その tag に合わせる。鍵はこちらのもの
        Assert.HasCount(1, audio.Crypto!);
        Assert.AreEqual(new SdpCrypto(2, "AES_CM_128_HMAC_SHA1_80", Ours.KeyParams), audio.Crypto![0]);
        Assert.AreEqual(MediaDirection.SendRecv, audio.Direction);
        // ほかの m= は同じ書式で Port 0
        Assert.Contains("m=video 0 RTP/SAVP 96\r\n", answer.Format());
    }

    [TestMethod]
    public void 名前は大文字と小文字を区別せず_音の数と時計も比べる()
    {
        // こちらが PCMU だけなら、Groundwire の申し出から 0 番を選び、8000 の telephone-event を付ける
        var answer = SessionDescription.Parse(Groundwire).Answer([new PayloadFormat(99, "pcmu", 8000)], "198.51.100.1", 20000, Ours)!;
        Assert.AreSequenceEqual(new[] { "0", "102" }, answer.Media[0].FormatTokens.ToArray());
        // opus/48000/1 は opus/48000/2 に、opus/16000/2 も合わない
        Assert.IsNull(SessionDescription.Parse(Groundwire).Answer([new PayloadFormat(111, "opus", 48000)], "198.51.100.1", 20000, Ours));
        Assert.IsNull(SessionDescription.Parse(Groundwire).Answer([new PayloadFormat(111, "opus", 16000, 2)], "198.51.100.1", 20000, Ours));
    }

    [TestMethod]
    public void Opusと同じ時計のtelephone_eventが無ければ8000のものを付ける()
    {
        var offer = Groundwire.Replace("telephone-event/48000", "telephone-event/16000", StringComparison.Ordinal);
        var answer = SessionDescription.Parse(offer).Answer(Supported, "198.51.100.1", 20000, Ours)!;
        Assert.AreSequenceEqual(new[] { "111", "102" }, answer.Media[0].FormatTokens.ToArray());
    }

    [TestMethod]
    public void 平文の申し出への答えはPCMU()
    {
        var answer = SessionDescription.Parse(Plain).Answer([Pcmu], "127.0.0.1", 30000, null)!;
        var audio = answer.Media[0];
        Assert.AreEqual("RTP/AVP", audio.Protocol);
        Assert.IsNull(audio.Crypto);
        // telephone-event の a=fmtp は申し出のまま。a=ptime は申し出にあるときだけ、送る 20 を書く (ひかり電話の網の作法)
        Assert.AreSequenceEqual(new[] { Pcmu, new PayloadFormat(101, "telephone-event", 8000, 1, "0-16") }, audio.Formats.ToArray());
        Assert.AreEqual(20, audio.Ptime);
        Assert.AreEqual(20, SessionDescription.Parse(Plain.Replace("a=ptime:20", "a=ptime:30", StringComparison.Ordinal)).Answer([Pcmu], "127.0.0.1", 30000, null)!.Media[0].Ptime);
        // a=rtpmap の無い 0 と a=ptime の無い申し出には、どちらも書かない
        var bare = SessionDescription.Parse(Plain.Replace("a=rtpmap:0 PCMU/8000\n", "", StringComparison.Ordinal).Replace("a=ptime:20\n", "", StringComparison.Ordinal))
            .Answer([Pcmu], "127.0.0.1", 30000, null)!.Format();
        Assert.DoesNotContain("a=rtpmap:0 ", bare);
        Assert.DoesNotContain("a=ptime", bare);
    }

    [TestMethod]
    public void sendonlyにはrecvonlyで答える()
    {
        var hold = Plain.Replace("a=sendrecv", "a=sendonly", StringComparison.Ordinal);
        Assert.AreEqual(MediaDirection.RecvOnly, SessionDescription.Parse(hold).Answer([Pcmu], "127.0.0.1", 30000, null)!.Media[0].Direction);
        var inactive = Plain.Replace("a=sendrecv", "a=inactive", StringComparison.Ordinal);
        Assert.AreEqual(MediaDirection.Inactive, SessionDescription.Parse(inactive).Answer([Pcmu], "127.0.0.1", 30000, null)!.Media[0].Direction);
    }

    [TestMethod]
    public void 合うものが無ければnull()
    {
        // コーデックが合わない
        Assert.IsNull(SessionDescription.Parse(Plain).Answer([Opus], "127.0.0.1", 30000, null));
        // SRTP を求めるのに RTP/AVP
        Assert.IsNull(SessionDescription.Parse(Plain).Answer([Pcmu], "127.0.0.1", 30000, Ours));
        // SRTP を求めないのに RTP/SAVP
        Assert.IsNull(SessionDescription.Parse(Groundwire).Answer(Supported, "198.51.100.1", 20000, null));
        // 扱える方式の a=crypto が無い (AES_CM_128_HMAC_SHA1_32 は扱わない)
        var only32 = Groundwire.Replace("AES_CM_128_HMAC_SHA1_80", "AES_256_CM_HMAC_SHA1_80", StringComparison.Ordinal);
        Assert.IsNull(SessionDescription.Parse(only32).Answer(Supported, "198.51.100.1", 20000, Ours));
    }

    [TestMethod]
    public void 答えるのは最初に合う音声のm_だけ()
    {
        // SRTP と素の RTP を並べた申し出 (best effort)。素の RTP を受けるなら 2 つ目を答え、1 つ目は Port 0
        var offer =
            "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=-\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\n" +
            "m=audio 0 RTP/AVP 0\r\n" +
            "m=audio 5000 RTP/SAVP 0\r\na=crypto:1 AES_CM_128_HMAC_SHA1_80 inline:QUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFB\r\n" +
            "m=audio 5002 RTP/AVP 0\r\n" +
            "m=audio 5004 RTP/AVP 0\r\n";
        var answer = SessionDescription.Parse(offer).Answer([Pcmu], "198.51.100.1", 20000, null)!;
        Assert.AreSequenceEqual(new[] { 0, 0, 20000, 0 }, answer.Media.Select(m => m.Port).ToArray());
    }

    [TestMethod]
    public void session_paramsの付いたa_cryptoは選ばない()
    {
        var offer = Groundwire
            .Replace("|2^31\r\na=ptime", "|2^31 UNENCRYPTED_SRTP\r\na=ptime", StringComparison.Ordinal);
        // 残るのは扱わない AES_CM_128_HMAC_SHA1_32 だけ
        Assert.IsNull(SessionDescription.Parse(offer).Answer(Supported, "198.51.100.1", 20000, Ours));
    }

    [TestMethod]
    public void 内線への申し出()
    {
        var offer = SessionDescription.Offer(Supported, "198.51.100.1", 20000, Ours);
        var text = offer.Format();
        Assert.Contains("m=audio 20000 RTP/SAVP 111 0 101 102\r\n", text);
        Assert.Contains("a=rtpmap:101 telephone-event/48000\r\na=fmtp:101 0-15\r\n", text);
        Assert.Contains("a=rtpmap:102 telephone-event/8000\r\n", text);
        Assert.Contains($"a=crypto:1 AES_CM_128_HMAC_SHA1_80 inline:{Ours.KeyParams}\r\n", text);

        // 相手 (内線) が自分の申し出に PCMU で答えた形
        var phone = SessionDescription.Parse(text).Answer([Pcmu], "192.0.2.10", 4000, Ours with { KeyParams = "RERERERERERERERERERERERERERERERERERERERE" })!;
        Assert.AreSequenceEqual(new[] { "0", "102" }, phone.Media[0].FormatTokens.ToArray());
        Assert.AreEqual(1, phone.Media[0].Crypto![0].Tag);
    }

    [TestMethod]
    public void トランクへの申し出()
    {
        // ペイロード型 101 を使っていれば次の空きを使う
        var offer = SessionDescription.Offer([Pcmu, new PayloadFormat(101, "PCMA", 8000)], "127.0.0.1", 30000, null);
        var audio = offer.Media.Single();
        Assert.AreEqual("RTP/AVP", audio.Protocol);
        Assert.IsNull(audio.Crypto);
        Assert.AreSequenceEqual(new[] { "0", "101", "102" }, audio.FormatTokens.ToArray());
        Assert.AreEqual(new PayloadFormat(102, "telephone-event", 8000, 1, "0-15"), audio.Formats[2]);
    }
}
