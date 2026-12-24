using Koukan.Phones;

namespace Koukan.Tests;

[TestClass]
public sealed class ConfigTests
{
    public TestContext TestContext { get; set; } = null!;

    static readonly Dictionary<string, string> Full = new()
    {
        ["PUBLIC_URL"] = "https://koukan.example/",
        ["OIDC_ISSUER"] = "https://login.example/tenant/v2.0/",
        ["OIDC_CLIENT_ID"] = "client",
        ["OIDC_CLIENT_SECRET"] = "secret",
    };

    [TestMethod]
    public void 網から受けた値をファイルで渡し_環境変数が勝つ()
    {
        using var temp = new Temp();
        var path = temp.Path("lease");
        var lease = new Dhcp.DhcpLease(System.Net.IPAddress.Parse("192.0.2.2"), 30, System.Net.IPAddress.Parse("192.0.2.1"), TimeSpan.FromHours(4), TimeSpan.FromHours(2), TimeSpan.FromHours(3),
            null, [], [System.Net.IPAddress.Parse("192.0.2.9")], "0300000000", "ngn.test");
        LineLease.Write(path, LineDhcp.Values(lease));
        var env = new Dictionary<string, string>(Full) { ["LINE"] = "ngn", ["NGN_LEASE_FILE"] = path, ["SIP_ADDRESS"] = "192.168.1.10", ["NGN_DOMAIN"] = "override.test" };
        var read = LineLease.Wait(env.GetValueOrDefault, TestContext.CancellationToken)!;
        var config = Config.From(n => env.GetValueOrDefault(n) ?? read.Get(n));
        Assert.AreEqual(System.Net.IPAddress.Parse("192.0.2.2"), config.Phones!.NgnAddress);
        Assert.AreEqual(System.Net.IPAddress.Parse("192.0.2.9"), config.Phones.HgwAddress);
        Assert.AreEqual("0300000000", config.Phones.HgwUser);
        Assert.AreEqual("override.test", config.Phones.NgnDomain);
        // 改行の入った値は書かない (ほかの行を差し込ませない)
        Assert.AreEqual("NGN_NUMBER=1\n", LineLease.Format([("NGN_DOMAIN", "a\nNGN_PROXY=192.0.2.66"), ("NGN_NUMBER", "1")]));
        // LINE=hgw か NGN_LEASE_FILE が無ければ待たない
        Assert.IsNull(LineLease.Wait(Full.GetValueOrDefault, TestContext.CancellationToken));
    }

    [TestMethod]
    public void 既定の値で読む()
    {
        var config = Config.From(Full.GetValueOrDefault);
        Assert.AreEqual("http://0.0.0.0:8080", config.Urls);
        Assert.AreEqual("https://koukan.example", config.Origin);
        Assert.AreEqual("data/koukan.db", config.DbPath);
        Assert.AreEqual("https://login.example/tenant/v2.0", config.Oidc.Issuer);
        Assert.AreEqual("user", config.Oidc.Role);
        Assert.IsNull(config.Phones);
        Assert.AreEqual(TimeSpan.FromSeconds(20), config.Calls.RingTimeout);
        // イメージで書けるのは data/ だけ
        Assert.AreEqual("data/spool", config.Calls.SpoolDir);
    }

    [TestMethod]
    [DataRow("PUBLIC_URL")]
    [DataRow("OIDC_ISSUER")]
    [DataRow("OIDC_CLIENT_SECRET")]
    public void 足りなければ起動しない(string name)
    {
        var env = new Dictionary<string, string>(Full) { [name] = "" };
        var e = Assert.ThrowsExactly<InvalidOperationException>(() => Config.From(env.GetValueOrDefault));
        Assert.Contains(name, e.Message);
    }

    [TestMethod]
    [DataRow("ftp://koukan.example")]
    [DataRow("https://koukan.example/sub")]
    public void PUBLIC_URLはパスの無いhttpかhttpsだけ(string url)
    {
        var env = new Dictionary<string, string>(Full) { ["PUBLIC_URL"] = url };
        Assert.ThrowsExactly<InvalidOperationException>(() => Config.From(env.GetValueOrDefault));
    }

    static void CollectionAssertSequence(string[] expected, IReadOnlyList<string> actual) => Assert.AreEqual(string.Join(",", expected), string.Join(",", actual));

