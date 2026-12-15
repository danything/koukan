namespace Koukan.Media.Rtp.Tests;

[TestClass]
public sealed class DtmfEventTests
{
    [TestMethod]
    public void RFC4733の番号()
    {
        Assert.AreEqual(0, DtmfEvent.ToEventCode('0'));
        Assert.AreEqual(10, DtmfEvent.ToEventCode('*'));
        Assert.AreEqual(11, DtmfEvent.ToEventCode('#'));
        Assert.AreEqual(15, DtmfEvent.ToEventCode('d'));
        Assert.IsNull(DtmfEvent.ToEventCode('x'));
        Assert.AreEqual('#', DtmfEvent.FromEventCode(11));
        Assert.IsNull(DtmfEvent.FromEventCode(16));
    }
}
