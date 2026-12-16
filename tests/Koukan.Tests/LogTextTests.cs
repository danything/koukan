namespace Koukan.Tests;

/// <summary>ログに出す前に外の文字から改行と制御文字を消す</summary>
[TestClass]
public sealed class LogTextTests
{
    [TestMethod]
    public void 改行と制御文字を逃がす()
    {
        Assert.AreEqual("a\\u000d\\u000ab\\u001bc\\u2028d\\u202ee", LogText.Safe("a\r\nb\u001bc\u2028d\u202ee"));
    }

    [TestMethod]
    public void 普通の文字と絵文字はそのまま()
    {
        Assert.AreEqual("着信 abc@例.jp 😀", LogText.Safe("着信 abc@例.jp 😀"));
        Assert.AreEqual("", LogText.Safe(null));
    }
}
