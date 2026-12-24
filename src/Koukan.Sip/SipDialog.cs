using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Channels;

namespace Koukan.Sip;

/// <summary>1 つの通話のダイアログ (RFC 3261 の 12 章〜15 章)。着信 (UAS) と発信 (UAC) の両方</summary>
internal sealed class SipDialog : ISipDialog
{
    enum State { Early, Confirmed, Ended }

    readonly SipUserAgent ua;
    readonly SipTransactionLayer layer;
    readonly ISipTransport transport;
    readonly Channel<SipDialogEvent> events = Channel.CreateUnbounded<SipDialogEvent>();
    readonly Lock gate = new();
    readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    State state = State.Early;

    /// <summary>こちらの側 (送る要求の From。tag つき)</summary>
    readonly string localHeader;

    /// <summary>相手の側 (送る要求の To。tag が分かったら tag つき)</summary>
    string remoteHeader;
    string remoteTarget;
    List<string> routeSet = [];
    uint localCseq = 1;
    uint remoteCseq;
    SipPeer peer;

    /// <summary>最後に切れたつながり</summary>
    string? closedConnection;

    /// <summary>送った 2xx への ACK を待つ (着信の 200 と re-INVITE の 200)</summary>
    TaskCompletionSource<bool>? ackWait;
    uint ackCseq;
    SipServerTransaction? reoffer;

    /// <summary>答えていない re-INVITE の Contact。200 で答えたときだけ remoteTarget にする (断ったら変えない、RFC 6141 の 4 章)</summary>
    string? reofferTarget;

    // 発信
    SipMessage? invite;
    /// <summary>401・407 に答える資格 (発信は <see cref="SipInvite.Account"/>、UDP の着信は登録先の資格)。INVITE と BYE にそれぞれ 1 回だけ答える</summary>
    SipAccount? account;
    bool authorized;
    SipClientTransaction? inviteTx;
    bool provisional;
    bool cancelRequested;
    bool cancelSent;
    SipMessage? ack2xx;
    /// <summary>最後に PRACK を返した信頼できる 1xx の RSeq (RFC 3262)</summary>
    uint? rseq;
    /// <summary>信頼できる 1xx の SDP で申し出に答えてもらった (2xx の SDP は見ない。早期の UPDATE を受ける)</summary>
    bool earlyAnswered;

    /// <summary>セッションタイマ (更新を送るか、来なければ切る)。張り直すたびに前のものを止める</summary>
    CancellationTokenSource? sessionTimer;
    /// <summary>422 で受けた Min-SE。更新の UPDATE に付ける (RFC 4028 の 7.4)</summary>
    int minSE;

    /// <summary>セッションタイマを使うか。網 (UDP) の通話だけ。内線 (TLS) には使わない</summary>
    bool Timers => ua.SessionTimers && transport.Kind == SipTransportKind.Udp;

    SipDialog(SipUserAgent ua, ISipTransport transport, SipPeer peer, string callId, string localTag, string localHeader, string remoteHeader, string remoteTarget)
    {
        this.ua = ua;
        layer = ua.Layer;
        this.transport = transport;
        this.peer = peer;
        CallId = callId;
        LocalTag = localTag;
        this.localHeader = localHeader;
        this.remoteHeader = remoteHeader;
        this.remoteTarget = remoteTarget;
    }

    /// <summary>届いた INVITE から (認証は済ませてある)</summary>
    public static SipDialog Incoming(SipUserAgent ua, SipServerTransaction tx, string? extension)
    {
        var r = tx.Request;
        var from = SipSyntax.ParseNameAddr(r.Headers.Get("From")!)!;
        var localTag = SipBuild.NewTag();
        // UDP (HGW) は相手の番号を P-Asserted-Identity で知らせる (無ければ From)。内線 (TLS) は認証した内線番号
        var asserted = extension is null && r.Headers.Get("P-Asserted-Identity") is { } pai ? SipSyntax.ParseNameAddr(SipSyntax.SplitList(pai)[0]) : null;
        // 非通知 (Privacy: id・user・header か、From が anonymous) なら、PAI に番号があっても使わない (RFC 3323・3325)
        var withheld = extension is null && Withheld(r, from);
        return new SipDialog(ua, ua.Layer.Transport(tx.Peer.Transport), tx.Peer, r.Headers.Get("Call-ID")!, localTag,
            r.Headers.Get("To")! + ";tag=" + localTag, r.Headers.Get("From")!, SipBuild.ContactUri(r)!)
        {
            InviteTransaction = tx,
            account = tx.Peer.Transport == SipTransportKind.Udp ? ua.UdpAccount : null,
            remoteCseq = SipBuild.CSeq(r).Number,
            routeSet = [.. r.Headers.GetAll("Record-Route").SelectMany(SipSyntax.SplitList)],
            RemoteUser = withheld ? "" : extension ?? (asserted is null ? null : SipSyntax.NumberOf(asserted)) ?? SipSyntax.ParseUri(from.Uri)?.User ?? "",
            RemoteDisplayName = withheld ? null : asserted?.DisplayName ?? from.DisplayName,
            LocalUser = SipSyntax.ParseUri(r.RequestUri!)?.User ?? "",
            RemoteSdp = Encoding.UTF8.GetString(r.Body.Span),
        };
    }

