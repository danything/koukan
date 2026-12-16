using Koukan.Ari;
using Koukan.Calls;
using Koukan.Codecs;
using Koukan.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Koukan.Tests;

/// <summary>着信の流れを、偽の Asterisk (ARI) を相手に通す</summary>
[TestClass]
public sealed class CallFlowTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Ct => TestContext.CancellationToken;

    sealed class Rig : IAsyncDisposable
    {
        public required FakeAri Ari { get; init; }
        public required AppHost Host { get; init; }
        public CallLog Log => Host.App.Services.GetRequiredService<CallLog>();
        public string Spool => Host.Config.Calls.SpoolDir;
        public List<Call> Completed { get; } = [];

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            await Ari.DisposeAsync();
        }
    }

    /// <summary>留守電の案内 (μ-law で 0.3 秒)</summary>
    const int GreetingBytes = 2400;

    async Task<Rig> StartAsync(TimeSpan? ring = null, int voicemailMaxSeconds = 180, Action<FakeAri>? setup = null)
    {
        var ari = await FakeAri.StartAsync(Ct);
        setup?.Invoke(ari);
        var host = await AppHost.StartAsync(Ct, c => c with
        {
            Ari = new AriConfig(new Uri(ari.Url + "/"), "ari", "secret", "koukan"),
            Calls = c.Calls with
            {
                RingTimeout = ring ?? TimeSpan.FromSeconds(30),
                Greeting = Path.Combine(c.Calls.SpoolDir, "greeting.ulaw"),
                VoicemailMaxSeconds = voicemailMaxSeconds,
            },
        });
        Directory.CreateDirectory(host.Config.Calls.SpoolDir);
        await File.WriteAllBytesAsync(host.Config.Calls.Greeting, Enumerable.Repeat((byte)0x10, GreetingBytes).ToArray(), Ct);
        var rig = new Rig { Ari = ari, Host = host };
        host.App.Services.GetRequiredService<CallFlow>().Completed += call =>
        {
            lock (rig.Completed) rig.Completed.Add(call);
            return Task.CompletedTask;
        };
        await ari.WaitConnectedAsync(Ct);
        return rig;
    }

    static string Incoming(string id = "in1") =>
        """{"type":"StasisStart","application":"koukan","args":["incoming"],"channel":{"id":"@id","name":"PJSIP/hgw-00000001","state":"Ring","caller":{"name":"ヤマダ","number":"0312345678"},"dialplan":{"context":"from-hgw","exten":"s","priority":1}}}""".Replace("@id", id, StringComparison.Ordinal);

    static string Event(string type, string id, string exten = "s") =>
        """{"type":"@type","channel":{"id":"@id","state":"Up","dialplan":{"context":"from-hgw","exten":"@exten","priority":1}}}""".Replace("@type", type, StringComparison.Ordinal).Replace("@id", id, StringComparison.Ordinal).Replace("@exten", exten, StringComparison.Ordinal);

    static async Task<Call> WaitOutcomeAsync(Rig rig, string outcome, CancellationToken ct)
    {
        for (var i = 0; i < 200; i++)
        {
            if (rig.Log.Get("in1") is { } call && call.Outcome == outcome && (outcome == Outcomes.FaxReceiving || call.EndedAt is not null)) return call;
            await Task.Delay(25, ct);
        }
        throw new AssertFailedException($"着信が {outcome} になりませんでした: {rig.Log.Get("in1")?.Outcome}");
    }

    [TestMethod]
    public async Task 最初に出た内線とつなぎほかの内線を切る()
    {
        await using var rig = await StartAsync();
        await rig.Ari.SendAsync(Incoming(), Ct);
        await rig.Ari.WaitForAsync("POST /channels/in1/ring", Ct);
        await rig.Ari.WaitForAsync("POST /channels?endpoint=PJSIP%2F201%40koukan&app=koukan&appArgs=dial%2Cin1&callerId=%22%E3%83%A4%E3%83%9E%E3%83%80%22%20%3C0312345678%3E", Ct);
        await rig.Ari.WaitForAsync("POST /channels?endpoint=PJSIP%2F202", Ct);

        await rig.Ari.SendAsync("""{"type":"StasisStart","args":["dial","in1"],"channel":{"id":"leg-202","state":"Up"}}""", Ct);
        await rig.Ari.WaitForAsync("POST /bridges/b1/addChannel?channel=in1%2Cleg-202", Ct);
        Assert.Contains("DELETE /channels/leg-201", rig.Ari.Requests);
        Assert.Contains("POST /channels/in1/answer", rig.Ari.Requests);
        // つなぎ終えてから応答にするので、待つ
        await WaitAsync(() => rig.Log.Get("in1")?.AnsweredBy == "202", "202 が応答");

        // 内線が切ったら外線も切り、着信が無くなったら bridge を片付ける
        await rig.Ari.SendAsync(Event("ChannelDestroyed", "leg-202"), Ct);
        await rig.Ari.WaitForAsync("DELETE /channels/in1", Ct);
        await rig.Ari.SendAsync(Event("ChannelDestroyed", "in1"), Ct);
        await rig.Ari.WaitForAsync("DELETE /bridges/b1", Ct);
        var call = await WaitOutcomeAsync(rig, Outcomes.Answered, Ct);
        Assert.AreEqual("0312345678", call.Number);
        Assert.AreEqual("ヤマダ", call.Name);
    }

    [TestMethod]
    public async Task 内線とつなぐARIが失敗したら両方を切って不在にする()
    {
        await using var rig = await StartAsync();
        rig.Ari.Failing["POST /bridges"] = true;
        await rig.Ari.SendAsync(Incoming(), Ct);
        await rig.Ari.WaitForAsync("POST /channels?endpoint=PJSIP%2F202", Ct);
        await rig.Ari.SendAsync("""{"type":"StasisStart","args":["dial","in1"],"channel":{"id":"leg-202","state":"Up"}}""", Ct);
        await rig.Ari.WaitForAsync("DELETE /channels/leg-202", Ct);
        await rig.Ari.WaitForAsync("DELETE /channels/in1", Ct);
        Assert.AreEqual(Outcomes.Ringing, rig.Log.Get("in1")!.Outcome);

        await rig.Ari.SendAsync(Event("ChannelDestroyed", "leg-202"), Ct);
        await rig.Ari.SendAsync(Event("ChannelDestroyed", "in1"), Ct);
        var call = await WaitOutcomeAsync(rig, Outcomes.Missed, Ct);
        Assert.IsNull(call.AnsweredBy);
    }

    [TestMethod]
    public async Task 遅れて出た内線は切る()
    {
        await using var rig = await StartAsync();
        await rig.Ari.SendAsync(Incoming(), Ct);
        await rig.Ari.WaitForAsync("POST /channels?endpoint=PJSIP%2F202", Ct);
        await rig.Ari.SendAsync("""{"type":"StasisStart","args":["dial","in1"],"channel":{"id":"leg-201"}}""", Ct);
        await rig.Ari.SendAsync("""{"type":"StasisStart","args":["dial","in1"],"channel":{"id":"leg-202"}}""", Ct);
        await rig.Ari.WaitForAsync("DELETE /channels/leg-202", Ct);
        await WaitAsync(() => rig.Log.Get("in1")?.AnsweredBy == "201", "201 が応答");
    }

    [TestMethod]
    public async Task 誰も出なければ案内を流してから録る()
    {
        await using var rig = await StartAsync(TimeSpan.FromMilliseconds(100));
        await rig.Ari.SendAsync(Incoming(), Ct);
        await rig.Ari.WaitForAsync("POST /channels/externalMedia?app=koukan&data=media%2Cin1&external_host=INCOMING&transport=websocket&encapsulation=none&connection_type=server&format=ulaw&transport_data=f%28json%29", Ct);
        await rig.Ari.WaitMediaConnectedAsync(Ct);
        Assert.Contains("POST /channels/in1/answer", rig.Ari.Requests);

        // Asterisk が出て Stasis に入ったら、着信と同じ bridge に入れてから案内を流す
        await rig.Ari.SendAsync("""{"type":"StasisStart","args":["media","in1"],"channel":{"id":"media-1","state":"Up"}}""", Ct);
        await rig.Ari.WaitForAsync("POST /bridges/b1/addChannel?channel=in1%2Cmedia-1", Ct);
        await WaitAsync(() => rig.Ari.MediaCommands.Any(c => c.Contains("MARK_MEDIA", StringComparison.Ordinal)), "MARK_MEDIA");
        // 案内とピー (0.5 秒) を 20 ms の倍数に埋めて送る
        Assert.AreEqual((GreetingBytes + 4000 + 159) / 160 * 160, rig.Ari.MediaAudioLength);

        // 流し終えてから届いた音を録り、# で終えて着信を切る
        await rig.Ari.SendMediaAudioAsync(new byte[160], Ct);
        await rig.Ari.SendMediaEventAsync("""{"event":"MEDIA_MARK_PROCESSED","channel_id":"media-1","correlation_id":"greeting"}""", Ct);
        for (var i = 0; i < 60; i++) await rig.Ari.SendMediaAudioAsync(new byte[160], Ct);
        await rig.Ari.SendMediaEventAsync("""{"event":"DTMF_END","channel_id":"media-1","digit":"#"}""", Ct);
        await rig.Ari.WaitForAsync("DELETE /channels/in1", Ct);

        rig.Ari.Gone["in1"] = true;
        await rig.Ari.SendAsync(Event("StasisEnd", "in1"), Ct);
        await rig.Ari.WaitForAsync("DELETE /channels/media-1", Ct);
        await rig.Ari.SendAsync(Event("ChannelDestroyed", "in1"), Ct);
        var call = await WaitOutcomeAsync(rig, Outcomes.Voicemail, Ct);
        var wav = await File.ReadAllBytesAsync(Path.Combine(rig.Spool, "voicemail", "in1.wav"), Ct);
        // 60 フレーム (1.2 秒) だけ。案内の間の音は録らない
        Assert.HasCount(44 + 60 * 160 * 2, wav);
        Assert.AreEqual(60 * 160 * 2, BitConverter.ToInt32(wav, 40));
        Assert.AreEqual(Ulaw.Decode(0), BitConverter.ToInt16(wav, 44));
        Assert.AreEqual("voicemail/in1.wav", call.File);
    }

    [TestMethod]
    public async Task 外部メディアが作れなければ切って不在にする()
    {
        await using var rig = await StartAsync(TimeSpan.FromMilliseconds(100));
        rig.Ari.Failing["POST /channels/externalMedia"] = true;
        await rig.Ari.SendAsync(Incoming(), Ct);
        await rig.Ari.WaitForAsync("DELETE /channels/in1", Ct);
        rig.Ari.Gone["in1"] = true;
        await rig.Ari.SendAsync(Event("ChannelDestroyed", "in1"), Ct);
        await WaitOutcomeAsync(rig, Outcomes.Missed, Ct);
    }

    [TestMethod]
    public async Task 外部メディアをbridgeに入れられなければ切って不在にする()
    {
        await using var rig = await StartAsync(TimeSpan.FromMilliseconds(100));
        rig.Ari.Failing["POST /bridges"] = true;
        await rig.Ari.SendAsync(Incoming(), Ct);
        await rig.Ari.WaitMediaConnectedAsync(Ct);
        await rig.Ari.SendAsync("""{"type":"StasisStart","args":["media","in1"],"channel":{"id":"media-1","state":"Up"}}""", Ct);
        await rig.Ari.WaitForAsync("DELETE /channels/media-1", Ct);
        await rig.Ari.WaitForAsync("DELETE /channels/in1", Ct);
        rig.Ari.Gone["in1"] = true;
        await rig.Ari.SendAsync(Event("ChannelDestroyed", "in1"), Ct);
        await WaitOutcomeAsync(rig, Outcomes.Missed, Ct);
        Assert.AreEqual(0, rig.Ari.MediaAudioLength);
    }

    [TestMethod]
    public async Task 案内の間に切れたら不在着信()
    {
        await using var rig = await StartAsync(TimeSpan.FromMilliseconds(100));
        await rig.Ari.SendAsync(Incoming(), Ct);
        await rig.Ari.WaitMediaConnectedAsync(Ct);
        await rig.Ari.SendAsync("""{"type":"StasisStart","args":["media","in1"],"channel":{"id":"media-1","state":"Up"}}""", Ct);
        await rig.Ari.WaitForAsync("POST /bridges/b1/addChannel", Ct);
        rig.Ari.Gone["in1"] = true;
        await rig.Ari.SendAsync(Event("StasisEnd", "in1"), Ct);
        await rig.Ari.SendAsync(Event("ChannelDestroyed", "in1"), Ct);
        var call = await WaitOutcomeAsync(rig, Outcomes.Missed, Ct);
        Assert.IsNull(call.File);
        Assert.IsFalse(File.Exists(Path.Combine(rig.Spool, "voicemail", "in1.wav")));
    }

    async Task WaitAsync(Func<bool> condition, string what)
    {
        for (var i = 0; i < 200; i++)
        {
            if (condition()) return;
            await Task.Delay(25, Ct);
        }
        Assert.Fail($"{what} になりませんでした");
    }

    [TestMethod]
    public async Task FAXはdialplanで受け終わるのを待つ()
    {
        await using var rig = await StartAsync(TimeSpan.FromMilliseconds(100));
        await rig.Ari.SendAsync(Incoming(), Ct);
        await rig.Ari.WaitForAsync("POST /channels/externalMedia", Ct);
        // Asterisk が FAX の音を聞き分け、dialplan の fax へ移した
        await rig.Ari.SendAsync(Event("StasisEnd", "in1", exten: "fax"), Ct);
        await WaitOutcomeAsync(rig, Outcomes.FaxReceiving, Ct);
        await rig.Ari.WaitForAsync("GET /channels/in1", Ct);

        Directory.CreateDirectory(Path.Combine(rig.Spool, "fax"));
        await File.WriteAllBytesAsync(Path.Combine(rig.Spool, "fax", "in1.tif"), new byte[100], Ct);
        rig.Ari.Gone["in1"] = true;
        var call = await WaitOutcomeAsync(rig, Outcomes.Fax, Ct);
        Assert.AreEqual("fax/in1.tif", call.File);
        await WaitCompletedAsync(rig);
    }

    [TestMethod]
    public async Task 内線が出た後のFAXも受けて内線を切る()
    {
        await using var rig = await StartAsync();
        await rig.Ari.SendAsync(Incoming(), Ct);
        await rig.Ari.WaitForAsync("POST /channels?endpoint=PJSIP%2F202", Ct);
        await rig.Ari.SendAsync("""{"type":"StasisStart","args":["dial","in1"],"channel":{"id":"leg-202","state":"Up"}}""", Ct);
        await WaitAsync(() => rig.Log.Get("in1")?.AnsweredBy == "202", "202 が応答");

        await rig.Ari.SendAsync(Event("StasisEnd", "in1", exten: "fax"), Ct);
        await rig.Ari.WaitForAsync("DELETE /channels/leg-202", Ct);
        await WaitOutcomeAsync(rig, Outcomes.FaxReceiving, Ct);
        // 内線が無くなっても、FAX を受けている着信は切らない
        await rig.Ari.SendAsync(Event("ChannelDestroyed", "leg-202"), Ct);

        Directory.CreateDirectory(Path.Combine(rig.Spool, "fax"));
        await File.WriteAllBytesAsync(Path.Combine(rig.Spool, "fax", "in1.tif"), new byte[100], Ct);
        rig.Ari.Gone["in1"] = true;
        await WaitOutcomeAsync(rig, Outcomes.Fax, Ct);
        Assert.DoesNotContain("DELETE /channels/in1", rig.Ari.Requests);
    }

    [TestMethod]
    public async Task 留守電で相手の音が止まっても時間で切る()
    {
        // 案内 0.3 秒・ピーと準備の分 2 秒・録る 1 秒
        await using var rig = await StartAsync(TimeSpan.FromMilliseconds(100), voicemailMaxSeconds: 1);
        await rig.Ari.SendAsync(Incoming(), Ct);
        await rig.Ari.WaitMediaConnectedAsync(Ct);
        await rig.Ari.SendAsync("""{"type":"StasisStart","args":["media","in1"],"channel":{"id":"media-1","state":"Up"}}""", Ct);
        await rig.Ari.SendMediaEventAsync("""{"event":"MEDIA_MARK_PROCESSED","channel_id":"media-1","correlation_id":"greeting"}""", Ct);
        // 音は届かない (相手の RTP が止まった)
        await rig.Ari.WaitForAsync("DELETE /channels/in1", Ct);
    }

    [TestMethod]
    public async Task 内線を呼べなければ待たずに留守電()
    {
        await using var rig = await StartAsync();
        rig.Ari.Unreachable["PJSIP/201@koukan"] = true;
        await rig.Ari.SendAsync(Incoming(), Ct);
        await rig.Ari.WaitForAsync("POST /channels?endpoint=PJSIP%2F202", Ct);
        // 202 は呼べたが断った (話し中・登録なし)
        await rig.Ari.SendAsync(Event("ChannelDestroyed", "leg-202"), Ct);
        await rig.Ari.WaitForAsync("POST /channels/externalMedia", Ct);
    }

    [TestMethod]
    public async Task 緊急通報の後は留守電に回さず相手が切るまで呼び直す()
    {
        await using var rig = await StartAsync(TimeSpan.FromMilliseconds(100));
        await rig.Ari.SendAsync(Incoming().Replace("""["incoming"]""", """["incoming","emergency=1"]""", StringComparison.Ordinal), Ct);
        await rig.Ari.WaitForAsync("POST /channels?endpoint=PJSIP%2F202", Ct);
        Assert.IsTrue(rig.Ari.Requests.Where(r => r.StartsWith("POST /channels?", StringComparison.Ordinal)).All(r => r.EndsWith("&timeout=-1", StringComparison.Ordinal)));

        // 鳴らす時間を過ぎても、全部の内線が断っても、留守電にしない。少し待って呼び直す
        foreach (var leg in new[] { "leg-201", "leg-202" }) await rig.Ari.SendAsync(Event("ChannelDestroyed", leg), Ct);
        await WaitRequestCountAsync(rig, "POST /channels?endpoint=PJSIP%2F201", 2);
        Assert.DoesNotContain("POST /channels/in1/answer", rig.Ari.Requests);

        await rig.Ari.SendAsync(Event("ChannelDestroyed", "in1"), Ct);
        await WaitOutcomeAsync(rig, Outcomes.Missed, Ct);
    }

    [TestMethod]
    public async Task 緊急通報の後も内線が出たらつなぐ()
    {
        await using var rig = await StartAsync(TimeSpan.FromMilliseconds(100));
        await rig.Ari.SendAsync(Incoming().Replace("""["incoming"]""", """["incoming","emergency=1"]""", StringComparison.Ordinal), Ct);
        await rig.Ari.WaitForAsync("POST /channels?endpoint=PJSIP%2F202", Ct);
        await rig.Ari.SendAsync("""{"type":"StasisStart","args":["dial","in1"],"channel":{"id":"leg-201","state":"Up"}}""", Ct);
        await rig.Ari.WaitForAsync("POST /bridges/b1/addChannel?channel=in1%2Cleg-201", Ct);
        await WaitAsync(() => rig.Log.Get("in1")?.AnsweredBy == "201", "201 が応答");
        Assert.Contains("DELETE /channels/leg-202", rig.Ari.Requests);
    }

    [TestMethod]
    public async Task 緊急通報の後でなければ時間で留守電に回す()
    {
        await using var rig = await StartAsync(TimeSpan.FromMilliseconds(100));
        await rig.Ari.SendAsync(Incoming().Replace("""["incoming"]""", """["incoming","emergency=0"]""", StringComparison.Ordinal), Ct);
        await rig.Ari.WaitForAsync("POST /channels/externalMedia", Ct);
    }

    async Task WaitRequestCountAsync(Rig rig, string request, int count)
    {
        for (var i = 0; i < 400; i++)
        {
            if (rig.Ari.Requests.Count(r => r.StartsWith(request, StringComparison.Ordinal)) >= count) return;
            await Task.Delay(25, Ct);
        }
        Assert.Fail($"{request} が {count} 回届きませんでした");
    }

    [TestMethod]
    public async Task 鳴っている間に相手が切ったら内線も切る()
    {
        await using var rig = await StartAsync();
        await rig.Ari.SendAsync(Incoming(), Ct);
        await rig.Ari.WaitForAsync("POST /channels?endpoint=PJSIP%2F202", Ct);
        await rig.Ari.SendAsync(Event("StasisEnd", "in1"), Ct);
        await rig.Ari.SendAsync(Event("ChannelDestroyed", "in1"), Ct);
        await rig.Ari.WaitForAsync("DELETE /channels/leg-202", Ct);
        Assert.Contains("DELETE /channels/leg-201", rig.Ari.Requests);
        await WaitOutcomeAsync(rig, Outcomes.Missed, Ct);
    }

    [TestMethod]
    public async Task WebSocketが切れたらつなぎ直す()
    {
        await using var rig = await StartAsync();
        await rig.Ari.DropAsync(Ct);
        await rig.Ari.WaitConnectedAsync(Ct);
        await rig.Ari.SendAsync(Incoming(), Ct);
        await rig.Ari.WaitForAsync("POST /channels/in1/ring", Ct);
    }

    [TestMethod]
    public async Task ARIの指図が失敗しても次の着信を扱う()
    {
        await using var rig = await StartAsync();
        rig.Ari.Failing["POST /channels/in1/ring"] = true;
        await rig.Ari.SendAsync(Incoming(), Ct);
        // 呼び出し音が失敗しても内線は呼ぶ
        await rig.Ari.WaitForAsync("POST /channels?endpoint=PJSIP%2F202%40koukan&app=koukan&appArgs=dial%2Cin1", Ct);
        await rig.Ari.SendAsync(Incoming("in2"), Ct);
        await rig.Ari.WaitForAsync("POST /channels/in2/ring", Ct);
    }

    [TestMethod]
    public async Task 起動したら前のkoukanが残した鳴っているchannelを切る()
    {
        await using var rig = await StartAsync(setup: ari =>
        {
            ari.AppChannels = ["ringing", "talking"];
            ari.States["ringing"] = "Ring";
            ari.States["talking"] = "Up";
        });
        // WebSocket につなぐ前に切り終えている
        Assert.Contains("DELETE /channels/ringing", rig.Ari.Requests);
        Assert.DoesNotContain("DELETE /channels/talking", rig.Ari.Requests);
    }

    [TestMethod]
    public async Task つなぎ直したときの確かめ直しが失敗したらやり直す()
    {
        await using var rig = await StartAsync();
        await rig.Ari.SendAsync(Incoming().Replace("""["incoming"]""", """["incoming","emergency=1"]""", StringComparison.Ordinal), Ct);
        await rig.Ari.WaitForAsync("POST /channels?endpoint=PJSIP%2F202", Ct);
        rig.Ari.Gone["leg-201"] = true;
        rig.Ari.Gone["leg-202"] = true;
        rig.Ari.Failing["GET /channels/in1"] = true;
        await rig.Ari.DropAsync(Ct);
        await rig.Ari.WaitConnectedAsync(Ct);
        await rig.Ari.WaitForAsync("GET /channels/in1", Ct);
        rig.Ari.Failing.TryRemove("GET /channels/in1", out _);
        await WaitRequestCountAsync(rig, "POST /channels?endpoint=PJSIP%2F201", 2);
    }

    [TestMethod]
    public async Task つなぎ直したら切れている間にFAXへ移った着信の内線を切る()
    {
        await using var rig = await StartAsync();
        await rig.Ari.SendAsync(Incoming().Replace("""["incoming"]""", """["incoming","emergency=1"]""", StringComparison.Ordinal), Ct);
        await rig.Ari.WaitForAsync("POST /channels?endpoint=PJSIP%2F202", Ct);
        rig.Ari.Extens["in1"] = "fax";
        await rig.Ari.DropAsync(Ct);
        await rig.Ari.WaitConnectedAsync(Ct);
        await rig.Ari.WaitForAsync("DELETE /channels/leg-202", Ct);
        Assert.Contains("DELETE /channels/leg-201", rig.Ari.Requests);
        await WaitOutcomeAsync(rig, Outcomes.FaxReceiving, Ct);
    }

    [TestMethod]
    public async Task つなぎ直したら切れている間に出た内線とつなぐ()
    {
        await using var rig = await StartAsync();
        await rig.Ari.SendAsync(Incoming(), Ct);
        await rig.Ari.WaitForAsync("POST /channels?endpoint=PJSIP%2F202", Ct);
        rig.Ari.States["leg-201"] = "Up";
        await rig.Ari.DropAsync(Ct);
        await rig.Ari.WaitConnectedAsync(Ct);
        await rig.Ari.WaitForAsync("POST /bridges/b1/addChannel?channel=in1%2Cleg-201", Ct);
        Assert.Contains("DELETE /channels/leg-202", rig.Ari.Requests);
    }

    [TestMethod]
    public async Task つなぎ直したら切れている間に断った内線を片付ける()
    {
        await using var rig = await StartAsync();
        await rig.Ari.SendAsync(Incoming().Replace("""["incoming"]""", """["incoming","emergency=1"]""", StringComparison.Ordinal), Ct);
        await rig.Ari.WaitForAsync("POST /channels?endpoint=PJSIP%2F202", Ct);
        rig.Ari.Gone["leg-201"] = true;
        rig.Ari.Gone["leg-202"] = true;
        await rig.Ari.DropAsync(Ct);
        await rig.Ari.WaitConnectedAsync(Ct);
        // 緊急通報の後なので呼び直す
        await WaitRequestCountAsync(rig, "POST /channels?endpoint=PJSIP%2F201", 2);
    }

    [TestMethod]
    public async Task 緊急通報の後は内線とつなげなくても着信を切らずに呼び直す()
    {
        await using var rig = await StartAsync();
        rig.Ari.Failing["POST /bridges/b1/addChannel"] = true;
        await rig.Ari.SendAsync(Incoming().Replace("""["incoming"]""", """["incoming","emergency=1"]""", StringComparison.Ordinal), Ct);
        await rig.Ari.WaitForAsync("POST /channels?endpoint=PJSIP%2F202", Ct);
        await rig.Ari.SendAsync("""{"type":"StasisStart","args":["dial","in1"],"channel":{"id":"leg-201","state":"Up"}}""", Ct);
        await rig.Ari.WaitForAsync("DELETE /channels/leg-201", Ct);
        await WaitRequestCountAsync(rig, "POST /channels?endpoint=PJSIP%2F201", 2);
        Assert.DoesNotContain("DELETE /channels/in1", rig.Ari.Requests);
    }

    [TestMethod]
    public async Task つなぎ直したら切れている間に終わった着信を片付ける()
    {
        await using var rig = await StartAsync();
        await rig.Ari.SendAsync(Incoming(), Ct);
        await rig.Ari.WaitForAsync("POST /channels?endpoint=PJSIP%2F202", Ct);
        rig.Ari.Gone["in1"] = true;
        await rig.Ari.DropAsync(Ct);
        await rig.Ari.WaitConnectedAsync(Ct);
        await WaitOutcomeAsync(rig, Outcomes.Missed, Ct);
        // 履歴を閉じてから片付けるので、待つ
        await rig.Ari.WaitForAsync("DELETE /channels/leg-201", Ct);
    }

    [TestMethod]
    public async Task channelを確かめるのに失敗しても見張りを続ける()
    {
        await using var rig = await StartAsync();
        rig.Ari.Failing["GET /channels/in1"] = true;
        await rig.Ari.SendAsync(Incoming(), Ct);
        await rig.Ari.WaitForAsync("POST /channels?endpoint=PJSIP%2F202", Ct);
        await rig.Ari.SendAsync(Event("StasisEnd", "in1"), Ct);
        await rig.Ari.WaitForAsync("GET /channels/in1", Ct);
        rig.Ari.Failing.TryRemove("GET /channels/in1", out _);
        rig.Ari.Gone["in1"] = true;
        await WaitOutcomeAsync(rig, Outcomes.Missed, Ct);
    }

    [TestMethod]
    public async Task 片付けのARIが失敗しても履歴を閉じる()
    {
        await using var rig = await StartAsync();
        rig.Ari.Failing["DELETE /channels/leg-"] = true;
        await rig.Ari.SendAsync(Incoming(), Ct);
        await rig.Ari.WaitForAsync("POST /channels?endpoint=PJSIP%2F202", Ct);
        await rig.Ari.SendAsync(Event("ChannelDestroyed", "in1"), Ct);
        await WaitOutcomeAsync(rig, Outcomes.Missed, Ct);
    }

    [TestMethod]
    public void ARIのイベントを読む()
    {
        var e = AriJson.Event("""{"type":"StasisStart","timestamp":"2026-12-15T10:00:00.000+0900","args":["incoming"],"channel":{"id":"1765760400.1","name":"PJSIP/hgw-00000001","state":"Ring","caller":{"name":"","number":"0312345678"},"connected":{"name":"","number":""},"accountcode":"","dialplan":{"context":"from-hgw","exten":"s","priority":2,"app_name":"Stasis","app_data":"koukan,incoming"},"creationtime":"2026-12-15T10:00:00.000+0900","language":"ja"},"asterisk_id":"00:00:00:00:00:00","application":"koukan"}"""u8);
        Assert.IsNotNull(e);
        Assert.AreEqual("1765760400.1", e.Channel!.Id);
        Assert.AreEqual("0312345678", e.Channel.Caller!.Number);
        Assert.AreEqual("s", e.Channel.Dialplan!.Exten);
        Assert.AreEqual("incoming", e.Args![0]);
        Assert.IsNull(AriJson.Event("not json"u8));
    }

    static async Task WaitCompletedAsync(Rig rig)
    {
        for (var i = 0; i < 100; i++)
        {
            lock (rig.Completed)
                if (rig.Completed.Count == 1) return;
            await Task.Delay(25);
        }
        Assert.Fail("Completed が呼ばれませんでした");
    }
}
