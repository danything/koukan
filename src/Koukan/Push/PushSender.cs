using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Koukan.Data;

namespace Koukan.Push;

/// <summary>通知の中身 (service worker の sw.js が読む)</summary>
public sealed record PushMessage(string Title, string Body, string Url);

/// <summary>ブラウザの購読 (PushSubscription.toJSON() の形)</summary>
public sealed record SubscriptionRequest(string Endpoint, SubscriptionKeys? Keys);

public sealed record SubscriptionKeys(string P256dh, string Auth);

public sealed record UnsubscribeRequest(string Endpoint);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(PushMessage))]
[JsonSerializable(typeof(SubscriptionRequest))]
[JsonSerializable(typeof(UnsubscribeRequest))]
public sealed partial class PushJson : JsonSerializerContext;

/// <summary>購読している全部の端末に Web Push を送る。もう無い購読 (404・410) は消す</summary>
public sealed class PushSender(HttpClient http, PushStore store, Config config, ILogger<PushSender> log)
{
    /// <summary>着信の結果が決まったとき。留守電と FAX だけ知らせる</summary>
    public Task NotifyAsync(Call call, CancellationToken ct)
    {
        var who = call.Name == "" ? call.Number : $"{call.Name} ({call.Number})";
        if (who == "") who = "番号非通知";
        return call.Outcome switch
        {
            Outcomes.Voicemail => SendAsync(new PushMessage("留守電", who, "/"), ct),
            Outcomes.Fax => SendAsync(new PushMessage("FAX", who, "/"), ct),
            _ => Task.CompletedTask,
        };
    }

    public async Task SendAsync(PushMessage message, CancellationToken ct)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, PushJson.Default.PushMessage);
        var key = store.Vapid();
        foreach (var s in store.All())
        {
            try
            {
                var endpoint = new Uri(s.Endpoint);
                using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new ByteArrayContent(WebPush.Encrypt(WebPush.FromBase64Url(s.P256dh), WebPush.FromBase64Url(s.Auth), payload)),
                };
                req.Content.Headers.ContentType = new("application/octet-stream");
                req.Content.Headers.ContentEncoding.Add("aes128gcm");
                req.Headers.TryAddWithoutValidation("Authorization", WebPush.Vapid(key, endpoint, config.Origin, DateTimeOffset.UtcNow));
                // 1 日のうちに届かなければ捨ててよい。電話の知らせなので急ぎ
                req.Headers.Add("TTL", "86400");
                req.Headers.Add("Urgency", "high");
                using var res = await http.SendAsync(req, ct);
                if (res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) store.Delete(s.Endpoint);
                else if (!res.IsSuccessStatusCode) log.LogWarning("Push を送れませんでした ({Status}): {Host}", (int)res.StatusCode, endpoint.Host);
            }
            catch (Exception ex) when (ex is HttpRequestException or FormatException or ArgumentException or UriFormatException)
            {
                log.LogWarning("Push を送れませんでした: {Message}", ex.Message);
            }
        }
    }
}
