using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using Koukan.Calls;
using Koukan.Fax;

namespace Koukan.Ari;

/// <summary>
/// ARI のイベントの WebSocket (/ari/events?app=koukan) につなぎ続け、届いたイベントを <see cref="FaxSender"/> (送る FAX のもの) か <see cref="CallFlow"/> に渡す。
/// 切れたらつなぎ直す (1 秒から倍々に 30 秒まで待つ。つながったら 1 秒に戻す)
/// </summary>
public sealed class AriEvents(AriConfig config, AriClient ari, CallFlow flow, FaxSender faxes, ILogger<AriEvents> log) : BackgroundService
{
    static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    bool swept;

    public Uri EventsUri
    {
        get
        {
            var b = new UriBuilder(new Uri(config.Url, "ari/events")) { Query = $"app={Uri.EscapeDataString(config.App)}" };
            b.Scheme = b.Scheme == "https" ? "wss" : "ws";
            return b.Uri;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var backoff = TimeSpan.FromSeconds(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!swept)
                {
                    // 起動して最初の 1 回だけ。前の koukan が残した channel (鳴らし続けている着信など) は誰も扱わないので切る。
                    // イベントを受け始める前に見るので、これから来る着信は切らない
                    swept = true;
                    foreach (var id in await ari.AppChannelsAsync(stoppingToken)) await ari.HangupAsync(id, stoppingToken);
                }
                using var ws = new ClientWebSocket();
                ws.Options.SetRequestHeader("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{config.User}:{config.Password}")));
                await ws.ConnectAsync(EventsUri, stoppingToken);
                log.LogInformation("ARI につながりました");
                backoff = TimeSpan.FromSeconds(1);
                // 切れている間に終わった着信を片付ける。ARI の失敗ではつなぎ直さない
                await flow.ResyncAsync(stoppingToken);
                try
                {
                    await faxes.ResyncAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    log.LogWarning("送る FAX を確かめ直せませんでした: {Message}", ex.Message);
                }
                await ReadAsync(ws, stoppingToken);
                log.LogWarning("ARI の WebSocket が閉じました");
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning("ARI につながりません ({Seconds} 秒後に試します): {Message}", backoff.TotalSeconds, ex.Message);
            }
            try
            {
                await Task.Delay(backoff, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    async Task ReadAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var message = new ArrayBufferWriter<byte>();
        while (ws.State == WebSocketState.Open)
        {
            var result = await ws.ReceiveAsync(message.GetMemory(8192), ct);
            if (result.MessageType == WebSocketMessageType.Close) return;
            message.Advance(result.Count);
            if (!result.EndOfMessage) continue;
            if (AriJson.Event(message.WrittenSpan) is { } e)
            {
                try
                {
                    if (!await faxes.HandleAsync(e, ct)) await flow.HandleAsync(e, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // 1 つの指図の失敗 (ARI の遅れ・エラー、DB) で、つなぎ直さない (その着信は相手か Asterisk が切る)
                    log.LogWarning("ARI のイベント {Type} を扱えませんでした: {Message}", e.Type, ex.Message);
                }
            }
            message.Clear();
        }
    }
}
