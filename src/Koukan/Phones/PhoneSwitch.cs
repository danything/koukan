using System.Net;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Koukan.Calls;
using Koukan.Codecs;
using Koukan.Data;
using Koukan.Fax;
using Koukan.Media.Rtp;
using Koukan.Sip;

namespace Koukan.Phones;

/// <summary>
/// 通話 (B2BUA)。内線は SIP の TLS・SRTP、HGW は UDP・μ-law。
/// 内線から (TLS) の INVITE は <see cref="DialPlan"/> で行き先を決め、内線の登録先か HGW へ INVITE を出す。
/// HGW から (UDP) の着信は PhoneSwitch.Incoming.cs (内線を鳴らし、留守電と FAX)。
/// 音は両側の RTP を 1 つずつ持ち、片方の ReadAsync をもう片方の Send に渡す (Opus・SRTP と μ-law を変換する)
/// </summary>
public sealed partial class PhoneSwitch(ISipUserAgent ua, IRegistrar registrar, IRtpSessionFactory rtp, PhoneConfig config, CallLog callLog, EmergencyLog emergencies,
    IFaxSessionFactory faxes, CallFlowConfig calling, ILogger<PhoneSwitch> log, TimeProvider? time = null, OutsideLine? outsideLine = null) : BackgroundService
{
    /// <summary>鳴らす時間と呼び直すまでの時計 (テストで速める)</summary>
    readonly TimeProvider time = time ?? TimeProvider.System;

    /// <summary>内線どうしを鳴らす長さ</summary>
    static readonly TimeSpan ExtensionRing = TimeSpan.FromSeconds(30);

    /// <summary>外へかけて鳴らす長さ (緊急通報は切らない)</summary>
    static readonly TimeSpan OutsideRing = TimeSpan.FromSeconds(120);

    /// <summary>登録先が全部断ったときは、話し中・断ったを先に返す (ほかは最初に来た応答)</summary>
    static readonly int[] Busy = [486, 600, 603];

    /// <summary>走っている通話。止めるときに後片付け (BYE など) を待つ</summary>
    readonly HashSet<Task> calls = [];

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await foreach (var dialog in ua.Incoming.ReadAllAsync(ct))
        {
            var call = RunAsync(dialog, ct);
            lock (calls) calls.Add(call);
            _ = call.ContinueWith(c =>
            {
                lock (calls) calls.Remove(c);
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        Task[] running;
        lock (calls) running = [.. calls];
        try
        {
            await Task.WhenAll(running).WaitAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "通話の後片付けを待ち切れませんでした");
        }
    }

    async Task RunAsync(ISipDialog dialog, CancellationToken ct)
    {
        try
        {
            if (dialog.Peer.Transport == SipTransportKind.Udp) await FromHgwAsync(dialog, ct);
            else await FromPhoneAsync(dialog, ct);
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) log.LogWarning(ex, "通話 {CallId} が途中で失敗しました", LogText.Safe(dialog.CallId));
            // つなぐ前の失敗 (RTP のポートが尽きたなど)。487 は CANCEL への応答なので 503 で断る
            await RejectAsync(dialog, 503);
        }
        finally
        {
            await dialog.DisposeAsync();
        }
    }

    /// <summary>内線 (登録で認証済み) から。行き先は <see cref="DialPlan"/> で決める</summary>
    async Task FromPhoneAsync(ISipDialog phone, CancellationToken ct)
    {
        var route = DialPlan.Route(phone.LocalUser, config.Extensions, config.OutboundExtensions.Contains(phone.RemoteUser));
        if (route is Refused refused)
        {
            await RejectAsync(phone, refused.StatusCode);
            return;
        }
        await using var phoneMedia = new MediaLeg(await rtp.OpenAsync(IPAddress.Any, ct), AudioCodecs.Preferred, secure: true) { Address = config.AddressFor(phone.Peer) };
        if (route is ToExtension { Extension: var extension })
        {
            var contacts = registrar.Lookup(extension);
            if (contacts.Count == 0)
            {
                await RejectAsync(phone, 480);
                return;
            }
            await using var calleeMedia = new MediaLeg(await rtp.OpenAsync(IPAddress.Any, ct), AudioCodecs.Preferred, secure: true);
            await BridgeAsync(phone, phoneMedia, calleeMedia, [.. contacts.Select(c => (config.AddressFor(c.Peer), (Func<string, SipInvite>)(sdp =>
                new SipInvite(c.Uri, c.Peer, phone.RemoteUser, null, sdp))))], ExtensionRing, ct);
            return;
        }
        var (number, emergency) = (ToHgw)route;
        await using var hgwMedia = new MediaLeg(await rtp.OpenAsync(config.LineBind, ct), [UlawCodec.Codec], secure: false) { Address = config.LineAddress.ToString() };
        // 緊急通報は、かけたときと切れたときの時刻を残す (呼び返しに出るため。時間を切らない)
        if (emergency) MarkEmergency();
        try
        {
            using var busy = Line.Use();
            await BridgeAsync(phone, phoneMedia, hgwMedia, [(hgwMedia.Address, sdp => Line.Invite(number, sdp))], emergency ? null : OutsideRing, ct);
        }
        finally
        {
            if (emergency) MarkEmergency();
        }
    }

    /// <summary>外線。DI で無ければ (テスト) ここで作る</summary>
    OutsideLine Line { get; } = outsideLine ?? new OutsideLine(config);

    /// <summary>緊急通報の時刻を残す。書けなくてもかけるのは止めない</summary>
    void MarkEmergency()
    {
        try
        {
            emergencies.Mark();
        }
        catch (Exception ex)
        {
            log.LogError(ex, "緊急通報の時刻を残せませんでした");
        }
    }

    /// <summary>
    /// 着信の側 (<paramref name="caller"/>) の申し出に答えを用意し、相手の側へ全部同時に INVITE を出し、最初に出たものとつなぐ。
    /// どちらかが切るまで音を渡す。<paramref name="ring"/> の間に誰も出なければ 480 で断る (null なら切らない)
    /// </summary>
    async Task BridgeAsync(ISipDialog caller, MediaLeg callerMedia, MediaLeg calleeMedia, IReadOnlyList<(string Address, Func<string, SipInvite> Invite)> targets, TimeSpan? ring, CancellationToken ct)
    {
        if (caller.RemoteSdp is not { } offer || callerMedia.Answer(offer) is not { } callerAnswer)
        {
            await RejectAsync(caller, 488, callerMedia.Refusal);
            return;
        }
        // 見張りは止めるときも、両側を切り終えるまで回す。音は通話が終わるか止めるときに止める
        using var watch = new CancellationTokenSource();
        using var media = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var events = Channel.CreateUnbounded<(ISipDialog? From, SipDialogEvent Event)>();
        _ = WatchAsync(caller, events.Writer, watch.Token);
        // 呼んだ相手と、その相手に見せた住所
        var forks = new Dictionary<ISipDialog, string>();
        var pumps = new List<Task>();
        var answered = new StrongBox<bool>();
        try
        {
            foreach (var (address, invite) in targets)
            {
                calleeMedia.Address = address;
                try
                {
                    var fork = await ua.InviteAsync(invite(calleeMedia.Offer()), ct);
                    forks[fork] = address;
                    _ = WatchAsync(fork, events.Writer, watch.Token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // 内線の TLS のつながりが切れていた (登録の期限の前) など。ほかの登録先は呼ぶ
                    log.LogInformation("{Target} へ INVITE を出せませんでした: {Message}", LogText.Safe(address), LogText.Safe(ex.Message));
                }
            }
            if (forks.Count == 0)
            {
                await RejectAsync(caller, 480);
                return;
            }
            if (ring is { } limit) _ = SignalAfterAsync(limit, new RingTimedOut(), events.Writer, watch.Token);
            await RunAsync(caller, callerMedia, callerAnswer, calleeMedia, forks, pumps, answered, events, ct, media.Token);
        }
        catch (Exception ex)
        {
            // 途中で失敗した・止めるとき。両側を切る (答える前の着信は 503 で断る)
            if (!ct.IsCancellationRequested) log.LogWarning(ex, "通話 {CallId} が途中で失敗しました", LogText.Safe(caller.CallId));
            if (answered.Value) await HangUpAsync(caller, CancellationToken.None);
            else await RejectAsync(caller, 503);
            foreach (var fork in forks.Keys) await HangUpAsync(fork, CancellationToken.None);
        }
        finally
        {
            // 音を止め終えてから RTP (とコーデック) を閉じる
            await media.CancelAsync();
            await Task.WhenAll(pumps);
            await watch.CancelAsync();
            foreach (var fork in forks.Keys) await fork.DisposeAsync();
        }
    }

    async Task RunAsync(ISipDialog caller, MediaLeg callerMedia, string callerAnswer, MediaLeg calleeMedia, Dictionary<ISipDialog, string> forks,
        List<Task> pumps, StrongBox<bool> answered, Channel<(ISipDialog? From, SipDialogEvent Event)> events, CancellationToken ct, CancellationToken mediaCt)
    {
        var ringing = new List<ISipDialog>(forks.Keys);
        ISipDialog? callee = null;
        var rang = false;
        // 早期のメディアの答えを使った (信頼できる 1xx なら 2xx の SDP は見ない)
        var early = false;
        int? status = null;
        void Pump()
        {
            if (pumps.Count > 0) return;
            pumps.Add(PumpAsync(callerMedia, calleeMedia, events.Writer, mediaCt));
            pumps.Add(PumpAsync(calleeMedia, callerMedia, events.Writer, mediaCt));
        }
        await foreach (var (from, e) in events.Reader.ReadAllAsync(ct))
        {
            if (e is RingTimedOut)
            {
                // 誰も出なかった
                if (callee is not null) continue;
                await RejectAsync(caller, 480);
                foreach (var d in ringing) await HangUpAsync(d, ct);
                return;
            }
            if (from is null)
            {
                // 音を渡せなくなった
                if (callee is null)
                {
                    // 早期のメディアの途中。答える前の着信は 503 で断る
                    await RejectAsync(caller, 503);
                    foreach (var d in ringing) await HangUpAsync(d, ct);
                    return;
                }
                await HangUpAsync(caller, ct);
                await HangUpAsync(callee, ct);
                return;
            }
            if (from == caller)
            {
                switch (e)
                {
                    case SipEnded:
                        foreach (var d in callee is null ? ringing : [callee]) await HangUpAsync(d, ct);
                        return;
                    case SipReoffered r:
                        Reanswer(caller, callerMedia, r.Sdp, events.Writer, ct);
                        break;
                }
                continue;
            }
            if (callee is null)
            {
                switch (e)
                {
                    case SipProvisional { Sdp: { } sdp } when forks.Count == 1 && calleeMedia.ApplyAnswer(sdp):
                        // 早期のメディア (話し中や案内の音)。かけた側にも 183 と答えを返し、音を流し始める。
                        // 複数の登録先を同時に鳴らすときは、どれの音か決まらないので使わない (180 として扱う)
                        early = true;
                        Pump();
                        rang = true;
                        await caller.RingAsync(callerAnswer, ct);
                        break;
                    case SipProvisional when !rang:
                        rang = true;
                        await caller.RingAsync(null, ct);
                        break;
                    case SipReoffered r when early:
                        // 出る前の UPDATE (網のトーキ)。答えて音の行き先を替える
                        Reanswer(from, calleeMedia, r.Sdp, events.Writer, ct);
                        break;
                    case SipReoffered:
                        Respond(() => from.RejectReofferAsync(488, ct).AsTask(), null, events.Writer, ct);
                        break;
                    case SipAnswered a when a.Early ? early : calleeMedia.ApplyAnswer(a.Sdp):
                        callee = from;
                        // 後の re-INVITE の答えには、出た相手に見せた住所を書く
                        calleeMedia.Address = forks[from];
                        foreach (var other in ringing.Where(d => d != from)) await HangUpAsync(other, ct);
                        answered.Value = true;
                        // 音を先に流し、ACK を待つ間も事件を読む
                        Pump();
                        Respond(() => caller.AcceptAsync(callerAnswer, ct).AsTask(), null, events.Writer, ct);
                        break;
                    case SipAnswered:
                        log.LogWarning("{CallId}: 使えない答えの SDP です。切ります", LogText.Safe(from.CallId));
                        await HangUpAsync(from, ct);
                        break;
                    case SipEnded ended:
                        ringing.Remove(from);
                        // 話し中・断ったを先に。転送 (3xx) と認証を求める応答は相手に返さない
                        if (ended.StatusCode is { } code and >= 400 and not (401 or 407) && (status is null || Busy.Contains(code))) status = code;
                        if (ringing.Count == 0)
                        {
                            await RejectAsync(caller, status ?? 480);
                            return;
                        }
                        break;
                }
            }
            else if (from == callee)
            {
                switch (e)
                {
                    case SipEnded:
                        await HangUpAsync(caller, ct);
                        return;
                    case SipReoffered r:
                        Reanswer(callee, calleeMedia, r.Sdp, events.Writer, ct);
                        break;
                }
            }
        }
    }

    /// <summary>re-INVITE (保留・住所の変わり) に答える。合うものが無ければ 488 (と Warning) で断り、前の設定のまま続ける</summary>
    void Reanswer(ISipDialog dialog, MediaLeg leg, string sdp, ChannelWriter<(ISipDialog? From, SipDialogEvent Event)> writer, CancellationToken ct)
    {
        if (leg.Answer(sdp) is { } answer) Respond(() => dialog.AnswerReofferAsync(answer, ct).AsTask(), leg.Revert, writer, ct);
        else Respond(() => dialog.RejectReofferAsync(488, leg.Refusal, ct).AsTask(), null, writer, ct);
    }

    /// <summary>
    /// 最終の応答を返す。200 は ACK が来るまで返らない (長くて 32 秒) ので、事件を読む繰り返しを止めないよう別に回す。
    /// 送れなければ両側を切る (null で知らせる)
    /// </summary>
    void Respond(Func<Task> send, Action? cancelled, ChannelWriter<(ISipDialog? From, SipDialogEvent Event)> writer, CancellationToken ct) => _ = Task.Run(async () =>
    {
        try
        {
            await send();
        }
        catch (InvalidOperationException) when (!ct.IsCancellationRequested)
        {
            // 相手が取り消した (CANCEL)。着信なら終わりは相手の事件で届く。re-INVITE なら前の設定に戻して続ける
            try
            {
                cancelled?.Invoke();
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "取り消された re-INVITE の前の設定に戻せませんでした");
                writer.TryWrite((null, new SipEnded(SipEndReason.Failed)));
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // 止めるとき。両側は BridgeAsync が切る
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "応答を送れませんでした");
            writer.TryWrite((null, new SipEnded(SipEndReason.Failed)));
        }
    }, CancellationToken.None);

    /// <summary>片側の音をもう片側へ渡す (片側が保留にしたら、もう片側へは保留音)。渡せなくなったら null で知らせる</summary>
    async Task PumpAsync(MediaLeg from, MediaLeg to, ChannelWriter<(ISipDialog? From, SipDialogEvent Event)> writer, CancellationToken ct)
    {
        if (await MediaPump.RunAsync(from.Rtp, to.Rtp, log, ct, held: () => from.Held) == PumpEnd.Failed) writer.TryWrite((null, new SipEnded(SipEndReason.Failed)));
    }

    /// <summary>通話の中の知らせ (鳴らす時間が過ぎた)。From は null で流す</summary>
    sealed record RingTimedOut : SipDialogEvent;

    async Task SignalAfterAsync(TimeSpan delay, SipDialogEvent signal, ChannelWriter<(ISipDialog? From, SipDialogEvent Event)> writer, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, time, ct);
            writer.TryWrite((null, signal));
        }
        catch (OperationCanceledException)
        {
        }
    }

    static async Task WatchAsync(ISipDialog dialog, ChannelWriter<(ISipDialog? From, SipDialogEvent Event)> writer, CancellationToken ct)
    {
        try
        {
            await foreach (var e in dialog.Events.ReadAllAsync(ct)) writer.TryWrite((dialog, e));
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>答える前の着信を断る。もう終わっていれば (CANCEL と行き違い) 何もしない</summary>
    async Task RejectAsync(ISipDialog dialog, int status, int? warning = null)
    {
        try
        {
            await dialog.RejectAsync(status, warning, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            log.LogInformation("{CallId} を断れませんでした: {Message}", LogText.Safe(dialog.CallId), LogText.Safe(ex.Message));
        }
    }

    async Task HangUpAsync(ISipDialog dialog, CancellationToken ct)
    {
        try
        {
            await dialog.HangUpAsync(ct);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            log.LogInformation("{CallId} を切れませんでした: {Message}", LogText.Safe(dialog.CallId), LogText.Safe(ex.Message));
        }
    }
}
