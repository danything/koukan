using System.Collections.Concurrent;
using System.Net;
using System.Threading.Channels;
using Koukan.Media.Rtp;
using Koukan.Sip;

namespace Koukan.Tests;

/// <summary>偽の SIP の UA。出した INVITE は <see cref="Invites"/> に並び、答えはテストが <see cref="FakeDialog.Raise"/> で出す</summary>
sealed class FakeUserAgent : ISipUserAgent
{
    public Channel<ISipDialog> IncomingChannel { get; } = Channel.CreateUnbounded<ISipDialog>();

    public ChannelReader<ISipDialog> Incoming => IncomingChannel.Reader;

    public Channel<(SipInvite Invite, FakeDialog Dialog)> Invites { get; } = Channel.CreateUnbounded<(SipInvite, FakeDialog)>();

    /// <summary>INVITE を出せない (TLS のつながりが切れた) 相手</summary>
    public HashSet<IPEndPoint> Unreachable { get; } = [];

    public ValueTask<ISipDialog> InviteAsync(SipInvite invite, CancellationToken ct)
    {
        if (Unreachable.Contains(invite.To.EndPoint)) throw new IOException("つながりが無い");
        var dialog = new FakeDialog(invite.To, remoteUser: invite.RequestUri, localUser: invite.FromUser, remoteSdp: null);
        Invites.Writer.TryWrite((invite, dialog));
        return ValueTask.FromResult<ISipDialog>(dialog);
    }
}

/// <summary>偽のダイアログ。こちらがしたこと (Ring・Accept など) は <see cref="Actions"/> に並ぶ</summary>
sealed class FakeDialog(SipPeer peer, string remoteUser, string localUser, string? remoteSdp) : ISipDialog
{
    readonly Channel<SipDialogEvent> events = Channel.CreateUnbounded<SipDialogEvent>();

    public string CallId { get; } = Guid.NewGuid().ToString("N");
    public string RemoteUser => remoteUser;
    public string? RemoteDisplayName => null;
    public string LocalUser => localUser;
    public SipPeer Peer => peer;
    public string? RemoteSdp => remoteSdp;
    public ChannelReader<SipDialogEvent> Events => events.Reader;

    /// <summary>「ring」「progress」「accept」「reject 486」「hangup」「reanswer」「rejectreoffer 488」と、送った SDP</summary>
    public Channel<(string Action, string? Sdp)> Actions { get; } = Channel.CreateUnbounded<(string, string?)>();

    public void Raise(SipDialogEvent e)
    {
        events.Writer.TryWrite(e);
        if (e is SipEnded) events.Writer.TryComplete();
    }

    public ValueTask RingAsync(string? sdp, CancellationToken ct) => Act(sdp is null ? "ring" : "progress", sdp);
    /// <summary>200 を送れない (ACK が来ない)</summary>
    public bool AcceptFails { get; set; }

    public ValueTask AcceptAsync(string sdp, CancellationToken ct)
    {
        Actions.Writer.TryWrite(("accept", sdp));
        return AcceptFails ? ValueTask.FromException(new IOException("ACK が来ない")) : ValueTask.CompletedTask;
    }
    public ValueTask RejectAsync(int statusCode, CancellationToken ct) => RejectAsync(statusCode, null, ct);
    public ValueTask RejectAsync(int statusCode, int? warning, CancellationToken ct) => End(warning is { } w ? $"reject {statusCode} {w}" : $"reject {statusCode}");
    /// <summary>相手が re-INVITE を取り消した (答えるときに InvalidOperationException)</summary>
    public bool ReofferCancelled { get; set; }

    public ValueTask AnswerReofferAsync(string sdp, CancellationToken ct)
    {
        Actions.Writer.TryWrite(("reanswer", sdp));
        return ReofferCancelled ? ValueTask.FromException(new InvalidOperationException("re-INVITE が無い")) : ValueTask.CompletedTask;
    }
    public ValueTask RejectReofferAsync(int statusCode, CancellationToken ct) => RejectReofferAsync(statusCode, null, ct);
    public ValueTask RejectReofferAsync(int statusCode, int? warning, CancellationToken ct) => Act(warning is { } w ? $"rejectreoffer {statusCode} {w}" : $"rejectreoffer {statusCode}");
    public ValueTask HangUpAsync(CancellationToken ct) => End("hangup");
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    ValueTask Act(string action, string? sdp = null)
    {
        Actions.Writer.TryWrite((action, sdp));
        return ValueTask.CompletedTask;
    }

    ValueTask End(string action)
    {
        Raise(new SipEnded(SipEndReason.LocalHangUp));
        return Act(action);
    }

    public async Task<(string Action, string? Sdp)> NextAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        return await Actions.Reader.ReadAsync(timeout.Token);
    }
}

sealed class FakeRegistrar : IRegistrar
{
    public ConcurrentDictionary<string, IReadOnlyList<SipContact>> Contacts { get; } = new();

    public IReadOnlyList<SipContact> Lookup(string extension) => Contacts.GetValueOrDefault(extension, []);
}

/// <summary>偽の RTP。受ける音は <see cref="Level"/> を並べた 1 枚を 20 ms ごと (<paramref name="time"/> の時計で) に返し、送った音は <see cref="Sent"/> に残す</summary>
sealed class FakeRtp(IPEndPoint local, short level, TimeProvider? time = null) : IRtpSession
{
    public IPEndPoint LocalEndPoint => local;
    public short Level => level;
    public RtpParameters? Parameters { get; private set; }
    public Channel<short> Sent { get; } = Channel.CreateUnbounded<short>();
    public Channel<DtmfEvent> DtmfIn { get; } = Channel.CreateUnbounded<DtmfEvent>();
    public Channel<char> DtmfSent { get; } = Channel.CreateUnbounded<char>();
    public bool Disposed { get; private set; }

    public void Configure(RtpParameters parameters) => Parameters = parameters;

    public void Send(ReadOnlySpan<short> frame) => Sent.Writer.TryWrite(frame[0]);

    /// <summary>受けられなくなった (ソケットが閉じた)</summary>
    public bool ReadFails { get; set; }

    public async ValueTask ReadAsync(Memory<short> frame, CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(20), time ?? TimeProvider.System, ct);
        if (ReadFails) throw new IOException("受けられない");
        frame.Span.Fill(level);
    }

    public ValueTask SendDtmfAsync(char digit, CancellationToken ct)
    {
        DtmfSent.Writer.TryWrite(digit);
        return ValueTask.CompletedTask;
    }

    public ChannelReader<DtmfEvent> Dtmf => DtmfIn.Reader;

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        Parameters?.Codec.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>偽の RTP を返す。受ける音の大きさはポートごとに違う (2・4・6…)</summary>
sealed class FakeRtpFactory(TimeProvider? time = null) : IRtpSessionFactory
{
    public ConcurrentQueue<FakeRtp> Opened { get; } = new();

    int next = 10000;

    /// <summary>ポートが尽きた</summary>
    public bool Exhausted { get; set; }

    public ValueTask<IRtpSession> OpenAsync(IPAddress localAddress, CancellationToken ct)
    {
        if (Exhausted) throw new InvalidOperationException("RTP のポートが空いていません");
        var port = Interlocked.Add(ref next, 2);
        var rtp = new FakeRtp(new IPEndPoint(localAddress, port), (short)(port - 10000), time);
        Opened.Enqueue(rtp);
        return ValueTask.FromResult<IRtpSession>(rtp);
    }
}
