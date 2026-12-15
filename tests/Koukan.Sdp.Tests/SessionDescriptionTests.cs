namespace Koukan.Sdp.Tests;

[TestClass]
public sealed class SessionDescriptionTests
{
    [TestMethod]
    public void rtpmapは音の数が1なら書かない()
    {
        Assert.AreEqual("opus/48000/2", new PayloadFormat(111, "opus", 48000, 2).Rtpmap);
        Assert.AreEqual("telephone-event/8000", new PayloadFormat(101, "telephone-event", 8000, Fmtp: "0-16").Rtpmap);
    }
}
