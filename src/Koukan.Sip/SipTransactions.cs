using System.Diagnostics;
using System.Net.Sockets;

namespace Koukan.Sip;

/// <summary>RFC 3261 の 17.1.1.1 のタイマーの元 (テストでは縮める)</summary>
internal sealed record SipTimers(TimeSpan T1, TimeSpan T2, TimeSpan T4)
{
    public static readonly SipTimers Default = new(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(5));

    /// <summary>64*T1 (タイマー B・F・H・J・L・M)</summary>
    public TimeSpan Timeout => T1 * 64;
}

/// <summary>トランザクションの上 (UA)。呼ばれるのは受け取りのループかタイマーの中なので、待たずに返す</summary>
internal interface ISipTransactionUser
{
    /// <summary>新しい要求 (ACK を除く)。応答は <see cref="SipServerTransaction.RespondAsync"/> で返す</summary>
    void OnRequest(SipServerTransaction tx);

    /// <summary>どのトランザクションにも当たらない ACK (2xx への ACK)</summary>
    void OnAck(SipReceived ack);

    /// <summary>どのトランザクションにも当たらない応答 (終わった後に届いた INVITE の 2xx の再送など)</summary>
    void OnStrayResponse(SipReceived response);
}

/// <summary>
/// トランザクションの層 (RFC 3261 の 17 章と、INVITE の 2xx の後の Accepted を足した RFC 6026)。
/// 再送とタイムアウトを持ち、同じ要求の再送は上へ渡さない。TLS (確かなつながり) では再送しない
/// </summary>
internal sealed class SipTransactionLayer : IAsyncDisposable
{
    readonly Dictionary<SipTransportKind, ISipTransport> transports;
    /// <summary>受けたトランザクションの数の上限</summary>
    const int MaxServerTransactions = 1000;

    readonly Dictionary<string, SipServerTransaction> servers = [];
    readonly Dictionary<string, SipClientTransaction> clients = [];
    readonly Lock gate = new();
    readonly CancellationTokenSource stop = new();
    Task[] loops = [];
    ISipTransactionUser? user;

    public SipTransactionLayer(IEnumerable<ISipTransport> transports, SipTimers timers)
    {
        this.transports = transports.ToDictionary(t => t.Kind);
        Timers = timers;
    }

    public SipTimers Timers { get; }

    internal CancellationToken Stopping => stop.Token;

    public ISipTransport Transport(SipTransportKind kind) => transports[kind];

    /// <summary>受け取りを始める</summary>
    public void Start(ISipTransactionUser user)
    {
        this.user = user;
        loops = [.. transports.Values.Select(ReceiveLoopAsync)];
    }