    [TestMethod]
    public void HGWは住所とユーザーとSIPの住所を揃える()
    {
        var env = new Dictionary<string, string>(Full) { ["HGW_ADDRESS"] = "192.168.1.1", ["EXTENSIONS"] = "201, 203", ["RING_SECONDS"] = "10" };
        var missing = Assert.ThrowsExactly<InvalidOperationException>(() => Config.From(env.GetValueOrDefault)).Message;
        Assert.Contains("HGW_USER", missing);
        Assert.Contains("SIP_ADDRESS", missing);
        env["HGW_USER"] = "3";
        env["SIP_ADDRESS"] = "192.168.1.5";
        var config = Config.From(env.GetValueOrDefault);
        var phones = config.Phones!;
        Assert.AreEqual("192.168.1.1", phones.HgwAddress.ToString());
        Assert.AreEqual("3", phones.HgwUser);
        Assert.AreEqual("192.168.1.1", phones.Hgw.Host);
        CollectionAssertSequence(["201", "203"], phones.Extensions);
        // 外線を許す内線は、書かなければ全部
        CollectionAssertSequence(["201", "203"], phones.OutboundExtensions);
        env["OUTBOUND_EXTENSIONS"] = "201";
        CollectionAssertSequence(["201"], Config.From(env.GetValueOrDefault).Phones!.OutboundExtensions);
        // 空なら外線を許す内線は無い
        env["OUTBOUND_EXTENSIONS"] = "";
        Assert.IsEmpty(Config.From(env.GetValueOrDefault).Phones!.OutboundExtensions);
        env.Remove("OUTBOUND_EXTENSIONS");
        Assert.AreEqual(TimeSpan.FromSeconds(10), config.Calls.RingTimeout);
        env["RING_SECONDS"] = "0";
        Assert.ThrowsExactly<InvalidOperationException>(() => Config.From(env.GetValueOrDefault));
    }

    [TestMethod]
    public void LINEがngnなら網のSIPサーバと番号とドメインを揃える()
    {
        var env = new Dictionary<string, string>(Full) { ["LINE"] = "ngn", ["HGW_ADDRESS"] = "192.168.1.1" };
        var missing = Assert.ThrowsExactly<InvalidOperationException>(() => Config.From(env.GetValueOrDefault)).Message;
        Assert.Contains("NGN_PROXY", missing);
        Assert.Contains("NGN_DOMAIN", missing);
        Assert.DoesNotContain("HGW_USER", missing);
        env["NGN_ADDRESS"] = "192.0.2.50";
        env["NGN_PROXY"] = "192.0.2.1";
        env["NGN_NUMBER"] = "0300000000";
        env["NGN_DOMAIN"] = "example.ne.jp";
        env["SIP_ADDRESS"] = "192.0.2.100";
        var phones = Config.From(env.GetValueOrDefault).Phones!;
        Assert.IsTrue(phones.Ngn);
        Assert.AreEqual(46, phones.Dscp);
        Assert.AreEqual("192.0.2.50", phones.LineAddress.ToString());
        Assert.AreEqual("192.0.2.1", phones.Hgw.Server.Address.ToString());
        Assert.AreEqual("example.ne.jp", phones.Hgw.Host);
        Assert.AreEqual("0300000000", phones.Hgw.User);
        foreach (var (name, value) in new[] { ("NGN_NUMBER", "03-0000"), ("NGN_DOMAIN", "a b"), ("LINE", "isdn") })
        {
            var bad = new Dictionary<string, string>(env) { [name] = value };
            Assert.Contains(name, Assert.ThrowsExactly<InvalidOperationException>(() => Config.From(bad.GetValueOrDefault)).Message);
        }
    }

    [TestMethod]
    public void 内線の設定()
    {
        var env = new Dictionary<string, string>(Full) { ["HGW_ADDRESS"] = "192.168.1.1", ["HGW_USER"] = "3", ["SIP_ADDRESS"] = "192.168.1.5" };
        var phones = Config.From(env.GetValueOrDefault).Phones!;
        Assert.AreEqual("192.168.1.5", phones.LocalAddress.ToString());
        Assert.IsNull(phones.ExternalAddress);
        Assert.AreEqual((10000, 10039), phones.RtpPorts);
        Assert.AreEqual("201,202,203,204", string.Join(",", phones.Extensions));
        env["SIP_EXTERNAL_ADDRESS"] = "203.0.113.10";
        env["RTP_PORTS"] = "20000-20009";
        phones = Config.From(env.GetValueOrDefault).Phones!;
        Assert.AreEqual("203.0.113.10", phones.ExternalAddress!.ToString());
        Assert.AreEqual((20000, 20009), phones.RtpPorts);
        foreach (var (name, value) in new[] { ("RTP_PORTS", "10001-10039"), ("RTP_PORTS", "10000"), ("RTP_PORTS", "10000-10001"), ("SIP_ADDRESS", "koukan.local"),
            ("HGW_ADDRESS", "hgw.local"), ("EXTENSIONS", "201,abc"), ("EXTENSIONS", "201,110"), ("OUTBOUND_EXTENSIONS", "0") })
        {
            var bad = new Dictionary<string, string>(env) { [name] = value };
            Assert.Contains(name, Assert.ThrowsExactly<InvalidOperationException>(() => Config.From(bad.GetValueOrDefault)).Message);
        }
    }
}
