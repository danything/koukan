using System.Net;
using System.Runtime.CompilerServices;
using System.Net.Sockets;
using System.Threading.Channels;
using Koukan.Codecs;
using Koukan.Media.Rtp;
using Koukan.Sip;

namespace Koukan.Phones;

/// <summary>
/// 内線と Asterisk の間の通話 (B2BUA。docs/architecture.md の「段階 3 の Asterisk とのつなぎ」)。
/// Asterisk から (トランクの UDP) の INVITE は、宛先の内線の登録先へ全部同時に INVITE を出し、最初に出たものとつなぐ。
/// 内線から (TLS) の INVITE は、Asterisk の <c>from-koukan</c> へ INVITE を出す。
/// 音は両側の RTP を 1 つずつ持ち、片方の ReadAsync をもう片方の Send に渡す (内線の側の Opus・SRTP と、Asterisk の側の μ-law を変換する)
/// </summary>
public sealed class PhoneSwitch(ISipUserAgent ua, IRegistrar registrar, IRtpSessionFactory rtp, PhoneConfig config, ILogger<PhoneSwitch> log) : BackgroundService
{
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
            if (dialog.Peer.Transport == SipTransportKind.Udp) await FromAsteriskAsync(dialog, ct);
            else await FromPhoneAsync(dialog, ct);
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) log.LogWarning(ex, "通話 {CallId} が途中で失敗しました", dialog.CallId);
            // つなぐ前の失敗 (RTP のポートが尽きたなど)。487 は CANCEL への応答なので 503 で断る
            await RejectAsync(dialog, 503);
        }
        finally
        {
            await dialog.DisposeAsync();
        }
    }

    /// <summary>Asterisk (ARI が <c>PJSIP/&lt;内線&gt;@koukan</c> で呼んだ) から内線へ</summary>
    async Task FromAsteriskAsync(ISipDialog trunk, CancellationToken ct)
    {
        // トランクは 127.0.0.1 だけで待つ。念のため送り元も見る
        if (!IPAddress.IsLoopback(trunk.Peer.EndPoint.Address))
        {
            await RejectAsync(trunk, 403);
            return;
        }
        var extension = trunk.LocalUser;
        if (!config.Extensions.Contains(extension))
        {
            await RejectAsync(trunk, 404);
            return;
        }
        var contacts = registrar.Lookup(extension);
        if (contacts.Count == 0)
        {
            await RejectAsync(trunk, 480);
            return;
        }
        await using var trunkMedia = new MediaLeg(await rtp.OpenAsync(IPAddress.Loopback, ct), [UlawCodec.Codec], secure: false);
        await using var phoneMedia = new MediaLeg(await rtp.OpenAsync(IPAddress.Any, ct), AudioCodecs.Preferred, secure: true);
        var targets = contacts.Select(c => (Address: AddressFor(c.Peer), Invite: (Func<string, SipInvite>)(sdp =>
            new SipInvite(c.Uri, c.Peer, trunk.RemoteUser, trunk.RemoteDisplayName, sdp)))).ToList();
        await BridgeAsync(trunk, trunkMedia, phoneMedia, targets, ct);
    }

    /// <summary>内線 (登録で認証済み) から Asterisk の <c>from-koukan</c> へ。外線・内線どうし・緊急通報の決まりは dialplan が持つ</summary>
    async Task FromPhoneAsync(ISipDialog phone, CancellationToken ct)
    {
        var number = phone.LocalUser;
        if (number.Length == 0 || !number.All(c => char.IsAsciiDigit(c) || c is '*' or '#' or '+'))
        {
            await RejectAsync(phone, 404);
            return;
        }
        await using var phoneMedia = new MediaLeg(await rtp.OpenAsync(IPAddress.Any, ct), AudioCodecs.Preferred, secure: true) { Address = AddressFor(phone.Peer) };
        await using var trunkMedia = new MediaLeg(await rtp.OpenAsync(IPAddress.Loopback, ct), [UlawCodec.Codec], secure: false);
        var asterisk = new SipPeer(SipTransportKind.Udp, config.Asterisk);
        await BridgeAsync(phone, phoneMedia, trunkMedia, [(trunkMedia.Address, sdp =>
            new SipInvite($"sip:{number.Replace("#", "%23", StringComparison.Ordinal)}@{config.Asterisk}", asterisk, phone.RemoteUser, null, sdp))], ct);
    }

    /// <summary>
    /// 着信の側 (<paramref name="caller"/>) の申し出に答えを用意し、相手の側へ全部同時に INVITE を出し、最初に出たものとつなぐ。
    /// どちらかが切るまで音を渡す
    /// </summary>
    async Task BridgeAsync(ISipDialog caller, MediaLeg callerMedia, MediaLeg calleeMedia, IReadOnlyList<(string Address, Func<string, SipInvite> Invite)> targets, CancellationToken ct)
    {
        if (callerMedia.Answer(caller.RemoteSdp!) is not { } callerAnswer)
        {
            await RejectAsync(caller, 488);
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
                    log.LogInformation("{Target} へ INVITE を出せませんでした: {Message}", address, ex.Message);
                }
            }
            if (forks.Count == 0)
            {
                await RejectAsync(caller, 480);
                return;
            }
            await RunAsync(caller, callerMedia, callerAnswer, calleeMedia, forks, pumps, answered, events, ct, media.Token);
        }
        catch (Exception ex)
        {
            // 途中で失敗した・止めるとき。両側を切る (答える前の着信は 503 で断る)
            if (!ct.IsCancellationRequested) log.LogWarning(ex, "通話 {CallId} が途中で失敗しました", caller.CallId);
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
        int? status = null;
        void Pump()
        {
            if (pumps.Count > 0) return;
            pumps.Add(PumpAsync(callerMedia.Rtp, calleeMedia.Rtp, events.Writer, mediaCt));
            pumps.Add(PumpAsync(calleeMedia.Rtp, callerMedia.Rtp, events.Writer, mediaCt));
        }
        await foreach (var (from, e) in events.Reader.ReadAllAsync(ct))
        {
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
                    case SipProvisional { Sdp: { } early } when forks.Count == 1 && calleeMedia.ApplyAnswer(early):
                        // 早期のメディア (話し中や案内の音)。かけた側にも 183 と答えを返し、音を流し始める。
                        // 複数の登録先を同時に鳴らすときは、どれの音か決まらないので使わない (180 として扱う)
                        Pump();
                        rang = true;
                        await caller.RingAsync(callerAnswer, ct);
                        break;
                    case SipProvisional when !rang:
                        rang = true;
                        await caller.RingAsync(null, ct);
                        break;
                    case SipAnswered a when calleeMedia.ApplyAnswer(a.Sdp):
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
                        log.LogWarning("{CallId}: 使えない答えの SDP です。切ります", from.CallId);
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

    /// <summary>re-INVITE (保留・住所の変わり) に答える。合うものが無ければ 488 で断り、前の設定のまま続ける</summary>
    void Reanswer(ISipDialog dialog, MediaLeg leg, string sdp, ChannelWriter<(ISipDialog? From, SipDialogEvent Event)> writer, CancellationToken ct)
    {
        if (leg.Answer(sdp) is { } answer) Respond(() => dialog.AnswerReofferAsync(answer, ct).AsTask(), leg.Revert, writer, ct);
        else Respond(() => dialog.RejectReofferAsync(488, ct).AsTask(), null, writer, ct);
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

    /// <summary>片側の音をもう片側へ渡す (受ける側の 20 ms の時計で回る)。DTMF も渡す</summary>
    async Task PumpAsync(IRtpSession from, IRtpSession to, ChannelWriter<(ISipDialog? From, SipDialogEvent Event)> writer, CancellationToken ct)
    {
        var dtmf = Task.Run(async () =>
        {
            await foreach (var d in from.Dtmf.ReadAllAsync(ct))
            {
                try
                {
                    await to.SendDtmfAsync(d.Digit, ct);
                }
                catch (InvalidOperationException ex)
                {
                    // 相手が telephone-event を持たない。ボタンは捨て、次も試す
                    log.LogInformation("DTMF を渡せませんでした: {Message}", ex.Message);
                }
            }
        }, ct);
        try
        {
            var frame = new short[AudioFrame.Samples];
            while (!ct.IsCancellationRequested)
            {
                await from.ReadAsync(frame, ct);
                to.Send(frame);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "音を渡せなくなりました");
            writer.TryWrite((null, new SipEnded(SipEndReason.Failed)));
        }
        try
        {
            await dtmf;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "DTMF を渡せなくなりました");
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
    async Task RejectAsync(ISipDialog dialog, int status)
    {
        try
        {
            await dialog.RejectAsync(status, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            log.LogInformation("{CallId} を断れませんでした: {Message}", dialog.CallId, ex.Message);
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
            log.LogInformation("{CallId} を切れませんでした: {Message}", dialog.CallId, ex.Message);
        }
    }

    /// <summary>内線の SDP に書くこちらの住所。LAN の中の相手には LAN の住所、外 (SIPIS) からは外から見た住所</summary>
    string AddressFor(SipPeer peer) =>
        (config.ExternalAddress is { } external && !IsPrivate(peer.EndPoint.Address) ? external : config.LocalAddress).ToString();

    static bool IsPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily != AddressFamily.InterNetwork) return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && (b[1] & 0xF0) == 16) || (b[0] == 192 && b[1] == 168) || (b[0] == 100 && (b[1] & 0xC0) == 64);
    }
}
