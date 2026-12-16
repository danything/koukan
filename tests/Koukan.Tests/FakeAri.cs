using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Koukan.Tests;

/// <summary>
/// テストの中で立てる偽の Asterisk (ARI)。REST の要求を <see cref="Requests"/> に残し、イベントは <see cref="SendAsync"/> で WebSocket に流す。
/// originate は <c>leg-&lt;内線&gt;</c> の channel を返す。<see cref="Gone"/> に入れた channel は GET で 404。
/// 外部メディアは <c>media-1</c> の channel を返し、<c>/media/conn1</c> の WebSocket (chan_websocket の代わり) でつながったら MEDIA_START を送る
/// </summary>
internal sealed class FakeAri : IAsyncDisposable
{
    readonly WebApplication app;
    WebSocket? socket;
    TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string Url { get; }
    public ConcurrentQueue<string> Requests { get; } = new();
    /// <summary>本文のある要求の本文 (要求の行 → 本文)</summary>
    public ConcurrentDictionary<string, string> Bodies { get; } = new();
    public ConcurrentDictionary<string, bool> Gone { get; } = new();
    /// <summary>originate を断る内線 (PJSIP/201@koukan など)</summary>
    public ConcurrentDictionary<string, bool> Unreachable { get; } = new();
    /// <summary>アプリに残っている channel (GET /applications/koukan の channel_ids)</summary>
    public string[] AppChannels { get; set; } = [];
    /// <summary>GET /channels/<id> で返す state (無ければ空)</summary>
    public ConcurrentDictionary<string, string> States { get; } = new();
    /// <summary>GET /channels/<id> で返す dialplan の exten (無ければ s)</summary>
    public ConcurrentDictionary<string, string> Extens { get; } = new();
    /// <summary>500 を返す要求 ("POST /channels/in1/ring" など、前方一致)</summary>
    public ConcurrentDictionary<string, bool> Failing { get; } = new();
    /// <summary>外部メディアの WebSocket に koukan が送った音 (μ-law) と知らせ</summary>
    public MemoryStream MediaAudio { get; } = new();
    public ConcurrentQueue<string> MediaCommands { get; } = new();
    WebSocket? media;
    readonly TaskCompletionSource mediaConnected = new(TaskCreationOptions.RunContinuationsAsynchronously);

