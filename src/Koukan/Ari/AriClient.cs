using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Koukan.Ari;

/// <summary>ARI の接続先。</summary>
/// <param name="Url">Asterisk の HTTP の口 (http://127.0.0.1:8088)</param>
/// <param name="App">Stasis のアプリの名前 (dialplan の <c>Stasis(koukan,...)</c> と同じ)</param>
public sealed record AriConfig(Uri Url, string User, string Password, string App);

/// <summary>ARI の REST のうち、段階 1 で使うものだけ。失敗は <see cref="HttpRequestException"/> で投げる (404 を返すものは除く)。</summary>
public sealed class AriClient(HttpClient http, AriConfig config)
{
    /// <summary>ARI の REST に向けた HttpClient (アプリで 1 つ)</summary>
    public static HttpClient Http(AriConfig config) => new()
    {
        BaseAddress = new Uri(config.Url, "ari/"),
        DefaultRequestHeaders = { Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{config.User}:{config.Password}"))) },
        Timeout = TimeSpan.FromSeconds(10),
    };

    static string Q(params (string Key, string Value)[] query) =>
        "?" + string.Join("&", query.Select(q => $"{q.Key}={Uri.EscapeDataString(q.Value)}"));

    static string Id(string id) => Uri.EscapeDataString(id);

    async Task<HttpResponseMessage> Send(HttpMethod method, string path, CancellationToken ct, bool allowNotFound = false)
    {
        var res = await http.SendAsync(new HttpRequestMessage(method, path), ct);
        if (!(allowNotFound && res.StatusCode == HttpStatusCode.NotFound)) res.EnsureSuccessStatusCode();
        return res;
    }

    /// <summary>内線を呼ぶ。出たら <paramref name="appArgs"/> を付けて Stasis に入る (StasisStart)</summary>
    public async Task<Channel> OriginateAsync(string endpoint, string appArgs, string callerId, int timeoutSeconds, CancellationToken ct)
    {
        using var res = await Send(HttpMethod.Post, "channels" + Q(("endpoint", endpoint), ("app", config.App), ("appArgs", appArgs), ("callerId", callerId), ("timeout", timeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture))), ct);
        return await res.Content.ReadFromJsonAsync(AriJson.Default.Channel, ct) ?? throw new HttpRequestException("ARI が channel を返しませんでした");
    }

