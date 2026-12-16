using System.Net;
using System.Net.Sockets;

namespace Koukan.Media.Rtp;

/// <summary>
/// RTP のセッションを、決めた範囲の偶数のポートで開く (RTCP の奇数は開けない)。
/// 呼ぶたびに探し始めを 1 つずらし、塞がっていれば次へ
/// </summary>
public sealed class RtpSessionFactory : IRtpSessionFactory
{
    readonly int _first;
    readonly int _count;
    int _cursor = -1;

    readonly int _dscp;
    readonly TimeProvider _time;

    /// <param name="dscp">IP の頭に付ける DSCP (ひかり電話の網へは最優先クラスの 46)。0 なら付けない</param>
    /// <param name="time">20 ms の時計。テストで速める (既定は TimeProvider.System)</param>
    public RtpSessionFactory(int minPort, int maxPort, int dscp = 0, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        ArgumentOutOfRangeException.ThrowIfLessThan(minPort, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxPort, IPEndPoint.MaxPort);
        _first = minPort + (minPort & 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPort, _first);
        _count = (maxPort - _first) / 2 + 1;
        _dscp = dscp;
    }

    public ValueTask<IRtpSession> OpenAsync(IPAddress localAddress, CancellationToken ct)
    {
        var start = Interlocked.Increment(ref _cursor);
        for (var i = 0; i < _count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var port = _first + (int)((uint)(start + i) % (uint)_count) * 2;
            var socket = new Socket(localAddress.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                socket.Bind(new IPEndPoint(localAddress, port));
                if (_dscp != 0 && localAddress.AddressFamily == AddressFamily.InterNetwork) socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService, _dscp << 2);
                return ValueTask.FromResult<IRtpSession>(new RtpSession(socket, _time));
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
