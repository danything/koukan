using System.Text;
using System.Threading.Channels;

namespace Koukan.Sip;

/// <summary>
/// SIP の UA。トランスポート (UDP の HGW と TLS の内線) をまとめ、登録・INVITE・CANCEL・BYE・OPTIONS に答える。
/// 内線 (TLS) からの INVITE はダイジェスト認証 (407) を通したものだけ <see cref="Incoming"/> に出す。UDP はトランスポートが HGW の住所からだけ受けて守る
/// </summary>
public sealed class SipUserAgent : ISipUserAgent, IAsyncDisposable, ISipTransactionUser
{
    /// <summary>Allow に書くもの。REGISTER は TLS だけで受けるので書かない。UPDATE はダイアログの中だけ受ける</summary>
    internal const string Allow = "INVITE, ACK, CANCEL, BYE, OPTIONS, UPDATE";

    readonly SipTransactionLayer layer;
    readonly SipRegistrar registrar;
    readonly List<TlsSipTransport> tlsTransports;
    readonly Channel<ISipDialog> incoming = Channel.CreateUnbounded<ISipDialog>();
    readonly Dictionary<string, SipDialog> dialogs = [];
    readonly Lock gate = new();

    public SipUserAgent(IReadOnlyList<ISipTransport> transports, SipRegistrar registrar)
        : this(transports, registrar, SipTimers.Default)
    {
    }

    internal SipUserAgent(IReadOnlyList<ISipTransport> transports, SipRegistrar registrar, SipTimers timers)
    {
        this.registrar = registrar;
        layer = new SipTransactionLayer(transports, timers);
        layer.Error += e => Error?.Invoke(e);
        tlsTransports = [.. transports.OfType<TlsSipTransport>()];
        foreach (var tls in tlsTransports) tls.ConnectionClosed += OnConnectionClosed;
        registrar.Registered += OnRegistered;
        layer.Start(this);
    }

    /// <summary>受け取りやタイマーの中で出た例外 (ログに書く)</summary>
    public event Action<Exception>? Error;

    public ChannelReader<ISipDialog> Incoming => incoming.Reader;

    internal SipTransactionLayer Layer => layer;

    public ValueTask<ISipDialog> InviteAsync(SipInvite invite, CancellationToken ct)
    {
        var dialog = SipDialog.Outgoing(this, invite);
        Add(dialog);
        dialog.Start();
        return ValueTask.FromResult<ISipDialog>(dialog);
    }

    /// <summary>登録先 (HGW) への登録を作る。<see cref="SipRegistration.RunAsync"/> で登録し続ける (UDP のトランスポートが要る)</summary>
    public SipRegistration Register(SipAccount account) => Register(account, SipRegistrationTimers.Default);

    internal SipRegistration Register(SipAccount account, SipRegistrationTimers timers)
    {
        UdpAccount = account;
        return new(this, account, timers);
    }

    /// <summary>登録先の資格。UDP の着信の BYE への 401・407 に答える</summary>
    internal SipAccount? UdpAccount { get; private set; }

    static string Key(string callId, string localTag) => callId + "|" + localTag;

    void Add(SipDialog d)
    {
        lock (gate) dialogs[Key(d.CallId, d.LocalTag)] = d;
    }

    internal void Remove(SipDialog d)
    {
        lock (gate) dialogs.Remove(Key(d.CallId, d.LocalTag));
    }

    /// <summary>こちらの tag (要求なら To の、応答なら From の) で探す</summary>
    SipDialog? Find(SipMessage m, string header)
    {
        var tag = SipSyntax.ParseNameAddr(m.Headers.Get(header)!)!.Tag;
        if (tag is null) return null;
        lock (gate) return dialogs.GetValueOrDefault(Key(m.Headers.Get("Call-ID")!, tag));
    }

    void OnConnectionClosed(string connectionId)
    {
        registrar.ForgetConnection(connectionId);
        List<SipDialog> affected;
        lock (gate) affected = [.. dialogs.Values.Where(d => d.Peer.ConnectionId == connectionId)];
        foreach (var d in affected) d.OnConnectionClosed(connectionId);
    }

    /// <summary>内線がつなぎ直して登録したら、その証明書の通話も新しいつながりへ送る</summary>
    void OnRegistered(SipPeer peer)
    {
        List<SipDialog> all;
        lock (gate) all = [.. dialogs.Values];
        foreach (var d in all) d.Rebind(peer);
    }

