using Koukan.Ari;
using Koukan.Data;

namespace Koukan.Calls;

/// <summary>着信の流れの設定。</summary>
/// <param name="Extensions">鳴らす内線の endpoint (PJSIP/201 など)</param>
/// <param name="SpoolDir">Asterisk の録音のフォルダ (留守電の voicemail/ と FAX の fax/ がある。Asterisk と同じ PVC)</param>
/// <param name="Greeting">留守電の案内 (ARI の media。sound:vm-intro など)</param>
public sealed record CallFlowConfig(
    IReadOnlyList<string> Extensions,
    TimeSpan RingTimeout,
    string SpoolDir,
    string Greeting,
    int VoicemailMaxSeconds,
    TimeSpan PollInterval)
{
    /// <summary>留守電の音を koukan が持つ (段階 2。AUDIO=koukan)。false は段階 1 (Asterisk が流して録る)</summary>
    public bool KoukanAudio { get; init; }

    /// <summary>段階 2 の案内。8 kHz の μ-law の生のファイル (Asterisk の .ulaw)</summary>
    public string GreetingFile { get; init; } = "sounds/vm-intro.ulaw";
}

/// <summary>
/// 段階 1 の着信の流れ (docs/architecture.md の「着信の流れ」)。音は全部 Asterisk が扱い、ここは ARI で指図するだけ。
/// <list type="number">
/// <item>HGW からの着信 (<c>Stasis(koukan,incoming)</c>) で、内線を全部同時に呼ぶ</item>
/// <item>最初に出た内線と bridge でつなぎ、ほかの内線は切る</item>
/// <item>誰も出ない (時間切れ・全部の内線が断った) なら、出て案内を流し、録音する (留守電)。
/// 緊急通報の後 (dialplan が <c>emergency=1</c> を付ける) は留守電にせず、相手が切るまで内線を呼び直す</item>
/// <item>留守電の間に Asterisk が FAX の音を聞き分けると、channel は dialplan の fax へ移って Stasis を出る (ReceiveFax)</item>
/// <item>着信の channel が無くなったら、残ったファイルで結果を決めて履歴に書く (FAX の TIFF → 留守電の WAV → 出たか)</item>
/// </list>
/// イベントは 1 つずつ順に扱う (内線は数台なので、待ちは問題にならない)。
/// </summary>
public sealed class CallFlow(AriClient ari, CallLog calls, CallFlowConfig config, ILogger<CallFlow> log)
{
    /// <summary>留守電を残したとみなす WAV の大きさ (8 kHz・16 bit で 1 秒と頭)</summary>
    const long MinVoicemailBytes = 16_044;

    /// <summary>緊急通報の後に、呼べる内線が無くなってから呼び直すまで (段階 0 の dialplan と同じ)</summary>
    static readonly TimeSpan RedialDelay = TimeSpan.FromSeconds(2);

    /// <summary>段階 2 の録音を止める無音の長さ (段階 1 の record の maxSilenceSeconds と同じ)</summary>
    static readonly TimeSpan SilenceTimeout = TimeSpan.FromSeconds(10);

    /// <summary>段階 2 の外部メディアの WebSocket につなぐまで。越えたら段階 1 の流し方に落とす</summary>
    static readonly TimeSpan MediaTimeout = TimeSpan.FromSeconds(5);

    sealed class Incoming(string id, string callerId, bool emergency)
    {
        public string Id { get; } = id;
        public string CallerId { get; } = callerId;
        /// <summary>緊急通報の後の着信。留守電に回さない</summary>
        public bool Emergency { get; } = emergency;
        /// <summary>呼んでいる内線の channel → 内線の番号</summary>
        public Dictionary<string, string> Legs { get; } = [];
        public string? AnsweredLeg { get; set; }
        public string? Bridge { get; set; }
        public bool Voicemail { get; set; }
        public bool LeftStasis { get; set; }
        /// <summary>Asterisk が FAX を聞き分けて dialplan へ移した</summary>
        public bool Fax { get; set; }
        public bool Finished { get; set; }
        public CancellationTokenSource Timer { get; } = new();
        /// <summary>段階 2 の留守電の外部メディアの channel と、その WebSocket</summary>
        public string? MediaChannel { get; set; }
        public VoicemailMedia? Media { get; set; }
    }

