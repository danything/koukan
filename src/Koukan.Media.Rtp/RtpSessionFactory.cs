using System.Net;
using System.Net.Sockets;

namespace Koukan.Media.Rtp;

/// <summary>
/// RTP のセッションを、決めた範囲の偶数のポートで開く (RTCP の奇数は開けない)。
/// 呼ぶたびに探し始めを 1 つずらし、塞がっていれば次へ。
/// 127.0.0.1 (Asterisk とのトランク) は外へ開けないので、範囲を使わず OS に任せる (範囲は外から来る内線の分だけにする)
/// </summary>
public sealed class RtpSessionFactory : IRtpSessionFactory
{
    readonly int _first;
    readonly int _count;
    int _cursor = -1;

    public RtpSessionFactory(int minPort, int maxPort)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(minPort, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxPort, IPEndPoint.MaxPort);
        _first = minPort + (minPort & 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPort, _first);
        _count = (maxPort - _first) / 2 + 1;
    }

    public ValueTask<IRtpSession> OpenAsync(IPAddress localAddress, CancellationToken ct)
    {
        // ループバックは 1 回だけ、ポート 0 (OS が空いているポートを選ぶ) で開く
        var loopback = IPAddress.IsLoopback(localAddress);
        var count = loopback ? 1 : _count;
        var start = loopback ? 0 : Interlocked.Increment(ref _cursor);
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var port = loopback ? 0 : _first + (int)((uint)(start + i) % (uint)count) * 2;
            var socket = new Socket(localAddress.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                socket.Bind(new IPEndPoint(localAddress, port));
                return ValueTask.FromResult<IRtpSession>(new RtpSession(socket));
            }
            catch (SocketException e)
            {
                socket.Dispose();
                if (e.SocketErrorCode is not (SocketError.AddressAlreadyInUse or SocketError.AccessDenied)) throw;
            }
        }
        throw new InvalidOperationException($"RTP のポートが空いていない: {_first}〜{_first + (_count - 1) * 2}");
    }
}