    /// <summary>
    /// FAX を送る発信。channel の id は <paramref name="channelId"/> にする (イベントが返事より先に届いても分かる)。
    /// 変数は Local の両側に写る。出たら <c>sendfax,&lt;id&gt;</c> を付けて Stasis に入る
    /// </summary>
    public async Task OriginateFaxAsync(string endpoint, string channelId, IReadOnlyDictionary<string, string> variables, int timeoutSeconds, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "channels" + Q(("endpoint", endpoint), ("app", config.App), ("appArgs", $"sendfax,{channelId}"), ("channelId", channelId), ("timeout", timeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture))))
        {
            // 長さを付けて送る (chunked にしない)
            Content = new ByteArrayContent(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new OriginateBody(variables), AriJson.Default.OriginateBody)) { Headers = { ContentType = new("application/json") } },
        };
        (await http.SendAsync(req, ct)).EnsureSuccessStatusCode().Dispose();
    }

    /// <summary>Stasis から出して dialplan の続きへ移す</summary>
    public async Task ContinueAsync(string channel, string context, string extension, CancellationToken ct) =>
        (await Send(HttpMethod.Post, $"channels/{Id(channel)}/continue" + Q(("context", context), ("extension", extension), ("priority", "1")), ct)).Dispose();

    public async Task RingAsync(string channel, CancellationToken ct) => (await Send(HttpMethod.Post, $"channels/{Id(channel)}/ring", ct)).Dispose();

    public async Task AnswerAsync(string channel, CancellationToken ct) => (await Send(HttpMethod.Post, $"channels/{Id(channel)}/answer", ct)).Dispose();

    /// <summary>切る。もう無い channel (404) は切れたものとする</summary>
    public async Task HangupAsync(string channel, CancellationToken ct) => (await Send(HttpMethod.Delete, $"channels/{Id(channel)}", ct, allowNotFound: true)).Dispose();

    /// <summary>channel がまだあるか</summary>
    public async Task<bool> ExistsAsync(string channel, CancellationToken ct)
    {
        using var res = await Send(HttpMethod.Get, $"channels/{Id(channel)}", ct, allowNotFound: true);
        return res.StatusCode != HttpStatusCode.NotFound;
    }

    public async Task<Bridge> CreateBridgeAsync(CancellationToken ct)
    {
        using var res = await Send(HttpMethod.Post, "bridges" + Q(("type", "mixing")), ct);
        return await res.Content.ReadFromJsonAsync(AriJson.Default.Bridge, ct) ?? throw new HttpRequestException("ARI が bridge を返しませんでした");
    }

    public async Task AddToBridgeAsync(string bridge, IEnumerable<string> channels, CancellationToken ct) =>
        (await Send(HttpMethod.Post, $"bridges/{Id(bridge)}/addChannel" + Q(("channel", string.Join(",", channels))), ct)).Dispose();

    public async Task DestroyBridgeAsync(string bridge, CancellationToken ct) => (await Send(HttpMethod.Delete, $"bridges/{Id(bridge)}", ct, allowNotFound: true)).Dispose();

    /// <summary>
    /// 外部メディアの WebSocket の channel を作る (段階 2)。koukan が <see cref="MediaUri"/> につなぐと Asterisk が出て、
    /// <c>media,&lt;着信の id&gt;</c> を付けて Stasis に入る。音は μ-law、知らせは JSON。返すのは channel の id とつなぐ先の id
    /// </summary>
    public async Task<(string Channel, string ConnectionId)> ExternalMediaAsync(string incoming, CancellationToken ct)
    {
        using var res = await Send(HttpMethod.Post, "channels/externalMedia" + Q(("app", config.App), ("data", $"media,{incoming}"), ("external_host", "INCOMING"),
            ("transport", "websocket"), ("encapsulation", "none"), ("connection_type", "server"), ("format", "ulaw"), ("transport_data", "f(json)")), ct);
        var ch = await res.Content.ReadFromJsonAsync(AriJson.Default.Channel, ct) ?? throw new HttpRequestException("ARI が channel を返しませんでした");
        return ch.Channelvars?.GetValueOrDefault("MEDIA_WEBSOCKET_CONNECTION_ID") is { Length: > 0 } id
            ? (ch.Id, id)
            : throw new HttpRequestException("ARI が MEDIA_WEBSOCKET_CONNECTION_ID を返しませんでした");
    }

    /// <summary>外部メディアの WebSocket のつなぐ先 (ARI と同じ HTTP の口の /media/&lt;id&gt;)</summary>
    public Uri MediaUri(string connectionId)
    {
        var b = new UriBuilder(new Uri(config.Url, "media/" + Uri.EscapeDataString(connectionId)));
        b.Scheme = b.Scheme == "https" ? "wss" : "ws";
        return b.Uri;
    }

    /// <summary>音を流す (sound:vm-intro など)。終わるのを待たない</summary>
    public async Task PlayAsync(string channel, string media, CancellationToken ct) =>
        (await Send(HttpMethod.Post, $"channels/{Id(channel)}/play" + Q(("media", media)), ct)).Dispose();

    /// <summary>録音を始める。ファイルは Asterisk の録音のフォルダの <c>&lt;name&gt;.wav</c>。終わると RecordingFinished が届く</summary>
    public async Task RecordAsync(string channel, string name, int maxSeconds, CancellationToken ct) =>
        (await Send(HttpMethod.Post, $"channels/{Id(channel)}/record" + Q(("name", name), ("format", "wav"), ("maxDurationSeconds", maxSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("maxSilenceSeconds", "10"), ("beep", "true"), ("terminateOn", "#"), ("ifExists", "overwrite")), ct)).Dispose();
}