    /// <summary>相手が番号を隠したか。Privacy に id・user・header があるか、From が anonymous (RFC 3323 の 4.1.1)</summary>
    static bool Withheld(SipMessage r, SipNameAddr from)
    {
        var privacy = r.Headers.GetAll("Privacy").SelectMany(v => v.Split([';', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        if (privacy.Any(p => p.Equals("id", StringComparison.OrdinalIgnoreCase) || p.Equals("user", StringComparison.OrdinalIgnoreCase) || p.Equals("header", StringComparison.OrdinalIgnoreCase)))
            return true;
        var uri = SipSyntax.ParseUri(from.Uri);
        return string.Equals(uri?.User, "anonymous", StringComparison.OrdinalIgnoreCase) || string.Equals(uri?.Host, "anonymous.invalid", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>送る INVITE から (<see cref="Start"/> で送る)</summary>
    public static SipDialog Outgoing(SipUserAgent ua, SipInvite i)
    {
        var transport = ua.Layer.Transport(i.To.Transport);
        var localTag = SipBuild.NewTag();
        var display = i.FromDisplayName is { } name ? SipUserAgent.Quote(name) + " " : "";
        var d = new SipDialog(ua, transport, i.To, SipBuild.NewCallId(), localTag,
            // HGW へは登録と同じ名乗り (sip:内線番号@HGW)
            $"{display}<sip:{i.FromUser}@{i.Account?.Host ?? transport.Host}>;tag={localTag}", $"<{i.RequestUri}>", i.RequestUri)
        {
            RemoteUser = SipSyntax.ParseUri(i.RequestUri)?.User ?? "",
            LocalUser = i.FromUser,
            account = i.Account,
            // 2xx の Record-Route が来たらそちらにする (RFC 3608 の 6 章)
            routeSet = [.. i.Route ?? []],
        };
        var m = d.NewRequest("INVITE", 1);
        m.Headers.Add("Contact", $"<{SipUserAgent.ContactUri(transport, i.FromUser)}>");
        m.Headers.Add("Allow", ua.Allows);
        if (ua.SessionTimers && transport.Kind == SipTransportKind.Udp) SipSessionTimer.Offer(m, SipSessionTimer.DefaultInterval, withRefresher: false);
        if (ua.Prack && transport.Kind == SipTransportKind.Udp) m.Headers.Set("Supported", m.Headers.Get("Supported") is { } s ? s + ", 100rel" : "100rel");
        // 網は P-Preferred-Identity の無い発信を 403 で断る (公開の実装 3 つで同じ)。名乗りは登録と同じ番号
        if (i.Account?.Domain is { } domain) m.Headers.Add("P-Preferred-Identity", $"<sip:{i.FromUser}@{domain}>");
        if (i.Privacy is { } privacy) m.Headers.Add("Privacy", privacy);
        m.Headers.Add("Content-Type", "application/sdp");
        m.Body = SipUserAgent.Body(i.Sdp);
        d.invite = m;
        return d;
    }

    public string CallId { get; }

    public string LocalTag { get; }

    /// <summary>通話を始めた端末 (<see cref="SipContact.CallId"/>)。まだ登録していなければ null</summary>
    internal string? Device { get; set; }

    public string RemoteUser { get; private init; } = "";

    public string? RemoteDisplayName { get; private init; }

    public string LocalUser { get; private init; } = "";

    public SipPeer Peer
    {
        get
        {
            lock (gate) return peer;
        }
    }

    public string? RemoteSdp { get; private init; }

    public ChannelReader<SipDialogEvent> Events => events.Reader;

    /// <summary>着信の INVITE のトランザクション (CANCEL で探す)</summary>
    internal SipServerTransaction? InviteTransaction { get; private init; }

    /// <summary>答えていない re-INVITE (CANCEL で探す)</summary>
    internal SipServerTransaction? Reoffer
    {
        get
        {
            lock (gate) return reoffer;
        }
    }

    /// <summary>ダイアログの要求が、同じ相手 (TLS なら同じクライアント証明書) から来たか</summary>
    internal bool SamePeer(SipPeer p)
    {
        lock (gate) return SipUserAgent.SameSender(peer, p);
    }

    /// <summary>こちらの Contact</summary>
    string LocalContact => $"<{SipUserAgent.ContactUri(transport, LocalUser.Length > 0 ? LocalUser : "koukan")}>";

    /// <summary>発信の応答の Record-Route から、要求の Route (逆の順。RFC 3261 の 12.1.2)</summary>
    static List<string> RoutesOf(SipMessage response) => [.. response.Headers.GetAll("Record-Route").SelectMany(SipSyntax.SplitList).Reverse()];

    /// <summary>2xx への ACK。INVITE と同じ CSeq の番号と資格 (RFC 3261 の 13.2.2.4)</summary>
    SipMessage Ack(SipMessage? fork = null)
    {
        var m = NewRequest("ACK", SipBuild.CSeq(invite!).Number, fork: fork);
        foreach (var name in (string[])["Authorization", "Proxy-Authorization"])
            if (invite!.Headers.Get(name) is { } credentials) m.Headers.Add(name, credentials);
        return m;
    }

    /// <param name="fork">別のダイアログを作った 2xx。To・宛先・Route をこのダイアログでなくそこから取る (RFC 3261 の 13.2.2.4)</param>
    SipMessage NewRequest(string method, uint cseq, string? to = null, SipMessage? fork = null)
    {
        var m = new SipMessage { Method = method, RequestUri = (fork is null ? null : SipBuild.ContactUri(fork)) ?? remoteTarget };
        m.Headers.Add("Via", ua.Via(transport));
        m.Headers.Add("Max-Forwards", "70");
        foreach (var route in fork is null ? routeSet : RoutesOf(fork)) m.Headers.Add("Route", route);
        m.Headers.Add("From", localHeader);
        m.Headers.Add("To", fork?.Headers.Get("To") ?? to ?? remoteHeader);
        m.Headers.Add("Call-ID", CallId);
        m.Headers.Add("CSeq", $"{cseq} {method}");
        return m;
    }

    void Emit(SipDialogEvent e)
    {
        lock (gate)
            if (state != State.Ended) events.Writer.TryWrite(e);
    }

    /// <summary>終える (<see cref="SipEnded"/> を出して閉じる)。前の状態を返す (もう終わっていたら Ended)。earlyOnly なら Early のときだけ終える</summary>
    State End(SipEndReason reason, int? code = null, bool earlyOnly = false)
    {
        State was;
        SipServerTransaction? pendingReoffer;
        bool waitingAck;
        lock (gate)
        {
            was = state;
            if (was == State.Ended || (earlyOnly && was != State.Early)) return was;
            state = State.Ended;
            pendingReoffer = reoffer;
            reoffer = null;
            waitingAck = ackWait is { Task.IsCompleted: false };
            events.Writer.TryWrite(new SipEnded(reason, code));
            events.Writer.TryComplete();
        }
        ended.TrySetResult();
        StopSessionTimer();
        // 2xx への ACK を待っている間は、ACK が届くように残す (WaitAckAsync が消す)
        if (!waitingAck) ua.Remove(this);
        // 答えていない INVITE (着信の最初のものと re-INVITE) を残さない
        if (pendingReoffer is not null) _ = SipTransactionLayer.RespondQuietlyAsync(pendingReoffer, 487);
        if (InviteTransaction is { } tx && was == State.Early) _ = RespondQuietlyAsync(tx, 487);
        return was;
    }

    /// <summary>相手の側で終わった。鳴らしている発信は INVITE のトランザクションも捨てる (1xx の後は時間切れが無い)</summary>
    void EndRemotely(SipEndReason reason)
    {
        if (End(reason) == State.Early) inviteTx?.Abandon();
    }

    async Task RespondQuietlyAsync(SipServerTransaction tx, int code)
    {
        try
        {
            if (!tx.IsFinal) await tx.RespondAsync(InviteResponse(tx, code), layer.Stopping);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException or System.Net.Sockets.SocketException)
        {
        }
    }

    // ---- 着信 (UAS) ----

    SipMessage InviteResponse(SipServerTransaction tx, int code, string? sdp = null)
    {
        var m = SipBuild.Response(tx.Request, code, LocalTag);
        if (code < 300)
        {
            foreach (var rr in tx.Request.Headers.GetAll("Record-Route")) m.Headers.Add("Record-Route", rr);
            m.Headers.Add("Contact", LocalContact);
            // 1xx と 2xx に Allow (UNI 別表 1 の付表 ii-10 の 2)
            m.Headers.Add("Allow", ua.Allows);
        }
        if (sdp is not null)
        {
            m.Headers.Add("Content-Type", "application/sdp");
            m.Body = SipUserAgent.Body(sdp);
        }
        return m;
    }

    SipServerTransaction IncomingTx() => InviteTransaction ?? throw new InvalidOperationException("着信ではない");

    public async ValueTask RingAsync(string? sdp, CancellationToken ct)
    {
        var tx = IncomingTx();
        lock (gate)
            if (state != State.Early || tx.IsFinal) return;
        try
        {
            await tx.RespondAsync(InviteResponse(tx, sdp is null ? 180 : 183, sdp), ct);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            // CANCEL か AcceptAsync と行き違ってもう最終の応答を返した、かつながりが切れた (1xx は捨ててよい)
        }
    }

    public async ValueTask AcceptAsync(string sdp, CancellationToken ct)
    {
        var tx = IncomingTx();
        var ok = InviteResponse(tx, 200, sdp);
        var timer = Timers ? SipSessionTimer.Answer(tx.Request, ok, start: true) : null;
        TaskCompletionSource<bool> wait;
        lock (gate)
        {
            if (state != State.Early || tx.IsFinal) throw new InvalidOperationException("もう答えたか終わった");
            state = State.Confirmed;
            ackCseq = SipBuild.CSeq(tx.Request).Number;
            ackWait = wait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        await SendOkAsync(tx, ok, wait);
        ApplySessionTimer(timer);
        // 再送と時間切れは呼ぶ側の ct で止めない。終わったら (BYE・切った) 待たない
        await Task.WhenAny(WaitAckAsync(ok, wait), ended.Task).WaitAsync(ct);
    }

    /// <summary>2xx を送る。呼ぶ側の ct では止めない (止めると ACK を待ったまま残る)。送れなければ Failed で終える</summary>
    async Task SendOkAsync(SipServerTransaction tx, SipMessage ok, TaskCompletionSource<bool> wait)
    {
        try
        {
            await tx.RespondAsync(ok, layer.Stopping);
        }
        catch when (tx.Peer.ConnectionId is not null)
        {
            // TLS はつなぎ直しを待つ。WaitAckAsync が新しいつながりへ送り直し、64*T1 で BYE と Failed
        }
        catch
        {
            wait.TrySetResult(false);
            End(SipEndReason.Failed);
            // 送る間に切られていたら End は消さないので、ここで消す
            ua.Remove(this);
            throw;
        }
    }

    /// <summary>2xx を ACK が来るまで再送する (RFC 3261 の 13.3.1.4。TLS でも)。来なければ BYE で切る</summary>
    async Task WaitAckAsync(SipMessage ok, TaskCompletionSource<bool> wait)
    {
        var t = layer.Timers;
        var started = Stopwatch.GetTimestamp();
        var interval = t.T1;
        try
        {
            while (!wait.Task.IsCompleted)
            {
                var left = t.Timeout - Stopwatch.GetElapsedTime(started);
                if (left <= TimeSpan.Zero)
                {
                    // 切った後なら ByeAfterAckAsync が BYE を出す
                    wait.TrySetResult(false);
                    if (End(SipEndReason.Failed) != State.Ended) SendBye();
                    return;
                }
                await Task.WhenAny(wait.Task, Task.Delay(interval > left ? left : interval, layer.Stopping));
                layer.Stopping.ThrowIfCancellationRequested();
                if (!wait.Task.IsCompleted) await layer.SendQuietlyAsync(ok, Peer);
                interval = interval * 2 > t.T2 ? t.T2 : interval * 2;
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            bool over;
            lock (gate) over = state == State.Ended;
            if (over) ua.Remove(this);
        }
    }

    internal void OnAck(SipMessage ack)
    {
        lock (gate)
            if (SipBuild.CSeq(ack).Number != ackCseq) return;
        ackWait?.TrySetResult(true);
    }

    public ValueTask RejectAsync(int statusCode, CancellationToken ct) => RejectAsync(statusCode, null, ct);

    public async ValueTask RejectAsync(int statusCode, int? warning, CancellationToken ct)
    {
        var tx = IncomingTx();
        lock (gate)
        {
            if (state != State.Early || tx.IsFinal) throw new InvalidOperationException("もう答えたか終わった");
            // End に 487 を返させない
            state = State.Confirmed;
        }
        End(SipEndReason.LocalHangUp);
        await tx.RespondAsync(Warn(InviteResponse(tx, statusCode), warning), ct);
    }

    /// <summary>Warning を付ける (warn-agent はこちらの住所)</summary>
    SipMessage Warn(SipMessage m, int? warning)
    {
        if (warning is { } code) m.Headers.Add("Warning", string.Create(CultureInfo.InvariantCulture, $"{code} {transport.Host} \"{SipBuild.WarningText(code)}\""));
        return m;
    }

    /// <summary>CANCEL が届いた (着信の INVITE か re-INVITE)</summary>
    internal void OnCancel(SipServerTransaction canceled)
    {
        if (canceled == InviteTransaction)
        {
            // End が 487 を返す。AcceptAsync と行き違ったら、200 が先に出ていて何もしない (状態を見るのは End のロックの中)
            End(SipEndReason.RemoteHangUp, earlyOnly: true);
            return;
        }
        lock (gate)
        {
            if (reoffer != canceled) return;
            reoffer = null;
        }
        _ = SipTransactionLayer.RespondQuietlyAsync(canceled, 487);
    }

    /// <summary>ダイアログの中の要求 (BYE・re-INVITE・OPTIONS)</summary>
    internal async ValueTask OnRequestAsync(SipServerTransaction tx, CancellationToken ct)
    {
        var r = tx.Request;
        var number = SipBuild.CSeq(r).Number;
        lock (gate)
        {
            if (number <= remoteCseq) number = 0;
            else
            {
                remoteCseq = number;
                // 内線がつなぎ直したら、新しいつながりへ送る
                peer = tx.Peer;
            }
        }
        if (number == 0)
        {
            await tx.RespondAsync(SipBuild.Response(r, 500), ct);
            return;
        }
        switch (r.Method)
        {
            case "BYE":
                EndRemotely(SipEndReason.RemoteHangUp);
                await tx.RespondAsync(SipBuild.Response(r, 200), ct);
                break;
            case "INVITE":
            case "UPDATE":
                await OnReInviteAsync(tx, ct);
                break;
            case "PRACK":
                // こちらの 1xx は信頼できるものにしないので、合う 1xx は無い (RFC 3262 の 3 章)
                await tx.RespondAsync(SipBuild.Response(r, 481), ct);
                break;
            case "OPTIONS":
                var ok = SipBuild.Response(r, 200);
                ok.Headers.Add("Allow", ua.Allows);
                await tx.RespondAsync(ok, ct);
                break;
            default:
                await tx.RespondAsync(SipBuild.Response(r, 501), ct);
                break;
        }
    }

    /// <summary>re-INVITE と UPDATE (RFC 3311)。SDP があれば <see cref="SipReoffered"/> で答えを待ち、SDP の無い UPDATE (タイマの更新) にはすぐ 200</summary>
    async ValueTask OnReInviteAsync(SipServerTransaction tx, CancellationToken ct)
    {
        var r = tx.Request;
        if (Timers && SipSessionTimer.TooBrief(r) is { } brief)
        {
            await tx.RespondAsync(brief, ct);
            return;
        }
        var update = r.Method == "UPDATE";
        if (update && !SipUserAgent.IsSdp(r))
        {
            bool confirmed;
            lock (gate)
            {
                confirmed = state == State.Confirmed;
                // UPDATE は相手の宛先を替える (RFC 3311 の 5.2)
                if (confirmed) remoteTarget = SipBuild.ContactUri(r) ?? remoteTarget;
            }
            var ok = SipBuild.Response(r, 200);
            ok.Headers.Add("Contact", LocalContact);
            var timer = Timers ? SipSessionTimer.Answer(r, ok, confirmed) : null;
            await tx.RespondAsync(ok, ct);
            ApplySessionTimer(timer);
            return;
        }
        int? refuse = null;
        lock (gate)
        {
            // UPDATE は ACK が無いので、2xx への ACK を待っていても受ける。信頼できる 1xx で答えが済んだ発信なら、出る前の UPDATE (網のトーキ) も受ける (RFC 3311 の 5.1)
            var open = state == State.Confirmed || (update && state == State.Early && earlyAnswered);
            if (!open || reoffer is not null || (!update && ackWait is { Task.IsCompleted: false })) refuse = update ? 500 : 491;
            else if (!SipUserAgent.IsSdp(r)) refuse = 488;
            else
            {
                reoffer = tx;
                reofferTarget = SipBuild.ContactUri(r);
            }
        }
        if (refuse is { } code)
        {
            var refused = SipBuild.Response(r, code);
            // 答えていない申し出があるときの UPDATE は 500 と 0〜10 秒の Retry-After (RFC 3311 の 5.2)
            if (code == 500) refused.Headers.Add("Retry-After", Random.Shared.Next(0, 11).ToString(CultureInfo.InvariantCulture));
            await tx.RespondAsync(refused, ct);
            return;
        }
        Emit(new SipReoffered(Encoding.UTF8.GetString(r.Body.Span)));
    }

    public async ValueTask AnswerReofferAsync(string sdp, CancellationToken ct)
    {
        SipServerTransaction tx;
        TaskCompletionSource<bool>? wait = null;
        bool confirmed;
        lock (gate)
        {
            tx = reoffer ?? throw new InvalidOperationException("re-INVITE が無い");
            reoffer = null;
            if (reofferTarget is { } target) remoteTarget = target;
            confirmed = state == State.Confirmed;
            if (tx.Request.Method == "INVITE")
            {
                ackCseq = SipBuild.CSeq(tx.Request).Number;
                ackWait = wait = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        var ok = InviteResponse(tx, 200, sdp);
        // 出る前の UPDATE ではセッションタイマを張らない (張るのは 2xx から)
        var timer = Timers ? SipSessionTimer.Answer(tx.Request, ok, confirmed) : null;
        if (wait is null)
        {
            // UPDATE には ACK が来ない
            await tx.RespondAsync(ok, ct);
            ApplySessionTimer(timer);
            return;
        }
        await SendOkAsync(tx, ok, wait);
        ApplySessionTimer(timer);
        await Task.WhenAny(WaitAckAsync(ok, wait), ended.Task).WaitAsync(ct);
    }

    public ValueTask RejectReofferAsync(int statusCode, CancellationToken ct) => RejectReofferAsync(statusCode, null, ct);

    public async ValueTask RejectReofferAsync(int statusCode, int? warning, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(statusCode, 300);
        SipServerTransaction tx;
        lock (gate)
        {
            tx = reoffer ?? throw new InvalidOperationException("re-INVITE が無い");
            reoffer = null;
        }
        try
        {
            await tx.RespondAsync(Warn(SipBuild.Response(tx.Request, statusCode), warning), ct);
        }
        catch (IOException) when (tx.Peer.ConnectionId is not null)
        {
            // TLS のつながりが切れた。通話を終えるかは、つながりの見張り (OnConnectionClosed) が決める
        }
    }

    /// <summary>
    /// 同じ証明書の内線が登録した。この通話の端末のつなぎ直しならそちらへ送る。
    /// SIPIS も同じ証明書で登録し直すので、今のつながりが切れるまではほかの端末へ移さない。
    /// 網を移った端末は古いつながりが切れたと分かる (TCP のキープアライブで数分) 前に登録し、その後 64*T1 のうちにまた登録するとは限らないので、同じ端末ならすぐ移す
    /// </summary>
    internal void Rebind(SipContact c)
    {
        lock (gate)
        {
            if (peer.ClientCertificate is not { } cert || c.Peer.ClientCertificate?.Thumbprint != cert.Thumbprint) return;
            // 登録より先にかけてきた
            if (c.Peer.ConnectionId == peer.ConnectionId) Device ??= c.CallId;
            else if (c.CallId == Device || peer.ConnectionId == closedConnection) peer = c.Peer;
        }
    }

    /// <summary>TLS のつながりが切れた。64*T1 のうちに内線がつなぎ直さなければ Failed にする</summary>
    internal void OnConnectionClosed(string connectionId)
    {
        lock (gate) closedConnection = connectionId;
        _ = layer.AfterAsync(layer.Timers.Timeout, layer.Stopping, () =>
        {
            if (Peer.ConnectionId == connectionId) EndRemotely(SipEndReason.Failed);
        });
    }

    // ---- 発信 (UAC) ----

    internal void Start()
    {
        var tx = layer.Send(invite!, peer, OnInviteResponse, () => End(SipEndReason.Failed));
        lock (gate) inviteTx = tx;
    }

    void OnInviteResponse(SipReceived received)
    {
        var r = received.Message;
        var code = r.StatusCode;
        if (code < 200)
        {
            bool cancel;
            SipMessage? prack = null;
            // 答えが済んだ後の 1xx の SDP は同じものの繰り返し (RFC 6337)。出る前の UPDATE で替えた行き先を戻さないよう渡さない
            bool answered;
            lock (gate)
            {
                answered = earlyAnswered;
                // 信頼できる 1xx の再送と、飛ばした RSeq のものは捨てる (RFC 3262 の 4 章)
                if (code > 100 && Reliable(r) is { } n)
                {
                    if (rseq is { } last && n != last + 1) return;
                    rseq = n;
                    prack = Prack(r, n);
                }
                // 100 でも CANCEL を送ってよい (RFC 3261 の 9.1)
                provisional = true;
                if (code > 100 && SipSyntax.ParseNameAddr(r.Headers.Get("To")!)!.Tag is not null) remoteHeader = r.Headers.Get("To")!;
                cancel = cancelRequested && !cancelSent;
                cancelSent |= cancel;
            }
            if (prack is not null) layer.Send(prack, Peer, _ => { }, () => { });
            if (cancel) SendCancel();
            if (code > 100) Emit(new SipProvisional(code, !answered && SipUserAgent.IsSdp(r) ? Encoding.UTF8.GetString(r.Body.Span) : null));
            return;
        }
        if (code >= 300)
        {
            if (code is 401 or 407 && Reauthorize(r)) return;
            End(SipEndReason.Rejected, code);
            return;
        }
        var toHeader = r.Headers.Get("To")!;
        var toTag = SipSyntax.ParseNameAddr(toHeader)!.Tag;
        SipMessage ack;
        var first = false;
        var hangUp = false;
        SipMessage? forkedBye = null;
        lock (gate)
        {
            if (ack2xx is null)
            {
                remoteHeader = toHeader;
                remoteTarget = SipBuild.ContactUri(r) ?? remoteTarget;
                routeSet = RoutesOf(r);
                // 内線がつなぎ直して別のつながりで答えたら、そちらへ送る
                if (SipUserAgent.SameSender(peer, received.From)) peer = received.From;
                ack = ack2xx = Ack();
                first = true;
                // 切った後に届いた 2xx は ACK してから BYE で切る
                hangUp = state == State.Ended;
                if (!hangUp) state = State.Confirmed;
            }
            else if (toTag != SipSyntax.ParseNameAddr(remoteHeader)!.Tag)
            {
                // 分かれた先 (フォーク) からの 2 つ目の 2xx は、その 2xx のダイアログとして ACK して BYE で切る
                ack = Ack(r);
                forkedBye = NewRequest("BYE", ++localCseq, fork: r);
            }
            else ack = ack2xx;
        }
        _ = layer.SendQuietlyAsync(ack, Peer);
        if (forkedBye is not null) layer.Send(forkedBye, Peer, _ => { }, () => { });
        if (hangUp) SendBye();
        else if (first)
        {
            if (Timers && SipSessionTimer.FromAnswer(r) is { } t) StartSessionTimer(t.Interval, t.LocalRefresh);
            bool early;
            lock (gate) early = earlyAnswered;
            Emit(new SipAnswered(Encoding.UTF8.GetString(r.Body.Span), early));
        }
    }

    /// <summary>100rel を求めた 1xx の RSeq。100rel を使わない・求めていない・RSeq が読めないなら null</summary>
    uint? Reliable(SipMessage r) =>
        ua.Prack && transport.Kind == SipTransportKind.Udp
        && r.Headers.GetAll("Require").SelectMany(SipSyntax.SplitList).Any(v => v.Equals("100rel", StringComparison.OrdinalIgnoreCase))
        && uint.TryParse(r.Headers.Get("RSeq"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    /// <summary>
    /// 信頼できる 1xx への PRACK (早期のダイアログの中。宛先は 1xx の Contact、Route は 1xx の Record-Route)。SDP があれば答えは済む。gate の中で呼ぶ
    /// </summary>
    SipMessage Prack(SipMessage r, uint n)
    {
        remoteTarget = SipBuild.ContactUri(r) ?? remoteTarget;
        if (r.Headers.GetAll("Record-Route").Any()) routeSet = RoutesOf(r);
        earlyAnswered |= SipUserAgent.IsSdp(r);
        var m = NewRequest("PRACK", ++localCseq, r.Headers.Get("To"));
        m.Headers.Add("RAck", string.Create(CultureInfo.InvariantCulture, $"{n} {SipBuild.CSeq(invite!).Number} INVITE"));
        return m;
    }

    /// <summary>401・407 に 1 回だけ答えて INVITE を送り直す (同じ Call-ID と From の tag、CSeq は次)。答えられない・もう答えた・切ったなら false</summary>
    bool Reauthorize(SipMessage challenge)
    {
        // 秘密のファイルを読むので、ロックの外で答えを作る
        if (account is null || SipDigestClient.Authorize(challenge, "INVITE", invite!.RequestUri!, account) is not { } auth) return false;
        lock (gate)
        {
            if (authorized || cancelRequested || state != State.Early) return false;
            authorized = true;
            provisional = false;
            rseq = null;
            earlyAnswered = false;
            // 断られた INVITE の 1xx の tag は使わない
            remoteHeader = $"<{invite.RequestUri}>";
            var m = NewRequest("INVITE", ++localCseq);
            foreach (var name in (string[])["Contact", "Allow", "Supported", "Session-Expires", "P-Preferred-Identity", "Privacy", "Content-Type"])
                if (invite.Headers.Get(name) is { } value) m.Headers.Add(name, value);
            m.Headers.Add(auth.Name, auth.Value);
            m.Body = invite.Body;
            invite = m;
        }
        Start();
        return true;
    }

    internal void OnStray2xx(SipMessage response)
    {
        SipMessage? ack;
        lock (gate) ack = ack2xx;
        if (ack is not null) _ = layer.SendQuietlyAsync(ack, Peer);
    }

    /// <summary>CANCEL (RFC 3261 の 9.1。INVITE と同じ branch と Request-URI)</summary>
    void SendCancel()
    {
        var m = new SipMessage { Method = "CANCEL", RequestUri = invite!.RequestUri };
        m.Headers.Add("Via", SipSyntax.SplitList(invite.Headers.Get("Via")!)[0]);
        m.Headers.Add("Max-Forwards", "70");
        foreach (var route in invite.Headers.GetAll("Route")) m.Headers.Add("Route", route);
        m.Headers.Add("From", invite.Headers.Get("From")!);
        m.Headers.Add("To", invite.Headers.Get("To")!);
        m.Headers.Add("Call-ID", CallId);
        m.Headers.Add("CSeq", $"{SipBuild.CSeq(invite).Number} CANCEL");
        layer.Send(m, Peer, _ => { }, () => { });
        // 487 が来ないままでも、64*T1 で INVITE のトランザクションを捨てる
        _ = layer.AfterAsync(layer.Timers.Timeout, layer.Stopping, () => inviteTx?.Abandon());
    }

    void SendBye()
    {
        SipMessage bye;
        lock (gate) bye = NewRequest("BYE", ++localCseq);
        layer.Send(bye, Peer, r =>
        {
            // HGW が BYE に問いを返したら 1 回だけ答えて送り直す (答えないと外線がつながったままになる)
            if (r.Message.StatusCode is not (401 or 407) || account is null
                || SipDigestClient.Authorize(r.Message, "BYE", bye.RequestUri!, account) is not { } auth) return;
            SipMessage again;
            lock (gate) again = NewRequest("BYE", ++localCseq);
            again.Headers.Add(auth.Name, auth.Value);
            layer.Send(again, Peer, _ => { }, () => { });
        }, () => { });
    }

    // ---- セッションタイマ (RFC 4028 の 10 章) ----

    /// <summary>張り直す。こちらが refresher なら半分で UPDATE を送り、相手なら期限の少し前 (32 秒か 3 分の 1 の短いほう) までに来なければ切る</summary>
    void StartSessionTimer(int interval, bool localRefresh)
    {
        if (localRefresh) After(interval / 2.0, () => SendRefresh(interval, interval / 2.0));
        else After(interval - Math.Min(32, interval / 3.0), ExpireSession);
    }

    /// <summary>前のタイマを止め、決めた秒の後に動かす</summary>
    void After(double seconds, Action action)
    {
        CancellationToken token;
        lock (gate)
        {
            if (state == State.Ended) return;
            sessionTimer?.Cancel();
            sessionTimer?.Dispose();
            sessionTimer = CancellationTokenSource.CreateLinkedTokenSource(layer.Stopping);
            token = sessionTimer.Token;
        }
        // 待ち終わりと張り直しが重なったら、古いほうは動かさない
        _ = layer.AfterAsync(ua.SessionTimerUnit * Math.Max(0, seconds), token, () =>
        {
            if (!token.IsCancellationRequested) action();
        });
    }

    /// <summary>2xx に付けたもので張り直す。Session-Expires の無い 2xx を返したら、タイマは無くなる (RFC 4028 の 9 章)</summary>
    void ApplySessionTimer((int Interval, bool LocalRefresh)? timer)
    {
        if (!Timers) return;
        if (timer is { } t) StartSessionTimer(t.Interval, t.LocalRefresh);
        else StopSessionTimer();
    }

    void StopSessionTimer()
    {
        lock (gate)
        {
            sessionTimer?.Cancel();
            sessionTimer?.Dispose();
            sessionTimer = null;
        }
    }

    /// <summary>更新が来なかった・更新できなかった。BYE で切る</summary>
    void ExpireSession()
    {
        if (End(SipEndReason.Failed) == State.Confirmed) SendBye();
    }

    /// <summary>SDP の無い UPDATE で更新する。2xx の Session-Expires で張り直し、無ければタイマをやめる。408・481・時間切れなら切る</summary>
    /// <param name="left">今の期限までの残りの秒</param>
    void SendRefresh(int interval, double left, bool retry = true)
    {
        SipMessage m;
        lock (gate)
        {
            if (state != State.Confirmed) return;
            m = NewRequest("UPDATE", ++localCseq);
        }
        m.Headers.Add("Contact", LocalContact);
        SipSessionTimer.Offer(m, interval, withRefresher: true);
        if (Volatile.Read(ref minSE) > 0) m.Headers.Add("Min-SE", Volatile.Read(ref minSE).ToString(CultureInfo.InvariantCulture));
        layer.Send(m, Peer, r =>
        {
            var code = r.Message.StatusCode;
            if (code is >= 200 and < 300)
            {
                if (SipSessionTimer.FromAnswer(r.Message) is { } t) StartSessionTimer(t.Interval, t.LocalRefresh);
                else StopSessionTimer();
            }
            else if (code is 408 or 481) ExpireSession();
            // 短すぎると言われたら Min-SE で 1 回だけ送り直す (RFC 4028 の 7.4)
            else if (code == 422 && int.TryParse(r.Message.Headers.Get("Min-SE")?.Split(';')[0].Trim(), out var min) && retry && min > interval && min <= SipSessionTimer.MaxInterval)
            {
                Volatile.Write(ref minSE, Math.Max(min, Volatile.Read(ref minSE)));
                SendRefresh(min, left, retry: false);
            }
            // ほかの断りでは、前の期限 (残りは半分) の少し前に切る
            // UPDATE を持たない相手 (405・501) は更新できないのでタイマをやめる (網は UPDATE を持つ、付表 ii-10)
            else if (code is 405 or 501) StopSessionTimer();
            else if (code >= 300) After(left - Math.Min(32, left / 1.5), ExpireSession);
        }, ExpireSession);
    }

    // ---- 共通 ----

    public ValueTask HangUpAsync(CancellationToken ct)
    {
        HangUp(waitAck: true);
        return ValueTask.CompletedTask;
    }

    /// <summary>止めるとき。ACK を待たずに BYE を送る</summary>
    internal void Abort() => HangUp(waitAck: false);

    void HangUp(bool waitAck)
    {
        var cancel = false;
        lock (gate)
        {
            if (invite is not null && state == State.Early)
            {
                cancelRequested = true;
                cancel = provisional && !cancelSent;
                cancelSent |= cancel;
            }
        }
        // 状態を見るのと終えるのを 1 つのロックで (2xx と行き違っても BYE を選ぶ)。着信の Early は End が 487 を返す
        var was = End(SipEndReason.LocalHangUp);
        if (was == State.Confirmed)
        {
            // 2xx を送った後は ACK (か時間切れ) を待ってから BYE (RFC 3261 の 15 章)
            var wait = ackWait;
            if (waitAck && wait is { Task.IsCompleted: false }) _ = ByeAfterAckAsync(wait.Task);
            else SendBye();
        }
        else if (cancel) SendCancel();
    }

    async Task ByeAfterAckAsync(Task<bool> ack)
    {
        await Task.WhenAny(ack, Task.Delay(layer.Timers.Timeout, layer.Stopping));
        if (!layer.Stopping.IsCancellationRequested) SendBye();
    }

    public ValueTask DisposeAsync() => HangUpAsync(CancellationToken.None);
}
