using Koukan.Calls;

namespace Koukan.Tests;

/// <summary>留守電の音 (外部メディアの WebSocket) と μ-law</summary>
[TestClass]
public sealed class VoicemailMediaTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Ct => TestContext.CancellationToken;

    [TestMethod]
    public void μlawを行き来できる()
    {
        foreach (short pcm in new short[] { 0, 1000, -1000, 8000, -8000, 32000, -32000 })
        {
            var back = Ulaw.Decode(Ulaw.Encode(pcm));
            // μ-law は大きい値ほど粗い (段の幅の半分まで)
            Assert.IsLessThanOrEqualTo(Math.Max(8, Math.Abs((int)pcm) / 16), Math.Abs(back - pcm), $"{pcm} → {back}");
        }
        Assert.AreEqual(0, Ulaw.Decode(Ulaw.Silence));
        Assert.HasCount(4000, Ulaw.Beep());
    }

    async Task<(FakeAri Ari, VoicemailMedia Media, Temp Temp)> ConnectAsync(int maxSeconds, TimeSpan silence, string wav = "v.wav")
    {
        var ari = await FakeAri.StartAsync(Ct);
        var temp = new Temp();
        var media = await VoicemailMedia.ConnectAsync(new Uri(ari.Url.Replace("http", "ws", StringComparison.Ordinal) + "/media/conn1"), new byte[320], temp.Path(wav), maxSeconds, silence, TimeSpan.FromSeconds(5), Ct);
        await ari.WaitMediaConnectedAsync(Ct);
        media.Start();
        await ari.SendMediaEventAsync("""{"event":"MEDIA_MARK_PROCESSED","correlation_id":"greeting"}""", Ct);
        return (ari, media, temp);
    }

    [TestMethod]
    public async Task 無音が続いたら録り終える()
    {
        var (ari, media, temp) = await ConnectAsync(180, TimeSpan.FromMilliseconds(100));
        await using (ari)
        using (temp)
        {
            await ari.SendMediaAudioAsync(new byte[160], Ct);
            for (var i = 0; i < 5; i++) await ari.SendMediaAudioAsync(Enumerable.Repeat(Ulaw.Silence, 160).ToArray(), Ct);
            await media.Ended.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            await media.DisposeAsync();
            Assert.AreEqual(44 + 6 * 320, new FileInfo(temp.Path("v.wav")).Length);
        }
    }

    [TestMethod]
    public async Task 長さの上限で録り終える()
    {
        var (ari, media, temp) = await ConnectAsync(1, TimeSpan.FromSeconds(10));
        await using (ari)
        using (temp)
        {
            for (var i = 0; i < 60; i++) await ari.SendMediaAudioAsync(new byte[160], Ct);
            await media.Ended.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            await media.DisposeAsync();
            // 1 秒 (8000 標本) で切る
            Assert.AreEqual(44 + 8000 * 2, new FileInfo(temp.Path("v.wav")).Length);
        }
    }

    [TestMethod]
    public async Task WAVを書けなければ録り終えて例外を残す()
    {
        // 置き場のフォルダの名前がファイルなので、WAV を作れない
        var (ari, media, temp) = await ConnectAsync(180, TimeSpan.FromSeconds(10), "file/v.wav");
        await using (ari)
        using (temp)
        {
            await File.WriteAllTextAsync(temp.Path("file"), "", Ct);
            await ari.SendMediaAudioAsync(new byte[160], Ct);
            await media.Ended.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            await media.DisposeAsync();
            Assert.IsInstanceOfType<IOException>(media.Error);
        }
    }

    [TestMethod]
    public async Task MEDIA_XOFFの間は送らない()
    {
        var ari = await FakeAri.StartAsync(Ct);
        await using (ari)
        using (var temp = new Temp())
        {
            var media = await VoicemailMedia.ConnectAsync(new Uri(ari.Url.Replace("http", "ws", StringComparison.Ordinal) + "/media/conn1"), new byte[16000], temp.Path("v.wav"), 180, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5), Ct);
            await ari.WaitMediaConnectedAsync(Ct);
            await ari.SendMediaEventAsync("""{"event":"MEDIA_XOFF"}""", Ct);
            await Task.Delay(100, Ct);
            media.Start();
            await Task.Delay(300, Ct);
            Assert.AreEqual(0, ari.MediaAudioLength);
            await ari.SendMediaEventAsync("""{"event":"MEDIA_XON"}""", Ct);
            for (var i = 0; i < 200 && !ari.MediaCommands.Any(); i++) await Task.Delay(25, Ct);
            Assert.AreEqual(20000, ari.MediaAudioLength);
            await media.DisposeAsync();
        }
    }
}
