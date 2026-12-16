namespace Koukan.Fax.Tests;

/// <summary>spandsp を読む (Dockerfile の test の段で流す)</summary>
[TestClass]
public sealed class T30Tests
{
    [TestMethod]
    public void 完了コードの説明()
    {
        Assert.AreEqual("OK", T30.Describe(0));
    }
}
