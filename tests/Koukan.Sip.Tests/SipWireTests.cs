using System.Text;

namespace Koukan.Sip.Tests;

/// <summary>読み書き。RFC 4475 (SIP の拷問テスト) の付録のメッセージの一部を使う</summary>
[TestClass]
public sealed class SipWireTests
{
    static SipMessage? Torture(string name) =>
        SipWire.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Torture", name + ".dat")), datagram: true);

    /// <summary>3.1.1 の読めるべきもの</summary>
    [TestMethod]
    [DataRow("wsinv")]
    [DataRow("intmeth")]
    [DataRow("esc01")]
    [DataRow("escnull")]
    [DataRow("lwsdisp")]
    [DataRow("longreq")]
    [DataRow("dblreq")]
    [DataRow("semiuri")]
    [DataRow("transports")]
    [DataRow("mpart01")]
    [DataRow("unreason")]
    [DataRow("noreason")]
    public void 拷問テストの正しいものは読める(string name) => Assert.IsNotNull(Torture(name));

    /// <summary>3.1.2 の読めないもの (koukan は捨てる)</summary>
    [TestMethod]
    [DataRow("badinv01")]
    [DataRow("clerr")]
    [DataRow("ncl")]
    [DataRow("scalar02")]
    [DataRow("scalarlg")]
    [DataRow("quotbal")]
    [DataRow("ltgtruri")]
    [DataRow("lwsruri")]
    [DataRow("lwsstart")]
    [DataRow("trws")]
    [DataRow("badvers")]
    [DataRow("mismatch01")]
    [DataRow("mismatch02")]
    [DataRow("bigcode")]
    [DataRow("insuf")]
    public void 拷問テストの壊れたものは読まない(string name) => Assert.IsNull(Torture(name));

    [TestMethod]
    public void 折り返しと空白と短い形を読む()
    {
        var m = Torture("wsinv")!;
        Assert.AreEqual("INVITE", m.Method);
        Assert.AreEqual("sip:vivekg@chair-dnrc.example.com;unknownparam", m.RequestUri);
        Assert.AreEqual((9u, "INVITE"), SipBuild.CSeq(m));
        var to = SipSyntax.ParseNameAddr(m.Headers.Get("To")!)!;
        Assert.AreEqual("1918181833n", to.Tag);
        var from = SipSyntax.ParseNameAddr(m.Headers.Get("From")!)!;
        Assert.AreEqual("J Rosenberg \\\"", from.DisplayName);
        Assert.AreEqual("98asjd8", from.Tag);
        // Via は 2 行と、カンマで並んだ 2 つ
        var vias = m.Headers.GetAll("Via").SelectMany(SipSyntax.SplitList).Select(v => SipSyntax.ParseVia(v)!).ToList();
        Assert.AreSequenceEqual(new[] { "UDP", "TCP", "UDP" }, vias.Select(v => v.Transport).ToArray());
        Assert.AreEqual("z9hG4bK30239", vias[2].Branch);
        var contact = SipSyntax.ParseNameAddr(m.Headers.Get("Contact")!)!;
        Assert.AreEqual("Quoted string \"\"", contact.DisplayName);
        Assert.AreEqual("0.33", contact.Params.Get("q"));
        Assert.HasCount(150, m.Body.ToArray());
    }

    [TestMethod]
    public void UDP_は残りのメッセージを捨てる()
    {
        var m = Torture("dblreq")!;
        Assert.AreEqual("REGISTER", m.Method);
        Assert.IsTrue(m.Body.IsEmpty);
    }

    [TestMethod]
    public void 理由の文が空でも読む()
    {
        var m = Torture("noreason")!;
        Assert.AreEqual(100, m.StatusCode);
        Assert.AreEqual("", m.ReasonPhrase);
    }

    [TestMethod]
    public void 引用符の中の山かっこは名前と住所の区切りにしない()
    {
        var a = SipSyntax.ParseNameAddr("sip:201@10.0.0.2;+sip.instance=\"<urn:uuid:1>\"")!;
        Assert.AreEqual("sip:201@10.0.0.2", a.Uri);
        Assert.AreEqual("<urn:uuid:1>", a.Params.Get("+sip.instance"));
    }