    FakeAri(int port)
    {
        Url = $"http://127.0.0.1:{port}";
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls(Url);
        builder.Logging.ClearProviders();
        app = builder.Build();
        app.UseWebSockets();
        app.Use(async (http, next) =>
        {
            // 外部メディアの WebSocket は Asterisk でも認証が無い (つなぐ先の id が鍵)
            if (!http.Request.Path.StartsWithSegments("/media") && http.Request.Headers.Authorization != "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("ari:secret")))
            {
                http.Response.StatusCode = 401;
                return;
            }
            await next(http);
        });
        app.Map("/ari/events", async (HttpContext http) =>
        {
            if (http.Request.Query["app"] != "koukan" || !http.WebSockets.IsWebSocketRequest)
            {
                http.Response.StatusCode = 400;
                return;
            }
            using var ws = await http.WebSockets.AcceptWebSocketAsync();
            socket = ws;
            connected.TrySetResult();
            // 閉じられるまで読み捨てる
            var buffer = new byte[1024];
            try
            {
                while (ws.State == WebSocketState.Open && (await ws.ReceiveAsync(buffer, http.RequestAborted)).MessageType != WebSocketMessageType.Close)
                {
                }
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
            {
            }
        });
        app.Map("/media/{id}", async (HttpContext http, string id) =>
        {
            if (id != "conn1" || !http.WebSockets.IsWebSocketRequest)
            {
                http.Response.StatusCode = 404;
                return;
            }
            using var ws = await http.WebSockets.AcceptWebSocketAsync();
            media = ws;
            await ws.SendAsync("""{"event":"MEDIA_START","connection_id":"conn1","channel_id":"media-1","format":"ulaw","optimal_frame_size":160,"ptime":20}"""u8.ToArray(), WebSocketMessageType.Text, true, http.RequestAborted);
            mediaConnected.TrySetResult();
            var buffer = new byte[65536];
            try
            {
                while (ws.State == WebSocketState.Open)
                {
                    var r = await ws.ReceiveAsync(buffer, http.RequestAborted);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    if (r.MessageType == WebSocketMessageType.Binary) lock (MediaAudio) MediaAudio.Write(buffer, 0, r.Count);
                    else MediaCommands.Enqueue(Encoding.UTF8.GetString(buffer, 0, r.Count));
                }
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
            {
            }
        });
        app.Map("/ari/{**path}", async (HttpContext http, string path) =>
        {
            var request = $"{http.Request.Method} /{path}{http.Request.QueryString}";
            if (http.Request.ContentLength > 0) Bodies[request] = await new StreamReader(http.Request.Body).ReadToEndAsync();
            Requests.Enqueue(request);
            if (Failing.Keys.Any(f => request.StartsWith(f, StringComparison.Ordinal))) return Results.StatusCode(500);
            if (http.Request.Method == "POST" && path == "channels")
            {
                var endpoint = http.Request.Query["endpoint"].ToString();
                return Unreachable.ContainsKey(endpoint) ? Results.StatusCode(500) : Results.Json(new { id = "leg-" + endpoint.Split('/', '@')[1] });
            }
            if (http.Request.Method == "POST" && path == "channels/externalMedia")
                return Results.Json(new { id = "media-1", channelvars = new Dictionary<string, string> { ["MEDIA_WEBSOCKET_CONNECTION_ID"] = "conn1" } });
            if (http.Request.Method == "POST" && path == "bridges") return Results.Json(new { id = "b1" });
            if (http.Request.Method == "GET" && path == "applications/koukan") return Results.Json(new { name = "koukan", channel_ids = AppChannels });
            if (http.Request.Method == "GET" && path.StartsWith("channels/", StringComparison.Ordinal))
                return Gone.ContainsKey(path["channels/".Length..]) ? Results.NotFound() : Results.Json(new { id = path["channels/".Length..], state = States.GetValueOrDefault(path["channels/".Length..], ""), dialplan = new { context = "from-hgw", exten = Extens.GetValueOrDefault(path["channels/".Length..], "s") } });
            return Results.NoContent();
        });
    }

    public static Task<FakeAri> StartAsync(CancellationToken ct) => FakeIdp.OnFreePortAsync(async port =>
    {
        var ari = new FakeAri(port);
        await FakeIdp.StartOrDisposeAsync(ari.app, ct);
        return ari;
    });

    public Task WaitConnectedAsync(CancellationToken ct) => connected.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

    public Task WaitMediaConnectedAsync(CancellationToken ct) => mediaConnected.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

    public long MediaAudioLength
    {
        get
        {
            lock (MediaAudio) return MediaAudio.Length;
        }
    }

    /// <summary>外部メディアの WebSocket で知らせ (JSON) を送る</summary>
    public Task SendMediaEventAsync(string json, CancellationToken ct) =>
        media!.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct);

    /// <summary>外部メディアの WebSocket で音 (μ-law) を送る (相手の声)</summary>
    public Task SendMediaAudioAsync(byte[] ulaw, CancellationToken ct) => media!.SendAsync(ulaw, WebSocketMessageType.Binary, true, ct);

    public Task SendAsync(string json, CancellationToken ct) =>
        socket!.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct);

    /// <summary>WebSocket を閉じる (アプリがつなぎ直すのを確かめる)</summary>
    public async Task DropAsync(CancellationToken ct)
    {
        connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await socket!.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", ct);
    }

    /// <summary>その要求が届くまで待つ (前方一致)</summary>
    public async Task WaitForAsync(string request, CancellationToken ct)
    {
        for (var i = 0; i < 200; i++)
        {
            if (Requests.Any(r => r.StartsWith(request, StringComparison.Ordinal))) return;
            await Task.Delay(25, ct);
        }
        throw new AssertFailedException($"{request} が届きませんでした。届いたもの:\n{string.Join("\n", Requests)}");
    }

    public async ValueTask DisposeAsync() => await app.DisposeAsync();
}
