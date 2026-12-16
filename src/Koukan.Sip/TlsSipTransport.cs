using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;

namespace Koukan.Sip;

/// <summary>
/// TLS の SIP (内線と SIPIS、5061)。クライアント証明書を求め、自前の CA だけで確かめる。
/// 証明書が無い・合わないつながりは、SIP を 1 つも読まずに切る (パスワードを試させない)。締め出し中の証明書のつながりも切る
/// </summary>
public sealed class TlsSipTransport : ISipTransport
{
    /// <summary>TLS の握手を待つ長さ</summary>
    static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(3);

    /// <summary>同時のつながりの上限 (握手の済んだもの)</summary>
    const int MaxConnections = 256;

    /// <summary>同時の握手の上限 (全部と、1 つの住所 (IPv6 は /48) から)。証明書の無い相手が握手で枠を埋められないように</summary>
    const int MaxHandshakes = 64;

    const int MaxHandshakesPerAddress = 4;

    /// <summary>1 枚の証明書のつながりの上限。超えたら古いものを切る (網を移ったスマホの古いつながりも置き換わる)</summary>
    const int MaxPerCertificate = 8;

    /// <summary>何も届かなければ切る長さ (登録の更新は 3600 秒までに必ず来る)</summary>
    static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(65);

    /// <summary>書き込みを待つ長さ (受け取らない相手で詰まらないように)</summary>
    static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(10);

    sealed class Connection(SslStream stream, SipPeer peer, long seq)
    {
        public long Seq => seq;

        public SslStream Stream => stream;

        public SipPeer Peer => peer;

        public SemaphoreSlim WriteLock { get; } = new(1, 1);
    }

    readonly TcpListener listener;
    readonly Func<SslStreamCertificateContext> serverCertificate;
    readonly X509Certificate2Collection clientCa;
    readonly SipBans bans;
    readonly ConcurrentDictionary<string, Connection> connections = new();
    readonly Dictionary<string, int> handshaking = [];
    readonly Channel<SipReceived> received = Channel.CreateBounded<SipReceived>(new BoundedChannelOptions(1024) { FullMode = BoundedChannelFullMode.Wait });
    readonly CancellationTokenSource stop = new();
    readonly Task loop;
    long nextId;

    /// <param name="bind">待ち受ける住所とポート (5061)</param>
    /// <param name="host">Via と Contact に書く名前 (証明書の名前)</param>
    /// <param name="serverCertificate">サーバーの証明書 (鍵つき) と中間証明書。確かめる前のつながりごとに呼ぶので、ふだんは同じものを返し、cert-manager が更新したときだけ作り直す。投げずに、読めないときは呼ぶ側でログに出す (ここでは握手の失敗と見分けない)</param>
    /// <param name="clientCa">内線のクライアント証明書を直接出す自前の CA (これだけを信じる。中間 CA は使わない)</param>
    /// <param name="bans">締め出し (ダイジェスト認証の失敗を数える <see cref="SipRegistrar"/> と同じもの)</param>
    public TlsSipTransport(IPEndPoint bind, string host, Func<SslStreamCertificateContext> serverCertificate, X509Certificate2Collection clientCa, SipBans bans)
    {
        this.serverCertificate = serverCertificate;
        this.clientCa = clientCa;
        this.bans = bans;
        Host = host;
        listener = new TcpListener(bind);
        listener.Start();
        LocalEndPoint = (IPEndPoint)listener.LocalEndpoint;
        loop = AcceptLoopAsync();
    }

    public SipTransportKind Kind => SipTransportKind.Tls;

    public IPEndPoint LocalEndPoint { get; }

    public string Host { get; }

    public ChannelReader<SipReceived> Received => received.Reader;

    /// <summary>つながりが切れた (<see cref="SipPeer.ConnectionId"/>)。登録を消すのに使う。受ける側の例外は捨てる</summary>
    public event Action<string>? ConnectionClosed;

    async Task AcceptLoopAsync()
    {
        var handlers = new List<Task>();
        while (!stop.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await listener.AcceptSocketAsync(stop.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                // ファイルの数が尽きたときなどに空回りしない
                await Task.Delay(100, CancellationToken.None);
                continue;
            }
            var remote = (IPEndPoint)socket.RemoteEndPoint!;
            if (connections.Count >= MaxConnections || !EnterHandshake(remote.Address))
            {
                socket.Dispose();
                continue;
            }
            handlers.RemoveAll(t => t.IsCompleted);
            handlers.Add(HandleAsync(socket, remote));
        }
        await Task.WhenAll(handlers);
        received.Writer.TryComplete();
    }

    bool EnterHandshake(IPAddress address)
    {
        var key = Block(address);
        lock (handshaking)
        {
            var mine = handshaking.GetValueOrDefault(key);
            if (mine >= MaxHandshakesPerAddress || handshaking.Values.Sum() >= MaxHandshakes) return false;
            handshaking[key] = mine + 1;
            return true;
        }
    }

    void LeaveHandshake(IPAddress address)
    {
        var key = Block(address);
        lock (handshaking)
            if (--handshaking[key] == 0) handshaking.Remove(key);
    }

    /// <summary>IPv6 は /48 ごと (/48 までは 1 人でも持てるので、細かく数えると替えて枠を埋められる)</summary>
    static string Block(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (a.AddressFamily != AddressFamily.InterNetworkV6) return a.ToString();
        var bytes = a.GetAddressBytes();
        Array.Clear(bytes, 6, 10);
        return new IPAddress(bytes) + "/48";
    }

