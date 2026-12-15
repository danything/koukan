namespace Koukan.Sip.Tests;

[TestClass]
public sealed class SipHeadersTests
{
    [TestMethod]
    public void 短い形と大文字小文字をそろえる()
    {
        var h = new SipHeaders();
        h.Add("i", "abc@host");
        h.Add("v", "SIP/2.0/UDP a");
        h.Add("Via", "SIP/2.0/UDP b");
        Assert.AreEqual("abc@host", h.Get("call-id"));
        Assert.AreSequenceEqual(new[] { "SIP/2.0/UDP a", "SIP/2.0/UDP b" }, h.GetAll("VIA").ToArray());
        h.Set("v", "SIP/2.0/UDP c");
        Assert.AreSequenceEqual(new[] { "SIP/2.0/UDP c" }, h.GetAll("Via").ToArray());
        h.Remove("Call-ID");
        Assert.IsNull(h.Get("i"));
    }
}
