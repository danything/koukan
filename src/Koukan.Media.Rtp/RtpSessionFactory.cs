using System.Net;
using System.Net.Sockets;

namespace Koukan.Media.Rtp;

/// <summary>
/// RTP のセッションを、<paramref name="minPort"/> から <paramref name="maxPort"/> の偶数のポートで開く (RTCP の奇数は開けない)。
/// 使ったポートの次から順に探し、塞がっていれば次へ
/// </summary>
public sealed class RtpSessionFactory(int minPort, int maxPort) : IRtpSessionFactory
{
    readonly int _first = minPort + (minPort & 1);
    int _cursor = -1;

    public ValueTask<IRtpSession> OpenAsync(IPAddress localAddress, CancellationToken ct)
    {
        var count = (maxPort - _first) / 2 + 1;
        if (count <= 0) throw new ArgumentException($"RTP のポートの範囲に偶数が無い: {minPort}〜{maxPort}");
        var start = Interlocked.Increment(ref _cursor);
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var port = _first + (int)((uint)(start + i) % (uint)count) * 2;
            var socket = new Socket(localAddress.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                socket.Bind(new IPEndPoint(localAddress, port));
                return ValueTask.FromResult<IRtpSession>(new RtpSession(socket));
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                socket.Dispose();
            }
        }
        throw new InvalidOperationException($"RTP のポートが空いていない: {minPort}〜{maxPort}");
    }
}
