namespace Koukan.Tests;

[TestClass]
public sealed class SystemRequirementsTests
{
    [TestMethod]
    [DataRow(16303428, "max\n")]
    [DataRow(16303428, "1610612736\n")]
    [DataRow(1572864, "max\n")]
    public void メモリが足りれば通す(int totalKb, string limit) =>
        SystemRequirements.CheckMemory($"MemTotal:       {totalKb} kB\nMemFree:          100 kB\n", limit);

    [TestMethod]
    [DataRow(524288, "max\n")]
    [DataRow(524288, "1610612736\n")]
    [DataRow(16303428, "536870912\n")]
    public void 機械かコンテナの上限のメモリが足りなければ理由を出して止まる(int totalKb, string limit)
    {
        var ex = Assert.ThrowsExactly<InvalidOperationException>(() =>
            SystemRequirements.CheckMemory($"MemTotal:       {totalKb} kB\nMemFree:          100 kB\n", limit));
        Assert.Contains("512 MiB", ex.Message);
    }
}
