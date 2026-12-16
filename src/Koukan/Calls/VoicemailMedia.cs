using System.Net.WebSockets;
using System.Text.Json;
using Koukan.Codecs;

namespace Koukan.Calls;

/// <summary>
/// 留守電の音 (docs/architecture.md の「留守電」)。Asterisk の外部メディア (chan_websocket) の WebSocket で、
/// 案内と「ピー」を送り、流し終えてから届く音を WAV に録る。録り終えたら (時間・無音・#・<see cref="End"/>) <see cref="Ended"/> が終わる。
/// 音の間合い (20 ms ごと) は Asterisk が持つので、ここは送って受けるだけ
/// </summary>
public sealed class VoicemailMedia : IAsyncDisposable
{
    /// <summary>無音とみなす大きさ (16 bit の値の平均の絶対値。Asterisk の dsp の既定と同じ)</summary>
    const int SilenceLevel = 256;

    /// <summary>一度に送る音 (1 秒。chan_websocket の 1 回の上限 65500 バイトより小さく、20 ms の倍数)</summary>
    const int Chunk = AudioFrame.SampleRate;

    readonly ClientWebSocket ws;
    readonly byte[] greeting;
    readonly string wavPath;
    readonly int maxSamples;
    readonly int silenceSamples;
    readonly CancellationTokenSource stop = new();
    readonly TaskCompletionSource mediaStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly SemaphoreSlim sendLock = new(1, 1);
    /// <summary>Asterisk の待ち行列が空くのを待つ (MEDIA_XOFF で閉じ、MEDIA_XON で開ける)</summary>
    volatile TaskCompletionSource flow = Open();
    readonly Task reading;
    FileStream? wav;
    int written;
    int silent;
    /// <summary>案内を流し終えた (MEDIA_MARK_PROCESSED)。録るのは録り終える前だけ (<see cref="Recording"/>)</summary>
    volatile bool greeted;

    VoicemailMedia(ClientWebSocket ws, byte[] greeting, string wavPath, int maxSeconds, TimeSpan silence)
    {
        this.ws = ws;
        this.greeting = greeting;
        this.wavPath = wavPath;
        maxSamples = maxSeconds * AudioFrame.SampleRate;
        silenceSamples = (int)(silence.TotalSeconds * AudioFrame.SampleRate);
        reading = ReadAsync();
    }

