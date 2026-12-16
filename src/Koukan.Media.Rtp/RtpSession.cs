using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Koukan.Codecs;

namespace Koukan.Media.Rtp;

/// <summary><see cref="IRtpSession"/> の実装。ポートは <see cref="RtpSessionFactory"/> が取る</summary>
internal sealed class RtpSession : IRtpSession
{
    static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(AudioFrame.Milliseconds);

    /// <summary>DTMF の音の長さ (枚)。この後に終わりのパケットを 3 回送る</summary>
    const int DtmfFrames = 5;

    /// <summary>RFC 4733 の volume (-10 dBm0)</summary>
    const int DtmfVolume = 10;

    const int MaxPacket = 1500;

    readonly Socket _socket;
    readonly CancellationTokenSource _stop = new();
    readonly Task _receiving;
    readonly TimeProvider _time;
    readonly PeriodicTimer _clock;
    readonly Channel<DtmfEvent> _dtmf = Channel.CreateBounded<DtmfEvent>(new BoundedChannelOptions(32) { FullMode = BoundedChannelFullMode.DropOldest });

    // 送る側と受ける側で別の鍵を持つ。Configure と Dispose は両方を取る (送る側が先)
    readonly Lock _sendLock = new();
    readonly Lock _receiveLock = new();

    RtpParameters? _parameters;
    volatile IPEndPoint? _remote;
    SrtpContext? _sendSrtp;
    SrtpContext? _receiveSrtp;
    bool _disposed;

    // 送る側
    uint _ssrc = (uint)Random.Shared.NextInt64(1L << 32);
    ushort _seq = (ushort)Random.Shared.Next(1 << 16);
    uint _timestamp = (uint)Random.Shared.NextInt64(1L << 32);
    bool _marker = true;
    bool _sendingDtmf;

    // 受ける側
    readonly JitterBuffer _jitter = new();
    uint? _audioSsrc;
    readonly short[] _pcm = new short[AudioFrame.MaxSamples];
    int _pcmOffset;
    int _pcmCount;
    uint? _lastDtmfTimestamp;

    public RtpSession(Socket socket, TimeProvider time)
    {
        _socket = socket;
        _time = time;
        _clock = new PeriodicTimer(Frame, time);
        LocalEndPoint = (IPEndPoint)socket.LocalEndPoint!;
        _receiving = ReceiveLoopAsync();
    }

    public IPEndPoint LocalEndPoint { get; }

    public ChannelReader<DtmfEvent> Dtmf => _dtmf.Reader;

    public void Configure(RtpParameters parameters)
    {
        lock (_sendLock)
            lock (_receiveLock)
            {
                // 投げたときは、渡されたコーデックは呼ぶ側のまま
                ObjectDisposedException.ThrowIf(_disposed, this);
                var old = _parameters;
                // 新しい文脈を先に作る (鍵が壊れていれば何も変えずに投げる)。鍵が同じなら ROC と窓を続ける
                // 送り先が SDP で変わったら別のストリームにする (SSRC と seq を選び直し、SRTP の ROC も 0 から。UNI 別表 1 の B.1.1.6)
                var moved = old is not null && !old.Remote.Equals(parameters.Remote);
                var sendKeep = !moved && SameKey(old?.SendKey, parameters.SendKey);
                var receiveKeep = SameKey(old?.ReceiveKey, parameters.ReceiveKey);
                var send = sendKeep ? _sendSrtp : Create(parameters.SendKey);
                SrtpContext? receive;
                try
                {
                    receive = receiveKeep ? _receiveSrtp : Create(parameters.ReceiveKey);
                }
                catch
                {
                    if (!sendKeep) send?.Dispose();
                    throw;
                }
                if (!sendKeep) _sendSrtp?.Dispose();
                if (!receiveKeep) _receiveSrtp?.Dispose();
                _sendSrtp = send;
                _receiveSrtp = receive;
                if (old is null || !ReferenceEquals(old.Codec, parameters.Codec) || old.PayloadType != parameters.PayloadType)
                {
                    _jitter.Reset();
                    _pcmCount = 0;
                }
                if (old is not null && !ReferenceEquals(old.Codec, parameters.Codec)) old.Codec.Dispose();
                // 保留から戻った最初のパケットは話し始め (RFC 3551 の 4.1)
                if (old is { Sends: false } && parameters.Sends) _marker = true;
                // 送り先が SDP で変わらず鍵も同じなら、symmetric RTP で覚えた送り先を続ける (保留と戻し)
                if (old is null || moved || !receiveKeep) _remote = parameters.Remote;
                if (moved)
                {
                    _ssrc = (uint)Random.Shared.NextInt64(1L << 32);
                    _seq = (ushort)Random.Shared.Next(1 << 16);
                }
                _parameters = parameters;
            }
    }

