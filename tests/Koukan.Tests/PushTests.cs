using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Koukan.Data;
using Koukan.Push;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koukan.Tests;

[TestClass]
public sealed class PushTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Ct => TestContext.CancellationToken;

    static byte[] B(string s) => Base64Url.DecodeFromChars(s);

    [TestMethod]
    public void RFC8291の例と同じ暗号になる()
    {
        // RFC 8291 の 5 章の例 (鍵と salt を例のものに固定する)
        var senderPublic = B("BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8");
        using var sender = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = B("yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw"),
            Q = new ECPoint { X = senderPublic[1..33], Y = senderPublic[33..] },
        });
        var body = WebPush.Encrypt(
            B("BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4"),
            B("BTBZMqHH6r4Tts7J_aSIgg"),
            "When I grow up, I want to be a watermelon"u8,
            sender,
            B("DGv6ra1nlYgDCS1FRnbzlw"));
        Assert.AreEqual(
            "DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27ml" +
            "mlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_yl95bQpu6cVPT" +
            "pK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN",
            Base64Url.EncodeToString(body));
    }

    [TestMethod]
    public void VAPIDのJWTはES256で署名し送り先のoriginを宛先にする()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var value = WebPush.Vapid(key, new Uri("https://fcm.googleapis.com/fcm/send/abc"), "https://koukan.example", now);
        Assert.StartsWith("vapid t=", value);
        var parts = value["vapid t=".Length..].Split(", k=");
        var jwt = parts[0].Split('.');
        Assert.AreEqual($$"""{"aud":"https://fcm.googleapis.com","exp":{{now.AddHours(12).ToUnixTimeSeconds()}},"sub":"https://koukan.example"}""", Encoding.UTF8.GetString(B(jwt[1])));
        Assert.IsTrue(key.VerifyData(Encoding.ASCII.GetBytes($"{jwt[0]}.{jwt[1]}"), B(jwt[2]), HashAlgorithmName.SHA256));
        Assert.AreEqual(Base64Url.EncodeToString(WebPush.PublicKey(key.ExportParameters(false))), parts[1]);
    }

    static SubscriptionRequest Request(string endpoint = "https://push.example/s/1")
    {
        using var ua = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return new(endpoint, new(Base64Url.EncodeToString(WebPush.PublicKey(ua.ExportParameters(false))), Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16))));
    }

    [TestMethod]
    public void 購読はhttpsの送り先と正しい長さの鍵だけ()
    {
        Assert.IsNotNull(PushEndpoints.Validate(Request()));
        Assert.IsNull(PushEndpoints.Validate(Request("http://push.example/s/1")));
        Assert.IsNull(PushEndpoints.Validate(Request("file:///etc/passwd")));
        var good = Request();
        Assert.IsNull(PushEndpoints.Validate(good with { Keys = good.Keys! with { Auth = "AAAA" } }));
        Assert.IsNull(PushEndpoints.Validate(good with { Keys = good.Keys! with { P256dh = "!!" } }));
        Assert.IsNull(PushEndpoints.Validate(good with { Keys = null }));
        Assert.IsNull(PushEndpoints.Validate(good with { Keys = new(null!, null!) }));
        // 長さは合っていても曲線の上に無い点
        Assert.IsNull(PushEndpoints.Validate(good with { Keys = good.Keys! with { P256dh = Base64Url.EncodeToString([0x04, .. Enumerable.Repeat((byte)1, 64)]) } }));
    }

    sealed class FakePushService : HttpMessageHandler
    {
        public List<HttpRequestMessage> Sent { get; } = [];
        public List<byte[]> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Sent.Add(request);
            Bodies.Add(await request.Content!.ReadAsByteArrayAsync(ct));
            // HttpClient のタイムアウトと同じ例外
            if (request.RequestUri!.AbsolutePath.EndsWith("/slow", StringComparison.Ordinal)) throw new TaskCanceledException("timeout");
            return new(request.RequestUri!.AbsolutePath.EndsWith("/gone", StringComparison.Ordinal) ? HttpStatusCode.Gone : HttpStatusCode.Created);
        }
    }

    [TestMethod]
    public async Task ログインした人が購読し留守電で送りもう無い購読は消す()
    {
        var push = new FakePushService();
        await using var host = await AppHost.StartAsync(Ct, configure: b => b.Services.AddSingleton(sp =>
            new PushSender(new HttpClient(push), sp.GetRequiredService<PushStore>(), sp.GetRequiredService<Config>(), NullLogger<PushSender>.Instance)));

        // ログインしていなければ IdP へ送らず 401
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Http.GetAsync("/push/key", Ct)).StatusCode);

        await host.FollowAsync("/", Ct);
        var key = await host.Http.GetStringAsync("/push/key", Ct);
        Assert.HasCount(65, B(key));
        foreach (var endpoint in new[] { "https://push.example/s/slow", "https://push.example/s/1", "https://push.example/s/gone" })
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/push/subscribe") { Content = JsonContent.Create(Request(endpoint)) };
            req.Headers.Add("Origin", host.Url);
            Assert.AreEqual(HttpStatusCode.NoContent, (await host.Http.SendAsync(req, Ct)).StatusCode);
        }
        var bad = new HttpRequestMessage(HttpMethod.Post, "/push/subscribe") { Content = JsonContent.Create(Request("http://push.example/x")) };
        bad.Headers.Add("Origin", host.Url);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Http.SendAsync(bad, Ct)).StatusCode);

        var sender = host.App.Services.GetRequiredService<PushSender>();
        await sender.NotifyAsync(new Call { Id = "in1", Number = "0312345678", Name = "ヤマダ", Outcome = Outcomes.Answered }, Ct);
        Assert.IsEmpty(push.Sent);
        await sender.NotifyAsync(new Call { Id = "in1", Number = "0312345678", Name = "ヤマダ", Outcome = Outcomes.Voicemail }, Ct);
        // 1 台がタイムアウトしても残りに送る
        Assert.HasCount(3, push.Sent);
        var first = push.Sent.First(r => r.RequestUri!.AbsolutePath == "/s/1");
        Assert.AreEqual("aes128gcm", first.Content!.Headers.ContentEncoding.Single());
        Assert.StartsWith("vapid t=", first.Headers.GetValues("Authorization").Single());
        Assert.AreEqual("86400", first.Headers.GetValues("TTL").Single());
        // 頭 (salt 16・rs 4・idlen 1・鍵 65) と、本文 + 区切り + タグ 16
        Assert.HasCount(86 + System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new PushMessage("留守電", "ヤマダ (0312345678)", "/voicemail"), PushJson.Default.PushMessage).Length + 1 + 16, push.Bodies[push.Sent.IndexOf(first)]);

        // 文字起こしの 1 行目は 60 字まで本文に付ける
        await sender.NotifyAsync(new Call { Id = "in2", Number = "0312345678", Outcome = Outcomes.Fax, Transcript = new string('あ', 70) + "\n二行目" }, Ct);
        var fax = push.Bodies[^1];
        Assert.HasCount(86 + System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new PushMessage("FAX", "0312345678\n" + new string('あ', 60), "/fax"), PushJson.Default.PushMessage).Length + 1 + 16, fax);

        // 410 の購読は消えた
        var store = host.App.Services.GetRequiredService<PushStore>();
        Assert.HasCount(2, store.All());

        // 消せるのは自分の購読だけ
        store.Delete("https://push.example/s/1", "someone-else");
        Assert.HasCount(2, store.All());
        var unsubscribe = new HttpRequestMessage(HttpMethod.Post, "/push/unsubscribe") { Content = JsonContent.Create(new UnsubscribeRequest("https://push.example/s/1")) };
        unsubscribe.Headers.Add("Origin", host.Url);
        Assert.AreEqual(HttpStatusCode.NoContent, (await host.Http.SendAsync(unsubscribe, Ct)).StatusCode);
        Assert.AreEqual("https://push.example/s/slow", store.All().Single().Endpoint);
    }
}