    static TaskCompletionSource Open()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult();
        return tcs;
    }

    /// <summary>WAV を書けなかったとき、その例外 (書けたところまでは残す)</summary>
    public Exception? Error { get; private set; }

    /// <summary>録り終えた (時間・無音・#・<see cref="End"/>・WebSocket が閉じた・WAV を書けない)</summary>
    public Task Ended => ended.Task;

    /// <summary>
    /// Asterisk の <c>/media/&lt;connectionId&gt;</c> につなぐ。<paramref name="greeting"/> は 8 kHz の μ-law。
    /// WAV は録り始めたときに作る (案内の間に切れたら残らない)
    /// </summary>
    public static async Task<VoicemailMedia> ConnectAsync(Uri uri, byte[] greeting, string wavPath, int maxSeconds, TimeSpan silence, TimeSpan timeout, CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            await ws.ConnectAsync(uri, cts.Token);
            return new VoicemailMedia(ws, greeting, wavPath, maxSeconds, silence);
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }

    /// <summary>案内を流し始める (着信と同じ bridge に入ってから。その前に送った音は流れない)</summary>
    public void Start() => _ = PlayAsync();

    async Task PlayAsync()
    {
        try
        {
            await mediaStarted.Task.WaitAsync(stop.Token);
            // 20 ms に満たない端は Asterisk が捨てるので、無音で埋める
            var beep = VoicemailAudio.Beep();
            var audio = new byte[(greeting.Length + beep.Length + 159) / 160 * 160];
            Array.Fill(audio, Ulaw.Silence);
            greeting.CopyTo(audio, 0);
            beep.CopyTo(audio, greeting.Length);
            for (var i = 0; i < audio.Length; i += Chunk)
            {
                await flow.Task.WaitAsync(stop.Token);
                await SendAsync(audio.AsMemory(i, Math.Min(Chunk, audio.Length - i)), WebSocketMessageType.Binary);
            }
            // 流し終えると MEDIA_MARK_PROCESSED が返る
            await SendAsync("""{"command":"MARK_MEDIA","correlation_id":"greeting"}"""u8.ToArray(), WebSocketMessageType.Text);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            ended.TrySetResult();
        }
    }

    async Task SendAsync(ReadOnlyMemory<byte> data, WebSocketMessageType type)
    {
        await sendLock.WaitAsync(stop.Token);
        try
        {
            await ws.SendAsync(data, type, true, stop.Token);
        }
        finally
        {
            sendLock.Release();
        }
    }

    async Task ReadAsync()
    {
        var buffer = new byte[65536];
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(buffer.AsMemory(), stop.Token);
                if (result.MessageType == WebSocketMessageType.Close) break;
                var length = result.Count;
                // chan_websocket の音と知らせは小さいので、1 つのメッセージは 1 回で届く。足りなければ続きを読む
                while (!result.EndOfMessage && length < buffer.Length)
                {
                    result = await ws.ReceiveAsync(buffer.AsMemory(length), stop.Token);
                    length += result.Count;
                }
                if (result.MessageType == WebSocketMessageType.Text) OnEvent(buffer.AsSpan(0, length));
                else if (Recording) await RecordAsync(buffer.AsMemory(0, length));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
        {
        }
        catch (Exception ex)
        {
            // WAV を書けない (IOException など)。書けたところまでは残す
            Error = ex;
        }
        finally
        {
            ended.TrySetResult();
        }
    }

    void OnEvent(ReadOnlySpan<byte> json)
    {
        string? name, digit;
        try
        {
            using var doc = JsonDocument.Parse(json.ToArray());
            name = doc.RootElement.TryGetProperty("event", out var e) ? e.GetString() : null;
            digit = doc.RootElement.TryGetProperty("digit", out var d) ? d.GetString() : null;
        }
        catch (JsonException)
        {
            return;
        }
        switch (name)
        {
            case "MEDIA_START":
                mediaStarted.TrySetResult();
                break;
            case "MEDIA_XOFF":
                if (flow.Task.IsCompleted) flow = new(TaskCreationOptions.RunContinuationsAsynchronously);
                break;
            case "MEDIA_XON":
                flow.TrySetResult();
                break;
            case "MEDIA_MARK_PROCESSED":
                greeted = true;
                break;
            // # で録り終える
            case "DTMF_END" when digit == "#" && Recording:
                End();
                break;
        }
    }

    async Task RecordAsync(ReadOnlyMemory<byte> ulaw)
    {
        if (wav is null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(wavPath)!);
            wav = new FileStream(wavPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            await wav.WriteAsync(VoicemailAudio.WavHeader(0));
        }
        var n = Math.Min(ulaw.Length, maxSamples - written);
        var pcm = new byte[n * 2];
        long sum = 0;
        for (var i = 0; i < n; i++)
        {
            var s = Ulaw.Decode(ulaw.Span[i]);
            pcm[i * 2] = (byte)s;
            pcm[i * 2 + 1] = (byte)(s >> 8);
            sum += Math.Abs((int)s);
        }
        await wav.WriteAsync(pcm);
        written += n;
        silent = n > 0 && sum / n < SilenceLevel ? silent + n : 0;
        if (written >= maxSamples || silent >= silenceSamples) End();
    }

    /// <summary>録り終える。案内の途中なら録らずに終える</summary>
    public void End() => ended.TrySetResult();

    bool Recording => greeted && !ended.Task.IsCompleted;

    /// <summary>止めて、WAV を閉じる (頭に大きさを書く)。WebSocket も閉じる</summary>
    public async ValueTask DisposeAsync()
    {
        End();
        if (ws.State == WebSocketState.Open)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cts.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
            {
            }
        }
        await stop.CancelAsync();
        await reading;
        if (wav is not null)
        {
            // ディスクが満杯などで書けなくても、止まらずに閉じる
            try
            {
                wav.Position = 0;
                await wav.WriteAsync(VoicemailAudio.WavHeader(written * 2));
                await wav.DisposeAsync();
            }
            catch (IOException ex)
            {
                Error ??= ex;
                wav.SafeFileHandle.Dispose();
            }
        }
        ws.Dispose();
        stop.Dispose();
        sendLock.Dispose();
    }
}