    static bool SameKey(SrtpKey? a, SrtpKey? b) =>
        a is null ? b is null
        : b is not null && a.MasterKey.AsSpan().SequenceEqual(b.MasterKey) && a.MasterSalt.AsSpan().SequenceEqual(b.MasterSalt);

    static SrtpContext? Create(SrtpKey? key) => key is null ? null : new SrtpContext(key);

    public void Send(ReadOnlySpan<short> frame)
    {
        Span<byte> packet = stackalloc byte[MaxPacket];
        lock (_sendLock)
        {
            if (_parameters is not { } p || _disposed) return;
            var timestamp = _timestamp;
            _timestamp += (uint)p.Codec.Info.TimestampStep;
            if (_sendingDtmf || !p.Sends) return;
            var length = RtpPacket.HeaderLength + p.Codec.Encode(frame, packet[RtpPacket.HeaderLength..]);
            SendPacket(packet, length, p.PayloadType, _marker, timestamp);
            _marker = false;
        }
    }

    public async ValueTask SendDtmfAsync(char digit, CancellationToken ct)
    {
        var code = DtmfEvent.ToEventCode(digit) ?? throw new ArgumentException($"DTMF でない: {digit}", nameof(digit));
        int payloadType, step, eventStep;
        uint timestamp;
        lock (_sendLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_parameters is not { DtmfPayloadType: { } pt } p) throw new InvalidOperationException("相手が telephone-event を持たない");
            if (!p.Sends) throw new InvalidOperationException("保留で送らない");
            if (_sendingDtmf) throw new InvalidOperationException("DTMF を送っている途中");
            _sendingDtmf = true;
            payloadType = pt;
            step = p.Codec.Info.TimestampStep;
            eventStep = p.DtmfStep;
            timestamp = _timestamp;
        }
        var sent = 0;
        using var timer = new PeriodicTimer(Frame, _time);
        try
        {
            while (sent < DtmfFrames)
            {
                sent++;
                SendDtmfPacket(payloadType, timestamp, code, eventStep * sent, end: false, marker: sent == 1);
                await timer.WaitForNextTickAsync(ct);
            }
        }
        finally
        {
            // 止められても終わりは 20 ms おきに 3 回送る (相手の音が鳴りっぱなしにならないように)
            for (var i = 0; i < 3; i++)
            {
                if (i > 0) await timer.WaitForNextTickAsync(CancellationToken.None);
                SendDtmfPacket(payloadType, timestamp, code, eventStep * sent, end: true, marker: false);
            }
            lock (_sendLock)
            {
                _sendingDtmf = false;
                // 音の timestamp を DTMF の終わりより後にする (Send が呼ばれていなかったとき)
                var end = timestamp + (uint)(step * sent);
                if ((int)(_timestamp - end) < 0) _timestamp = end;
            }
        }
    }

    void SendDtmfPacket(int payloadType, uint timestamp, int code, int duration, bool end, bool marker)
    {
        Span<byte> packet = stackalloc byte[RtpPacket.HeaderLength + 4 + 10];
        var payload = packet[RtpPacket.HeaderLength..];
        payload[0] = (byte)code;
        payload[1] = (byte)((end ? 0x80 : 0) | DtmfVolume);
        BinaryPrimitives.WriteUInt16BigEndian(payload[2..], (ushort)Math.Min(duration, ushort.MaxValue));
        lock (_sendLock)
        {
            if (_disposed || _parameters is { Sends: false }) return;
            SendPacket(packet, RtpPacket.HeaderLength + 4, payloadType, marker, timestamp);
        }
    }

    /// <summary>頭を書き、SRTP なら暗号にして送る。_sendLock の中で呼ぶ</summary>
    void SendPacket(Span<byte> packet, int length, int payloadType, bool marker, uint timestamp)
    {
        RtpPacket.Write(packet, new RtpHeader(marker, payloadType, _seq++, timestamp, _ssrc));
        if (_sendSrtp is not null) length = _sendSrtp.Protect(packet, length);
        try
        {
            _socket.SendTo(packet[..length], SocketFlags.None, _remote!);
        }
        catch (SocketException)
        {
            // 届かない相手 (ICMP) は次の枚でまた試す
        }
    }

    public async ValueTask ReadAsync(Memory<short> frame, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frame.Length, AudioFrame.Samples, nameof(frame));
        if (!await _clock.WaitForNextTickAsync(ct)) throw new ObjectDisposedException(nameof(RtpSession));
        lock (_receiveLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Fill(frame.Span[..AudioFrame.Samples]);
        }
    }

    /// <summary>揺らぎを吸収した 1 枚を作る。_receiveLock の中で呼ぶ</summary>
    void Fill(Span<short> frame)
    {
        if (_pcmCount == 0 && _parameters is { } p)
        {
            _pcmOffset = 0;
            switch (_jitter.Pop(out var packet))
            {
                case JitterResult.Packet:
                    try
                    {
                        _pcmCount = p.Codec.Decode(packet, _pcm);
                    }
                    catch (InvalidDataException)
                    {
                        p.Codec.Conceal(default, frame);
                        return;
                    }
                    break;
                case JitterResult.Lost:
                    p.Codec.Conceal(packet, frame);
                    return;
            }
        }
        // 1 つのパケットが 20 ms より長ければ残りを次に回し、短ければ無音で埋める
        var n = Math.Min(_pcmCount, AudioFrame.Samples);
        _pcm.AsSpan(_pcmOffset, n).CopyTo(frame);
        frame[n..].Clear();
        _pcmOffset += n;
        _pcmCount -= n;
    }

    async Task ReceiveLoopAsync()
    {
        await Task.Yield();
        var buffer = new byte[MaxPacket + 64];
        EndPoint any = new IPEndPoint(_socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        while (!_stop.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, any, _stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
            {
                // Windows では、前に送った先の ICMP が ConnectionReset で、大きすぎるものが MessageSize で届く
                continue;
            }
            catch (SocketException)
            {
                return;
            }
            lock (_receiveLock) Receive(buffer.AsSpan(0, result.ReceivedBytes), (IPEndPoint)result.RemoteEndPoint);
        }
    }

    /// <summary>届いた 1 つ。_receiveLock の中で呼ぶ</summary>
    void Receive(Span<byte> data, IPEndPoint from)
    {
        if (_parameters is not { } p || _disposed) return;
        // 平文は SDP の相手からだけ受ける (HGW は NAT の内側にいない)
        if (_receiveSrtp is null && !from.Address.Equals(p.Remote.Address)) return;
        var length = data.Length;
        var newest = false;
        if (_receiveSrtp is not null && !_receiveSrtp.Unprotect(data, out length, out newest)) return;
        if (!RtpPacket.TryRead(data[..length], out var header, out var range)) return;
        var payload = data[range];
        if (header.PayloadType == p.PayloadType)
        {
            if (_audioSsrc != header.Ssrc)
            {
                _audioSsrc = header.Ssrc;
                _jitter.Reset();
            }
            _jitter.Push(header.Sequence, payload);
        }
        else if (header.PayloadType == p.DtmfPayloadType && payload.Length >= 4)
        {
            // 終わりのパケット (3 回届く) のうち初めの 1 つだけ知らせる
            if ((payload[1] & 0x80) != 0 && _lastDtmfTimestamp != header.Timestamp && DtmfEvent.FromEventCode(payload[0]) is { } digit)
            {
                _lastDtmfTimestamp = header.Timestamp;
                var duration = TimeSpan.FromSeconds(BinaryPrimitives.ReadUInt16BigEndian(payload[2..]) / (double)p.DtmfClock);
                _dtmf.Writer.TryWrite(new DtmfEvent(digit, duration));
            }
        }
        else return;
        // symmetric RTP: SRTP で確かめた、いちばん新しいパケットの送り元へ送り返す (遅れたものを別の住所から流し込まれても替えない)。
        // 平文は偽の送り元で乗っ取れるので SDP の住所のまま
        if (newest && !from.Equals(_remote)) _remote = from;
    }

    public async ValueTask DisposeAsync()
    {
        lock (_sendLock)
            lock (_receiveLock)
            {
                if (_disposed) return;
                _disposed = true;
            }
        _stop.Cancel();
        await _receiving;
        _socket.Dispose();
        _clock.Dispose();
        _dtmf.Writer.TryComplete();
        lock (_sendLock)
            lock (_receiveLock)
            {
                _parameters?.Codec.Dispose();
                _sendSrtp?.Dispose();
                _receiveSrtp?.Dispose();
            }
        _stop.Dispose();
    }
}