    /// <summary>同じ相手か (TLS なら同じクライアント証明書、UDP なら同じ住所とポート。ほかの相手に通話を切らせない)</summary>
    internal static bool SameSender(SipPeer known, SipPeer p) =>
        p.Transport == known.Transport
        && (known.ClientCertificate is { } cert ? p.ClientCertificate?.Thumbprint == cert.Thumbprint : p.EndPoint.Equals(known.EndPoint));

    internal int DialogCount
    {
        get
        {
            lock (gate) return dialogs.Count;
        }
    }

    void ISipTransactionUser.OnRequest(SipServerTransaction tx) => _ = HandleAsync(tx);

    async Task HandleAsync(SipServerTransaction tx)
    {
        var ct = layer.Stopping;
        var request = tx.Request;
        try
        {
            // CANCEL は To の tag があっても (re-INVITE の取り消し) トランザクションで探す
            if (request.Method == "CANCEL")
            {
                await CancelAsync(tx, ct);
                return;
            }
            if (SipSyntax.ParseNameAddr(request.Headers.Get("To")!)!.Tag is not null)
            {
                await InDialogAsync(tx, ct);
                return;
            }
            switch (request.Method)
            {
                case "REGISTER" when tx.Peer.Transport == SipTransportKind.Tls:
                    await registrar.HandleAsync(tx, ct);
                    break;
                case "INVITE":
                    await NewInviteAsync(tx, ct);
                    break;
                case "UPDATE":
                    // ダイアログの外の UPDATE (RFC 3311 の 5.2)
                    await tx.RespondAsync(SipBuild.Response(request, 481), ct);
                    break;
                case "OPTIONS":
                    await tx.RespondAsync(WithAllow(SipBuild.Response(request, 200)), ct);
                    break;
                default:
                    await tx.RespondAsync(WithAllow(SipBuild.Response(request, 405)), ct);
                    break;
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException or System.Net.Sockets.SocketException)
        {
            // 相手が消えた・もう答えた
        }
        catch (Exception e)
        {
            layer.Report(e);
            await SipTransactionLayer.RespondQuietlyAsync(tx, 500);
        }
    }

    SipMessage WithAllow(SipMessage m)
    {
        m.Headers.Add("Allow", Allows);
        return m;
    }

    async Task NewInviteAsync(SipServerTransaction tx, CancellationToken ct)
    {
        var request = tx.Request;
        string? extension = null;
        if (tx.Peer.Transport == SipTransportKind.Tls)
        {
            extension = await registrar.Authenticator.AuthenticateAsync(tx, ct);
            if (extension is null) return;
        }
        if (SessionTimers && tx.Peer.Transport == SipTransportKind.Udp && SipSessionTimer.TooBrief(request) is { } brief)
        {
            await tx.RespondAsync(brief, ct);
            return;
        }
        if (!IsSdp(request))
        {
            // 申し出の無い INVITE (遅い申し出) は受けない
            await tx.RespondAsync(SipBuild.Response(request, 488), ct);
            return;
        }
        if (request.Headers.Get("Contact") is not { } contact || SipSyntax.ParseNameAddr(SipSyntax.SplitList(contact)[0]) is null
            || SipSyntax.ParseUri(request.RequestUri!) is null)
        {
            await tx.RespondAsync(SipBuild.Response(request, 400), ct);
            return;
        }
        // 網は登録した Contact へ送ってくる。番号・住所・ポートが違えば断る (UNI 別表 1 の付表 ii-6 の 1)
        if (tx.Peer.Transport == SipTransportKind.Udp && UdpAccount is { Domain: not null } account && !ToContact(request.RequestUri!, account.User))
        {
            await tx.RespondAsync(SipBuild.Response(request, 404), ct);
            return;
        }
        var dialog = SipDialog.Incoming(this, tx, extension);
        Add(dialog);
        if (!incoming.Writer.TryWrite(dialog)) await dialog.RejectAsync(503, ct);
    }

    /// <summary>Request-URI が登録の Contact (<see cref="ContactUri"/>) と同じユーザー・住所・ポート (無ければ 5060) か</summary>
    bool ToContact(string requestUri, string user)
    {
        var t = layer.Transport(SipTransportKind.Udp);
        return SipSyntax.ParseUri(requestUri) is { } u && u.User == user && string.Equals(u.Host, t.Host, StringComparison.OrdinalIgnoreCase)
            && (u.Port ?? 5060) == t.LocalEndPoint.Port;
    }

    internal static bool IsSdp(SipMessage m) =>
        !m.Body.IsEmpty && (m.Headers.Get("Content-Type") ?? "").Trim().StartsWith("application/sdp", StringComparison.OrdinalIgnoreCase);

    async Task CancelAsync(SipServerTransaction tx, CancellationToken ct)
    {
        var invite = layer.FindInvite(tx.Request);
        if (invite is null || !SameSender(invite.Peer, tx.Peer))
        {
            await tx.RespondAsync(SipBuild.Response(tx.Request, 481), ct);
            return;
        }
        await tx.RespondAsync(SipBuild.Response(tx.Request, 200), ct);
        SipDialog? dialog;
        lock (gate) dialog = dialogs.Values.FirstOrDefault(d => d.InviteTransaction == invite || d.Reoffer == invite);
        // 見つからなければ、もう答えたか答えている (re-INVITE の 200 と行き違った)
        dialog?.OnCancel(invite);
    }

    async Task InDialogAsync(SipServerTransaction tx, CancellationToken ct)
    {
        var request = tx.Request;
        var dialog = Find(request, "To");
        if (dialog is null || !dialog.SamePeer(tx.Peer))
        {
            await tx.RespondAsync(SipBuild.Response(request, 481), ct);
            return;
        }
        await dialog.OnRequestAsync(tx, ct);
    }

    void ISipTransactionUser.OnAck(SipReceived ack)
    {
        if (Find(ack.Message, "To") is { } d && d.SamePeer(ack.From)) d.OnAck(ack.Message);
    }

    void ISipTransactionUser.OnStrayResponse(SipReceived response)
    {
        // 終わった INVITE のトランザクションの後の 2xx の再送には ACK を返し直す
        if (response.Message.StatusCode is >= 200 and < 300 && SipBuild.CSeq(response.Message).Method == "INVITE")
            Find(response.Message, "From")?.OnStray2xx(response.Message);
    }

    /// <summary>Contact に書く URI</summary>
    internal static string ContactUri(ISipTransport t, string user) =>
        t.Kind == SipTransportKind.Tls ? $"sip:{user}@{t.Host}:{t.LocalEndPoint.Port};transport=tls" : $"sip:{user}@{t.Host}:{t.LocalEndPoint.Port}";

    /// <summary>Via に rport を付けるか (RFC 3581)。ひかり電話の網へは付けない (資料に無いパラメータは使わない)</summary>
    public bool Rport { get; init; } = true;

    /// <summary>UDP (網) の通話でセッションタイマ (RFC 4028) を使うか。ひかり電話の網へは使う (UNI 別表 1 の付表 ii-6・ii-10〜12)。内線 (TLS) には使わない</summary>
    public bool SessionTimers { get; init; }

    /// <summary>
    /// UDP で送る INVITE に Supported: 100rel を書き、信頼できる 1xx (RFC 3262) に PRACK を返すか。ひかり電話の網へは使う (付表 ii-6 の 3・4)。
    /// こちらの 1xx は信頼できるものにしない
    /// </summary>
    public bool Prack { get; init; }

    /// <summary>Allow に書くもの。<see cref="Prack"/> (ひかり電話の網) なら PRACK を足し、規定に無い OPTIONS は書かない (答えはする。付表 ii-6 の 5、ii-10 の 3)</summary>
    internal string Allows => Prack ? "INVITE, ACK, CANCEL, BYE, UPDATE, PRACK" : Allow;

    /// <summary>セッションタイマの 1 秒 (テストでは縮める)</summary>
    internal TimeSpan SessionTimerUnit { get; init; } = TimeSpan.FromSeconds(1);

    internal string Via(ISipTransport t) =>
        $"SIP/2.0/{(t.Kind == SipTransportKind.Tls ? "TLS" : "UDP")} {t.Host}:{t.LocalEndPoint.Port};branch={SipBuild.NewBranch()}{(Rport ? ";rport" : "")}";

    internal static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    internal static ReadOnlyMemory<byte> Body(string sdp) => Encoding.UTF8.GetBytes(sdp);

    public async ValueTask DisposeAsync()
    {
        registrar.Registered -= OnRegistered;
        foreach (var tls in tlsTransports) tls.ConnectionClosed -= OnConnectionClosed;
        // これより後の着信は 503 で断る (前のものは下の一覧に入る)
        incoming.Writer.TryComplete();
        List<SipDialog> open;
        lock (gate) open = [.. dialogs.Values];
        foreach (var d in open) d.Abort();
        // BYE と CANCEL の応答を少し待つ (止めると送り直さないので、通話が相手に残らないように)
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (layer.Waiting && System.Diagnostics.Stopwatch.GetElapsedTime(started) < layer.Timers.T2) await Task.Delay(20, CancellationToken.None);
        await layer.DisposeAsync();
    }
}