    [TestMethod]
    public void URI_のユーザーをエスケープから戻す()
    {
        var m = Torture("esc01")!;
        Assert.AreEqual("user", SipSyntax.ParseUri(SipSyntax.ParseNameAddr(m.Headers.Get("To")!)!.Uri)!.User);
        Assert.AreEqual("user;par=u@example.net", SipSyntax.ParseUri(Torture("semiuri")!.RequestUri!)!.User);
    }

    [TestMethod]
    public void 書いて読み直すと同じ()
    {
        var m = new SipMessage { Method = "INVITE", RequestUri = "sip:201@192.0.2.1:5061;transport=tls" };
        m.Headers.Add("Via", "SIP/2.0/TLS koukan.example:5061;branch=z9hG4bKabc");
        m.Headers.Add("From", "\"受付\" <sip:0312345678@koukan.example>;tag=1");
        m.Headers.Add("To", "<sip:201@koukan.example>");
        m.Headers.Add("Call-ID", "x@y");
        m.Headers.Add("CSeq", "1 INVITE");
        m.Headers.Add("Content-Length", "999");
        m.Body = "v=0\r\n"u8.ToArray();
        var bytes = SipWire.Serialize(m);
        Assert.Contains("Content-Length: 5\r\n\r\nv=0\r\n", Encoding.UTF8.GetString(bytes));
        var back = SipWire.Parse(bytes, datagram: false)!;
        Assert.AreEqual(m.RequestUri, back.RequestUri);
        Assert.AreEqual("受付", SipSyntax.ParseNameAddr(back.Headers.Get("From")!)!.DisplayName);
        Assert.AreEqual("v=0\r\n", Encoding.UTF8.GetString(back.Body.Span));
    }

    [TestMethod]
    public void ストリームはContent_Lengthで区切る()
    {
        var m = new SipMessage { StatusCode = 200, ReasonPhrase = "OK" };
        m.Headers.Add("Via", "SIP/2.0/TLS a;branch=z9hG4bK1");
        m.Headers.Add("From", "<sip:a@b>;tag=1");
        m.Headers.Add("To", "<sip:a@b>");
        m.Headers.Add("Call-ID", "c");
        m.Headers.Add("CSeq", "1 REGISTER");
        m.Body = "abc"u8.ToArray();
        var one = SipWire.Serialize(m);
        byte[] stream = [.. "\r\n\r\n"u8, .. one, .. one];
        Assert.AreEqual(one.Length, SipWire.FrameLength(stream, 0, out var skip, out _));
        Assert.AreEqual(4, skip);
        Assert.AreEqual(0, SipWire.FrameLength(stream.AsSpan(0, 4 + one.Length - 1), 0, out _, out _));
        // ストリームで Content-Length が無いものは読めない
        var noLength = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(one).Replace("Content-Length: 3\r\n", ""));
        Assert.AreEqual(-1, SipWire.FrameLength(noLength, 0, out _, out _));
        // 大きすぎる Content-Length (足すと桁があふれる値も)
        var huge = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(one).Replace("Content-Length: 3", "Content-Length: 2147483647"));
        Assert.AreEqual(-1, SipWire.FrameLength(huge, 0, out _, out _));
    }

    [TestMethod]
    public void 頭の続きからだけ探し直す()
    {
        var one = Encoding.ASCII.GetBytes("OPTIONS sip:a@b SIP/2.0\r\nVia: SIP/2.0/TLS a;branch=z9hG4bK1\r\nFrom: <sip:a@b>;tag=1\r\nTo: <sip:a@b>\r\nCall-ID: c\r\nCSeq: 1 OPTIONS\r\nContent-Length: 0\r\n\r\n");
        // 頭の終わりの \r\n\r\n が 2 回の読みに分かれても見つける
        var first = one.Length - 2;
        Assert.AreEqual(0, SipWire.FrameLength(one.AsSpan(0, first), 0, out _, out var needed));
        Assert.AreEqual(0, needed);
        Assert.AreEqual(one.Length, SipWire.FrameLength(one, first, out _, out _));
    }
}