    readonly SemaphoreSlim gate = new(1, 1);
    readonly Dictionary<string, Incoming> incoming = [];
    readonly Dictionary<string, Incoming> legs = [];

    /// <summary>結果が決まった着信 (留守電・FAX の知らせに使う)</summary>
    public event Func<Call, Task>? Completed;

    public static string VoicemailFile(string id) => $"voicemail/{id}.wav";

    public static string FaxFile(string id) => $"fax/{id}.tif";

    public async Task HandleAsync(AriEvent e, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            switch (e)
            {
                case { Type: "StasisStart", Channel: { } ch, Args: ["incoming", ..] }:
                    await StartAsync(ch, e.Args.Contains("emergency=1"), ct);
                    break;
                case { Type: "StasisStart", Channel: { } ch, Args: ["dial", var id, ..] }:
                    await LegAnsweredAsync(ch.Id, id, ct);
                    break;
                case { Type: "StasisStart", Channel: { } ch, Args: ["media", var id, ..] }:
                    await MediaAnsweredAsync(ch.Id, id, ct);
                    break;
                case { Type: "StasisStart", Channel: { } ch }:
                    log.LogWarning("知らない Stasis の引数です。切ります: {Args}", string.Join(",", e.Args ?? []));
                    await ari.HangupAsync(ch.Id, ct);
                    break;
                case { Type: "StasisEnd", Channel: { } ch } when incoming.TryGetValue(ch.Id, out var call):
                    // 切れたか、FAX で dialplan の fax へ移った。FAX は受け終わって channel が無くなるのを待つ
                    call.LeftStasis = true;
                    if (call.Voicemail && ch.Dialplan?.Exten == "fax")
                    {
                        call.Fax = true;
                        calls.SetOutcome(call.Id, Outcomes.FaxReceiving);
                    }
                    // 段階 2 の録音も止める (WAV は channel が無くなってから閉じる)
                    call.Media?.End();
                    if (call.MediaChannel is { } media) await HangupQuietlyAsync(media, ct);
                    _ = WaitGoneAsync(call, ct);
                    break;
                case { Type: "StasisEnd" or "ChannelDestroyed", Channel: { } ch } when legs.TryGetValue(ch.Id, out var call):
                    await LegGoneAsync(call, ch.Id, ct);
                    break;
                case { Type: "ChannelDestroyed", Channel: { } ch } when incoming.TryGetValue(ch.Id, out var call):
                    await FinishAsync(call, ct);
                    break;
                case { Type: "RecordingFinished" or "RecordingFailed", Recording: { } rec } when rec.TargetUri.StartsWith("channel:", StringComparison.Ordinal):
                    // 録り終えたら (時間・無音・#) 切る。結果は channel が無くなってから決める
                    if (incoming.ContainsKey(rec.TargetUri["channel:".Length..])) await ari.HangupAsync(rec.TargetUri["channel:".Length..], ct);
                    break;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>WebSocket が切れている間に無くなった着信を片付ける (つなぎ直したとき)</summary>
    public async Task ResyncAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            foreach (var call in incoming.Values.ToList())
                if (!await ari.ExistsAsync(call.Id, ct)) await FinishAsync(call, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    async Task StartAsync(Channel ch, bool emergency, CancellationToken ct)
    {
        var caller = ch.Caller ?? new CallerId();
        // 表示名は外 (HGW) から来るので、callerId の区切りになる文字と制御文字を落とす
        var name = new string(caller.Name.Where(c => !char.IsControl(c) && c is not ('"' or '<' or '>')).ToArray());
        var number = new string(caller.Number.Where(c => char.IsAsciiDigit(c) || c is '+' or '*' or '#').ToArray());
        var call = new Incoming(ch.Id, name == "" ? number : $"\"{name}\" <{number}>", emergency);
        incoming[ch.Id] = call;
        calls.Start(ch.Id, caller.Number, caller.Name, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await ari.RingAsync(ch.Id, ct);
        await DialAsync(call, ct);
    }

    /// <summary>内線を全部呼ぶ。緊急通報の後は時間を切らない (ARI の originate の timeout -1)</summary>
    async Task DialAsync(Incoming call, CancellationToken ct)
    {
        var timeout = call.Emergency ? -1 : (int)config.RingTimeout.TotalSeconds + 5;
        foreach (var endpoint in config.Extensions)
        {
            try
            {
                var leg = await ari.OriginateAsync(endpoint, $"dial,{call.Id}", call.CallerId, timeout, ct);
                call.Legs[leg.Id] = endpoint[(endpoint.LastIndexOf('/') + 1)..];
                legs[leg.Id] = call;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                log.LogWarning("{Endpoint} を呼べませんでした: {Message}", endpoint, ex.Message);
            }
        }
        if (call.Legs.Count == 0) await NoAnswerAsync(call, ct);
        else if (!call.Emergency) _ = RingTimeoutAsync(call, ct);
    }

    /// <summary>呼べる内線が無い。ふだんは留守電へ、緊急通報の後は少し待って呼び直す</summary>
    async Task NoAnswerAsync(Incoming call, CancellationToken ct)
    {
        if (!call.Emergency)
        {
            await VoicemailAsync(call, ct);
            return;
        }
        _ = RedialAsync(call, ct);
    }

    async Task RedialAsync(Incoming call, CancellationToken ct)
    {
        try
        {
            await Task.Delay(RedialDelay, call.Timer.Token);
            await gate.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            if (!call.Finished && !call.LeftStasis && call.AnsweredLeg is null && call.Legs.Count == 0) await DialAsync(call, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "内線を呼び直せませんでした");
        }
        finally
        {
            gate.Release();
        }
    }

    async Task RingTimeoutAsync(Incoming call, CancellationToken ct)
    {
        try
        {
            await Task.Delay(config.RingTimeout, call.Timer.Token);
            await gate.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            if (!call.Finished && call.AnsweredLeg is null && !call.Voicemail) await VoicemailAsync(call, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "留守電に回せませんでした");
        }
        finally
        {
            gate.Release();
        }
    }

    async Task LegAnsweredAsync(string leg, string incomingId, CancellationToken ct)
    {
        if (!incoming.TryGetValue(incomingId, out var call) || call.AnsweredLeg is not null || call.Voicemail || call.LeftStasis)
        {
            // 遅れて出た内線 (ほかが出た・留守電に回った・相手が切った)
            legs.Remove(leg);
            await ari.HangupAsync(leg, ct);
            return;
        }
        call.AnsweredLeg = leg;
        await call.Timer.CancelAsync();
        try
        {
            foreach (var other in call.Legs.Keys.Where(l => l != leg).ToList()) await DropLegAsync(call, other, ct);
            await ari.AnswerAsync(call.Id, ct);
            var bridge = await ari.CreateBridgeAsync(ct);
            call.Bridge = bridge.Id;
            await ari.AddToBridgeAsync(bridge.Id, [call.Id, leg], ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // つなげなかった。話していないので応答にはせず、両方を切る (履歴は channel が無くなってから不在で閉じる)
            log.LogWarning("着信 {Id} を内線とつなげませんでした。切ります: {Message}", call.Id, ex.Message);
            await HangupQuietlyAsync(leg, ct);
            await HangupQuietlyAsync(call.Id, ct);
            return;
        }
        // 話せるようになってから応答にする
        calls.Answer(call.Id, call.Legs.GetValueOrDefault(leg, leg));
    }

    /// <summary>切る。失敗しても投げない (着信は相手か Asterisk が切り、ChannelDestroyed か つなぎ直しで片付く)</summary>
    async Task HangupQuietlyAsync(string channel, CancellationToken ct)
    {
        try
        {
            await ari.HangupAsync(channel, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("{Channel} を切れませんでした: {Message}", channel, ex.Message);
        }
    }

    async Task DropLegAsync(Incoming call, string leg, CancellationToken ct)
    {
        call.Legs.Remove(leg);
        legs.Remove(leg);
        await ari.HangupAsync(leg, ct);
    }

    async Task LegGoneAsync(Incoming call, string leg, CancellationToken ct)
    {
        call.Legs.Remove(leg);
        legs.Remove(leg);
        if (call.Finished) return;
        if (call.AnsweredLeg == leg)
        {
            // 内線が切った。外線も切る
            await ari.HangupAsync(call.Id, ct);
            return;
        }
        // 全部の内線が断った (話し中・登録なし) なら、時間切れを待たない
        if (call.Legs.Count == 0 && call.AnsweredLeg is null && !call.Voicemail && !call.LeftStasis) await NoAnswerAsync(call, ct);
    }

    async Task VoicemailAsync(Incoming call, CancellationToken ct)
    {
        call.Voicemail = true;
        await call.Timer.CancelAsync();
        foreach (var leg in call.Legs.Keys.ToList()) await DropLegAsync(call, leg, ct);
        await ari.AnswerAsync(call.Id, ct);
        if (config.KoukanAudio && await KoukanVoicemailAsync(call, ct)) return;
        await AsteriskVoicemailAsync(call, ct);
    }

    /// <summary>段階 1 の留守電。Asterisk が案内を流して録る</summary>
    async Task AsteriskVoicemailAsync(Incoming call, CancellationToken ct)
    {
        // ARI は 1 つの channel への指図を順に流すので、録音は案内が終わってから始まる
        await ari.PlayAsync(call.Id, config.Greeting, ct);
        await ari.RecordAsync(call.Id, Path.ChangeExtension(VoicemailFile(call.Id), null), config.VoicemailMaxSeconds, ct);
    }

    /// <summary>
    /// 段階 2 の留守電。外部メディアの WebSocket の channel を作ってつなぐ (Asterisk が出て Stasis に入ると <see cref="MediaAnsweredAsync"/>)。
    /// 案内のファイルが読めない・作れない・つながらないときは false (段階 1 に落とす)
    /// </summary>
    async Task<bool> KoukanVoicemailAsync(Incoming call, CancellationToken ct)
    {
        try
        {
            var greeting = await File.ReadAllBytesAsync(config.GreetingFile, ct);
            var (channel, connection) = await ari.ExternalMediaAsync(call.Id, ct);
            call.MediaChannel = channel;
            var media = await VoicemailMedia.ConnectAsync(ari.MediaUri(connection), greeting, Path.Combine(config.SpoolDir, VoicemailFile(call.Id)),
                config.VoicemailMaxSeconds, SilenceTimeout, MediaTimeout, ct);
            call.Media = media;
            _ = WaitRecordedAsync(call, media, ct);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("着信 {Id} の留守電を koukan で録れません。Asterisk で録ります: {Message}", call.Id, ex.Message);
            if (call.MediaChannel is { } channel) await HangupQuietlyAsync(channel, ct);
            call.MediaChannel = null;
            return false;
        }
    }

    /// <summary>外部メディアの channel に Asterisk が出た。着信と同じ bridge に入れて、案内を流し始める</summary>
    async Task MediaAnsweredAsync(string channel, string incomingId, CancellationToken ct)
    {
        if (!incoming.TryGetValue(incomingId, out var call) || call.MediaChannel != channel || call.Media is not { } media || call.LeftStasis)
        {
            await ari.HangupAsync(channel, ct);
            return;
        }
        try
        {
            call.Bridge ??= (await ari.CreateBridgeAsync(ct)).Id;
            await ari.AddToBridgeAsync(call.Bridge, [call.Id, channel], ct);
            media.Start();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("着信 {Id} を外部メディアとつなげません。Asterisk で録ります: {Message}", call.Id, ex.Message);
            call.Media = null;
            call.MediaChannel = null;
            await media.DisposeAsync();
            await HangupQuietlyAsync(channel, ct);
            await AsteriskVoicemailAsync(call, ct);
        }
    }

    /// <summary>段階 2 の録音が終わったら (時間・無音・#・WebSocket が閉じた) 着信を切る。結果は channel が無くなってから決める</summary>
    async Task WaitRecordedAsync(Incoming call, VoicemailMedia media, CancellationToken ct)
    {
        try
        {
            await media.Ended.WaitAsync(ct);
            await gate.WaitAsync(ct);
            try
            {
                if (!call.Finished && !call.LeftStasis && call.Media == media) await ari.HangupAsync(call.Id, ct);
            }
            finally
            {
                gate.Release();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("着信 {Id} を録り終えて切れませんでした: {Message}", call.Id, ex.Message);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Stasis を出た着信の channel が無くなるのを待つ (FAX を受けている間は残る)</summary>
    async Task WaitGoneAsync(Incoming call, CancellationToken ct)
    {
        try
        {
            while (!call.Finished)
            {
                try
                {
                    if (!await ari.ExistsAsync(call.Id, ct)) break;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // ARI が一瞬詰まっても見張りを止めない (次の周期で確かめ直す)
                    log.LogWarning("着信 {Id} の channel を確かめられませんでした: {Message}", call.Id, ex.Message);
                }
                await Task.Delay(config.PollInterval, ct);
            }
            await gate.WaitAsync(ct);
            try
            {
                await FinishAsync(call, ct);
            }
            finally
            {
                gate.Release();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "着信 {Id} の終わりを確かめられませんでした", call.Id);
        }
    }

    /// <summary>着信が終わった。残った内線と bridge を片付け、ファイルで結果を決める</summary>
    async Task FinishAsync(Incoming call, CancellationToken ct)
    {
        if (call.Finished) return;
        call.Finished = true;
        await call.Timer.CancelAsync();
        incoming.Remove(call.Id);

        // 段階 2 の WAV を閉じてから結果を決める
        if (call.Media is { } media)
        {
            call.Media = null;
            await media.DisposeAsync();
        }

        // 履歴を先に閉じる (片付けの ARI が失敗しても残らないように)
        calls.End(call.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (call.Voicemail)
        {
            var fax = new FileInfo(Path.Combine(config.SpoolDir, FaxFile(call.Id)));
            var voicemail = new FileInfo(Path.Combine(config.SpoolDir, VoicemailFile(call.Id)));
            if (fax.Exists && fax.Length > 0) calls.SetOutcome(call.Id, Outcomes.Fax, FaxFile(call.Id));
            else if (call.Fax) calls.SetOutcome(call.Id, Outcomes.FaxFailed);
            else if (voicemail.Exists && voicemail.Length >= MinVoicemailBytes) calls.SetOutcome(call.Id, Outcomes.Voicemail, VoicemailFile(call.Id));
            else calls.SetOutcome(call.Id, Outcomes.Missed);
        }
        // 知らせ (Web Push) は待たない (次のイベントを止めない)
        if (calls.Get(call.Id) is { } row && Completed is { } handler) _ = NotifyAsync(handler, row);

        try
        {
            foreach (var leg in call.Legs.Keys.ToList()) await DropLegAsync(call, leg, ct);
            if (call.MediaChannel is { } channel) await ari.HangupAsync(channel, ct);
            if (call.Bridge is { } bridge) await ari.DestroyBridgeAsync(bridge, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("着信 {Id} の内線と bridge を片付けられませんでした: {Message}", call.Id, ex.Message);
        }
    }

    async Task NotifyAsync(Func<Call, Task> handler, Call row)
    {
        try
        {
            await handler(row);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "着信 {Id} の知らせに失敗しました", row.Id);
        }
    }
}