    async Task ReceiveLoopAsync(ISipTransport transport)
    {
        try
        {
            await foreach (var r in transport.Received.ReadAllAsync(stop.Token))
            {
                // 上 (UA) の失敗で受け取りを止めない
                try
                {
                    Dispatch(r);
                }
                catch (Exception e)
                {
                    if (!stop.IsCancellationRequested) Report(e);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    internal void Dispatch(SipReceived r)
    {
        var m = r.Message;
        var via = SipBuild.TopVia(m);
        var (_, cseqMethod) = SipBuild.CSeq(m);
        if (m.IsRequest)
        {
            var key = ServerKey(m, via, m.Method == "ACK" ? "INVITE" : m.Method!);
            SipServerTransaction? tx;
            lock (gate) servers.TryGetValue(key, out tx);
            if (tx is not null)
            {
                // Accepted (2xx の後) に同じ branch で来た ACK は UA へ (RFC 6026 の 7.1)
                if (m.Method == "ACK")
                {
                    if (!tx.OnAck()) user!.OnAck(r);
                }
                else tx.OnRetransmit();
                return;
            }
            if (m.Method == "ACK")
            {
                user!.OnAck(r);
                return;
            }
            lock (gate)
            {
                // 別々の branch を流し込まれても溜めすぎない (トランザクションを作らずに 503 を返す)
                // いっぱいなら、答え終えて再送を吸うだけのものを 1 つ空ける
                if (servers.Count >= MaxServerTransactions && servers.FirstOrDefault(p => p.Value.IsDone).Key is { } done) servers.Remove(done);
                if (servers.Count >= MaxServerTransactions) tx = null;
                else servers[key] = tx = new SipServerTransaction(this, key, r.Message, r.From);
            }
            if (tx is null)
            {
                _ = SendQuietlyAsync(SipBuild.Response(m, 503, SipBuild.NewTag()), r.From);
                return;
            }
            tx.Begin();
            try
            {
                user!.OnRequest(tx);
            }
            catch
            {
                // 答えないまま残さない (最終の応答のタイマーで消える)
                _ = RespondQuietlyAsync(tx, 500);
                throw;
            }
        }
        else
        {
            SipClientTransaction? tx;
            lock (gate) clients.TryGetValue(ClientKey(via.Branch, cseqMethod), out tx);
            if (tx is not null) tx.OnResponse(r);
            else user!.OnStrayResponse(r);
        }
    }

    /// <summary>branch・sent-by・メソッド (RFC 3261 の 17.2.3)。magic cookie の無い古い branch は Call-ID と CSeq と From の tag で代える</summary>
    static string ServerKey(SipMessage m, SipVia via, string method)
    {
        if (via.Branch is { } b && b.StartsWith("z9hG4bK", StringComparison.Ordinal)) return $"{b}|{via.SentBy}|{method}";
        var from = SipSyntax.ParseNameAddr(m.Headers.Get("From")!)!.Tag;
        return $"old|{m.Headers.Get("Call-ID")}|{SipBuild.CSeq(m).Number}|{from}|{via.SentBy}|{method}";
    }

    static string ClientKey(string? branch, string method) => $"{branch}|{method}";

    /// <summary>CANCEL が取り消す INVITE のトランザクション (同じ branch)。無ければ null</summary>
    public SipServerTransaction? FindInvite(SipMessage cancel)
    {
        var key = ServerKey(cancel, SipBuild.TopVia(cancel), "INVITE");
        lock (gate) return servers.GetValueOrDefault(key);
    }

    /// <summary>要求を送り、応答を待つトランザクションを始める。要求の最初の Via に branch を付けておく</summary>
    public SipClientTransaction Send(SipMessage request, SipPeer to, Action<SipReceived> onResponse, Action onFailed)
    {
        var key = ClientKey(SipBuild.TopVia(request).Branch, request.Method!);
        var tx = new SipClientTransaction(this, key, request, to, onResponse, onFailed);
        lock (gate) clients[key] = tx;
        tx.Begin();
        return tx;
    }

    /// <summary>トランザクションの外で送る (2xx の再送・2xx への ACK)</summary>
    public ValueTask SendAsync(SipMessage message, SipPeer to, CancellationToken ct) =>
        transports.TryGetValue(to.Transport, out var t) ? t.SendAsync(message, to, ct) : throw new IOException($"{to.Transport} のトランスポートが無い");

    internal static async Task RespondQuietlyAsync(SipServerTransaction tx, int code)
    {
        try
        {
            if (!tx.IsFinal) await tx.RespondAsync(SipBuild.Response(tx.Request, code, SipBuild.NewTag()), default);
        }
        catch (Exception e) when (e is IOException or SocketException or InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    /// <summary>再送など、失敗しても困らない送り</summary>
    internal async Task SendQuietlyAsync(SipMessage message, SipPeer to)
    {
        try
        {
            await SendAsync(message, to, stop.Token);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    internal void Remove(string key, SipServerTransaction tx)
    {
        lock (gate)
            if (servers.GetValueOrDefault(key) == tx) servers.Remove(key);
    }

    internal void Remove(string key, SipClientTransaction tx)
    {
        lock (gate)
            if (clients.GetValueOrDefault(key) == tx) clients.Remove(key);
    }

    /// <summary>上 (UA) のコールバックやタイマーの中で出た例外 (ログに書く)</summary>
    public event Action<Exception>? Error;

    internal void Report(Exception e)
    {
        try
        {
            Error?.Invoke(e);
        }
        catch
        {
            // ログの失敗で受け取りやタイマーを止めない
        }
    }

    /// <summary>最終の応答を待っている送ったトランザクションがあるか</summary>
    internal bool Waiting
    {
        get
        {
            lock (gate) return clients.Values.Any(c => c.Waiting);
        }
    }

    internal int Count
    {
        get
        {
            lock (gate) return servers.Count + clients.Count;
        }
    }

    /// <summary>delay だけ待ってから動かす (止めたら動かさない)</summary>
    internal async Task AfterAsync(TimeSpan delay, CancellationToken ct, Action action)
    {
        try
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
            action();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            Report(e);
        }
    }

    /// <summary>
    /// 再送のタイマー (A・E・G) と、時間切れのタイマー (B・F・H) をまとめて回す。
    /// 間は T1 から倍にしていき、<paramref name="cap"/> で頭を打つ。確かなつながりでは再送しない
    /// </summary>
    /// <param name="atCap">真なら次の間を <paramref name="cap"/> にする (INVITE 以外の Proceeding は T2 ごと)</param>
    internal async Task RetransmitAsync(Func<SipMessage?> next, SipPeer to, TimeSpan cap, CancellationToken ct, Action timedOut, Func<bool>? atCap = null)
    {
        var reliable = to.Transport == SipTransportKind.Tls;
        var started = Stopwatch.GetTimestamp();
        var interval = Timers.T1;
        try
        {
            while (true)
            {
                var left = Timers.Timeout - Stopwatch.GetElapsedTime(started);
                if (left <= TimeSpan.Zero) break;
                await Task.Delay(reliable || interval > left ? left : interval, ct);
                if (!reliable && Stopwatch.GetElapsedTime(started) < Timers.Timeout && next() is { } m) await SendQuietlyAsync(m, to);
                interval = interval * 2 > cap || atCap?.Invoke() == true ? cap : interval * 2;
            }
            timedOut();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            Report(e);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        await Task.WhenAll(loops);
        stop.Dispose();
    }
}

/// <summary>受けた要求のトランザクション (RFC 3261 の 17.2)</summary>
internal sealed class SipServerTransaction
{
    enum State { Trying, Proceeding, Completed, Accepted, Confirmed, Terminated }

    readonly SipTransactionLayer layer;
    readonly string key;
    readonly Lock gate = new();
    readonly CancellationTokenSource timers;
    readonly CancellationToken timersToken;
    State state = State.Trying;
    SipMessage? last;

    internal SipServerTransaction(SipTransactionLayer layer, string key, SipMessage request, SipPeer peer)
    {
        this.layer = layer;
        this.key = key;
        Request = request;
        Peer = peer;
        timers = CancellationTokenSource.CreateLinkedTokenSource(layer.Stopping);
        timersToken = timers.Token;
    }

    public SipMessage Request { get; }

    public SipPeer Peer { get; }

    bool IsInvite => Request.Method == "INVITE";

    bool Reliable => Peer.Transport == SipTransportKind.Tls;

    /// <summary>INVITE にはすぐ 100 を返す (相手の再送を止める)</summary>
    internal void Begin()
    {
        // INVITE 以外に UA が答えないまま 64*T1 経ったら消す (相手の時間切れと同じ)
        if (!IsInvite)
        {
            _ = layer.AfterAsync(layer.Timers.Timeout, timersToken, () =>
            {
                if (!IsFinal) Terminate();
            });
            return;
        }
        var trying = SipBuild.Response(Request, 100);
        lock (gate)
        {
            last = trying;
            state = State.Proceeding;
        }
        _ = layer.SendQuietlyAsync(trying, Peer);
    }

    /// <summary>再送を吸うだけ (いっぱいのときに空ける)。INVITE の Accepted は空けない (再送が新しい着信になる)</summary>
    internal bool IsDone
    {
        get
        {
            lock (gate) return state >= State.Confirmed || (!IsInvite && state == State.Completed);
        }
    }

    /// <summary>最後の応答を返したか (もう応答できない)</summary>
    public bool IsFinal
    {
        get
        {
            lock (gate) return state >= State.Completed;
        }
    }

    /// <summary>応答を返す。最終の応答は 1 度だけ</summary>
    public async ValueTask RespondAsync(SipMessage response, CancellationToken ct)
    {
        var code = response.StatusCode;
        lock (gate)
        {
            if (state >= State.Completed) throw new InvalidOperationException("最終の応答は返してある");
            last = response;
            state = code < 200 ? State.Proceeding : IsInvite && code < 300 ? State.Accepted : State.Completed;
        }
        try
        {
            await layer.SendAsync(response, Peer, ct);
        }
        finally
        {
            if (code >= 200) StartFinalTimers(code);
        }
    }

    void StartFinalTimers(int code)
    {
        var t = layer.Timers;
        if (!IsInvite)
            // タイマー J
            _ = layer.AfterAsync(Reliable ? TimeSpan.Zero : t.Timeout, timersToken, Terminate);
        else if (code < 300)
            // RFC 6026 のタイマー L (INVITE の再送を吸う。2xx の再送は UA がする)
            _ = layer.AfterAsync(t.Timeout, timersToken, Terminate);
        else
            // タイマー G (再送) と H (ACK を待つ)
            _ = layer.RetransmitAsync(() => last, Peer, t.T2, timersToken, TerminateIfCompleted);
    }

    internal void OnRetransmit()
    {
        SipMessage? resend;
        lock (gate) resend = state is State.Proceeding or State.Completed ? last : null;
        if (resend is not null) _ = layer.SendQuietlyAsync(resend, Peer);
    }

    /// <summary>3xx〜6xx への ACK なら吸って true。Accepted (2xx の後) なら false (UA へ渡す)</summary>
    internal bool OnAck()
    {
        lock (gate)
        {
            if (state == State.Accepted) return false;
            if (state != State.Completed) return true;
            state = State.Confirmed;
        }
        StopTimers();
        // タイマー I
        _ = layer.AfterAsync(Reliable ? TimeSpan.Zero : layer.Timers.T4, layer.Stopping, Terminate);
        return true;
    }

    void StopTimers()
    {
        try
        {
            timers.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>タイマー H (ACK が来なかった)。ACK と行き違って Confirmed なら、タイマー I に任せる</summary>
    void TerminateIfCompleted()
    {
        lock (gate)
            if (state != State.Completed) return;
        Terminate();
    }

    void Terminate()
    {
        lock (gate) state = State.Terminated;
        layer.Remove(key, this);
        timers.Dispose();
    }
}

/// <summary>送った要求のトランザクション (RFC 3261 の 17.1)</summary>
internal sealed class SipClientTransaction
{
    enum State { Calling, Proceeding, Completed, Accepted, Terminated }

    readonly SipTransactionLayer layer;
    readonly string key;
    readonly Action<SipReceived> onResponse;
    readonly Action onFailed;
    readonly Lock gate = new();
    readonly CancellationTokenSource timers;
    readonly CancellationToken timersToken;
    State state = State.Calling;
    bool abandoned;
    SipMessage? ack;

    internal SipClientTransaction(SipTransactionLayer layer, string key, SipMessage request, SipPeer peer, Action<SipReceived> onResponse, Action onFailed)
    {
        this.layer = layer;
        this.key = key;
        this.onResponse = onResponse;
        this.onFailed = onFailed;
        Request = request;
        Peer = peer;
        timers = CancellationTokenSource.CreateLinkedTokenSource(layer.Stopping);
        timersToken = timers.Token;
    }

    public SipMessage Request { get; }

    public SipPeer Peer { get; }

    bool IsInvite => Request.Method == "INVITE";

    bool Reliable => Peer.Transport == SipTransportKind.Tls;

    internal bool Waiting
    {
        get
        {
            lock (gate) return !abandoned && state is State.Calling or State.Proceeding;
        }
    }

    /// <summary>
    /// 最終の応答を待つのをやめて消す (2xx のほかは応答も失敗も上へ渡さない)。
    /// INVITE は 1xx の後に時間切れが無いので、CANCEL の後 64*T1 で 487 が来なければ UA が呼ぶ (RFC 3261 の 9.1)
    /// </summary>
    public void Abandon()
    {
        lock (gate)
        {
            if (state is not (State.Calling or State.Proceeding)) return;
            abandoned = true;
        }
        StopTimers();
        // 遅れて来た最終の応答に ACK を返せるよう、64*T1 は残す
        _ = layer.AfterAsync(layer.Timers.Timeout, layer.Stopping, Terminate);
    }

    /// <summary>送る。コールバックは <see cref="SipTransactionLayer.Send"/> が返る前に呼ばれることもある</summary>
    internal void Begin() => _ = RunAsync();

    async Task RunAsync()
    {
        await Task.Yield();
        try
        {
            await layer.SendAsync(Request, Peer, layer.Stopping);
        }
        catch (Exception) when (!layer.Stopping.IsCancellationRequested)
        {
            Fail();
            return;
        }
        catch (Exception)
        {
            return;
        }
        // INVITE はタイマー A (頭打ちなし) と B、ほかは E (T2 で頭打ち) と F。どちらも最終の応答までの間だけ再送する
        var cap = IsInvite ? layer.Timers.Timeout : layer.Timers.T2;
        await layer.RetransmitAsync(() => Resend(), Peer, cap, timersToken, Fail, () => !IsInvite && IsProceeding);
    }

    bool IsProceeding
    {
        get
        {
            lock (gate) return state == State.Proceeding;
        }
    }

    SipMessage? Resend()
    {
        lock (gate) return state == State.Calling || (!IsInvite && state == State.Proceeding) ? Request : null;
    }

    void Fail()
    {
        bool gaveUp;
        lock (gate)
        {
            if (state is not (State.Calling or State.Proceeding)) return;
            state = State.Terminated;
            gaveUp = abandoned;
        }
        layer.Remove(key, this);
        timers.Dispose();
        if (!gaveUp) onFailed();
    }

    internal void OnResponse(SipReceived received)
    {
        var response = received.Message;
        var code = response.StatusCode;
        bool gaveUp;
        lock (gate) gaveUp = abandoned;
        if (gaveUp)
        {
            // INVITE の 3xx〜6xx には ACK だけ返す。2xx は UA が ACK と BYE を出せるよう上へ
            if (IsInvite && code >= 300) _ = layer.SendQuietlyAsync(AckFor(response), Peer);
            else if (code is >= 200 and < 300) onResponse(received);
            return;
        }
        var t = layer.Timers;
        var pass = false;
        TimeSpan? terminateIn = null;
        SipMessage? sendAck = null;
        lock (gate)
        {
            switch (state)
            {
                case State.Calling or State.Proceeding when code < 200:
                    state = State.Proceeding;
                    // INVITE は 1xx で再送をやめる (タイマー A)。B も Calling のときだけ
                    if (IsInvite) StopTimers();
                    pass = true;
                    break;
                case State.Calling or State.Proceeding when IsInvite && code < 300:
                    // RFC 6026 のタイマー M (2xx の再送を UA へ渡し続ける)
                    state = State.Accepted;
                    terminateIn = t.Timeout;
                    pass = true;
                    break;
                case State.Calling or State.Proceeding:
                    // INVITE はタイマー D (32 秒 = 既定の 64*T1)、ほかはタイマー K
                    state = State.Completed;
                    if (IsInvite) sendAck = ack = AckFor(response);
                    terminateIn = Reliable ? TimeSpan.Zero : IsInvite ? t.Timeout : t.T4;
                    pass = true;
                    break;
                case State.Accepted when code is >= 200 and < 300:
                    // 2xx の再送。ACK を送り直すのは UA
                    pass = true;
                    break;
                case State.Completed when IsInvite && code >= 300:
                    sendAck = ack;
                    break;
            }
        }
        if (terminateIn is { } wait)
        {
            StopTimers();
            _ = layer.AfterAsync(wait, layer.Stopping, Terminate);
        }
        if (sendAck is not null) _ = layer.SendQuietlyAsync(sendAck, Peer);
        if (pass) onResponse(received);
    }

    /// <summary>3xx〜6xx への ACK (RFC 3261 の 17.1.1.3。branch は INVITE と同じ)</summary>
    SipMessage AckFor(SipMessage response)
    {
        var a = new SipMessage { Method = "ACK", RequestUri = Request.RequestUri };
        a.Headers.Add("Via", SipSyntax.SplitList(Request.Headers.Get("Via")!)[0]);
        a.Headers.Add("Max-Forwards", "70");
        foreach (var route in Request.Headers.GetAll("Route")) a.Headers.Add("Route", route);
        a.Headers.Add("From", Request.Headers.Get("From")!);
        a.Headers.Add("To", response.Headers.Get("To")!);
        a.Headers.Add("Call-ID", Request.Headers.Get("Call-ID")!);
        a.Headers.Add("CSeq", $"{SipBuild.CSeq(Request).Number} ACK");
        return a;
    }

    void StopTimers()
    {
        try
        {
            timers.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    void Terminate()
    {
        lock (gate) state = State.Terminated;
        layer.Remove(key, this);
        timers.Dispose();
    }
}