    async Task HandleAsync(Socket socket, IPEndPoint remote)
    {
        var seq = Interlocked.Increment(ref nextId);
        var id = seq.ToString(System.Globalization.CultureInfo.InvariantCulture);
        SslStream? stream = null;
        X509Certificate2? cert = null;
        try
        {
            // スマホが網を移ると古いつながりは何も言わずに消えるので、TCP のキープアライブで気づいて枠を空ける
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 300);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 30);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
            stream = new SslStream(new NetworkStream(socket, ownsSocket: true));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            timeout.CancelAfter(HandshakeTimeout);
            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificateContext = serverCertificate(),
                ClientCertificateRequired = true,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = (_, c, _, _) => c is not null && Trusted(c),
            }, timeout.Token);
            cert = stream.RemoteCertificate switch
            {
                X509Certificate2 c2 => c2,
                { } c => X509CertificateLoader.LoadCertificate(c.GetRawCertData()),
                null => null,
            };
        }
        catch (Exception)
        {
            // 証明書が無い・合わない・時間切れ・途中で切れた。パスワードを試す前なので締め出しには数えない
        }
        finally
        {
            LeaveHandshake(remote.Address);
        }
        await using var owned = stream;
        if (stream is null) socket.Dispose();
        if (stream is null || cert is null || bans.IsBanned(cert)) return;
        var connection = new Connection(stream, new SipPeer(SipTransportKind.Tls, remote, id, cert), seq);
        var same = connections.Values.Where(c => c.Peer.ClientCertificate!.Thumbprint == cert.Thumbprint).OrderBy(c => c.Seq).ToList();
        // 古いものを閉じると、その読みのループが抜けて片付ける
        foreach (var old in same.Take(same.Count - MaxPerCertificate + 1)) old.Stream.Dispose();
        connections[id] = connection;
        try
        {
            await ReadLoopAsync(connection);
        }
        finally
        {
            connections.TryRemove(id, out _);
            try
            {
                ConnectionClosed?.Invoke(id);
            }
            catch (Exception)
            {
                // 受け手の誤りで、受け付けのループと止める処理を落とさない
            }
        }
    }

    /// <summary>自前の CA だけを根にして、クライアント認証に使える証明書か</summary>
    bool Trusted(X509Certificate certificate)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(clientCa);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        // 相手の書いた AIA の URL へ取りに行かない
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.ApplicationPolicy.Add(new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.2"));
        var cert = certificate as X509Certificate2 ?? X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        try
        {
            return chain.Build(cert);
        }
        finally
        {
            foreach (var e in chain.ChainElements) e.Certificate.Dispose();
        }
    }

    async Task ReadLoopAsync(Connection connection)
    {
        var buffer = new byte[SipWire.MaxMessageSize + 4096];
        var filled = 0;
        // 頭を読んだ後、本文がそろうまでは頭を読み直さない (少しずつ送られても重くしない)
        var needed = 0;
        // 続けて届いた CRLF の数 (キープアライブが 2 回の読みに分かれても数える)
        var crlfs = 0;
        var cert = connection.Peer.ClientCertificate!;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        try
        {
            while (true)
            {
                idle.CancelAfter(IdleTimeout);
                var n = await connection.Stream.ReadAsync(buffer.AsMemory(filled), idle.Token);
                if (n == 0) return;
                filled += n;
                if (filled < needed) continue;
                while (true)
                {
                    // ダイジェスト認証に続けて失敗した証明書は切る (キープアライブだけでも残さない)
                    if (bans.IsBanned(cert)) return;
                    var length = SipWire.FrameLength(buffer.AsSpan(0, filled), out var skip, out needed);
                    crlfs += skip / 2;
                    // RFC 5626 のキープアライブ (CRLF 2 つ) には CRLF 1 つで答える
                    if (crlfs >= 2)
                    {
                        crlfs = 0;
                        await WriteAsync(connection, "\r\n"u8.ToArray(), stop.Token);
                    }
                    if (length < 0) return;
                    if (length == 0)
                    {
                        if (skip > 0)
                        {
                            buffer.AsSpan(skip, filled - skip).CopyTo(buffer);
                            filled -= skip;
                            needed = Math.Max(0, needed - skip);
                        }
                        break;
                    }
                    crlfs = 0;
                    if (SipWire.Parse(buffer.AsSpan(skip, length), datagram: false) is not { } message) return;
                    await received.Writer.WriteAsync(new(message, connection.Peer), stop.Token);
                    var used = skip + length;
                    buffer.AsSpan(used, filled - used).CopyTo(buffer);
                    filled -= used;
                }
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
    }

    /// <summary>書く。待ちきれなければつながりを閉じて IOException</summary>
    static async Task WriteAsync(Connection connection, byte[] bytes, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(WriteTimeout);
        try
        {
            await connection.WriteLock.WaitAsync(timeout.Token);
            try
            {
                await connection.Stream.WriteAsync(bytes, timeout.Token);
                await connection.Stream.FlushAsync(timeout.Token);
            }
            finally
            {
                connection.WriteLock.Release();
            }
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            connection.Stream.Dispose();
            throw new IOException("TLS の書き込みが詰まった", e);
        }
    }

    public async ValueTask SendAsync(SipMessage message, SipPeer to, CancellationToken ct)
    {
        if (to.ConnectionId is not { } id || !connections.TryGetValue(id, out var connection))
            throw new IOException("TLS のつながりが無い");
        try
        {
            await WriteAsync(connection, SipWire.Serialize(message), ct);
        }
        catch (ObjectDisposedException e)
        {
            throw new IOException("TLS のつながりが切れた", e);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        listener.Stop();
        foreach (var c in connections.Values) c.Stream.Close();
        await loop;
        stop.Dispose();
    }
}
