namespace Koukan.Media.Rtp;

/// <summary>
/// 揺らぎの吸収。届いたパケットを seq で並べ直し、3 枚 (60 ms) 溜まってから 20 ms ごとに 1 つずつ出す。
/// 時計は持たない (出す間合いは呼ぶ側が持つ)。同時に呼ばない
/// </summary>
internal sealed class JitterBuffer
{
    /// <summary>出し始めるまでに溜める枚数</summary>
    public const int Delay = 3;

    /// <summary>これより溜まったら古いものを捨てる (相手の時計が速いとき)</summary>
    public const int MaxDepth = 10;

    /// <summary>出す位置からこれより離れた seq は、流れが飛んだとして溜め直す</summary>
    const int MaxJump = 100;

    readonly Dictionary<ushort, byte[]> _packets = [];
    bool _playing;
    bool _started;
    ushort _next;
    ushort _last;

    /// <summary>溜めているパケットの数</summary>
    public int Count => _packets.Count;

    public void Reset()
    {
        _packets.Clear();
        _playing = false;
        _started = false;
    }

    public void Push(ushort seq, ReadOnlySpan<byte> payload)
    {
        // 出し始める前 (読む側がまだ居ない) も溜めすぎない
        if (!_started && _packets.Count >= MaxDepth) Reset();
        if (_started)
        {
            var d = (short)(seq - _next);
            if (d <= -MaxJump || d >= MaxJump) Reset();
            else if (d < 0) return;
        }
        if (_packets.Count == 0 || (short)(seq - _last) > 0) _last = seq;
        _packets[seq] = payload.ToArray();
    }

    /// <summary>次の 1 枚。<see cref="JitterResult.Lost"/> なら <paramref name="packet"/> は欠けの次のパケット (無ければ null)</summary>
    public JitterResult Pop(out byte[]? packet)
    {
        packet = null;
        if (!_playing)
        {
            if (_packets.Count == 0) return JitterResult.Silence;
            var first = _packets.Keys.Aggregate((a, b) => (short)(a - b) < 0 ? a : b);
            if ((ushort)(_last - first) + 1 < Delay) return JitterResult.Silence;
            // 読み始めが遅れて多く溜まっていても、遅れは 3 枚にする
            _playing = _started = true;
            _next = (ushort)(_last - (Delay - 1));
            foreach (var seq in _packets.Keys)
                if ((short)(seq - _next) < 0) _packets.Remove(seq);
        }
        while ((short)(_last - _next) >= MaxDepth) _packets.Remove(_next++);
        if (_packets.Remove(_next, out packet))
        {
            _next++;
            return JitterResult.Packet;
        }
        // 欠け。何も無ければ相手が止まったので、次に届いたら溜め直す
        if (_packets.Count == 0) _playing = false;
        _next++;
        _packets.TryGetValue(_next, out packet);
        return JitterResult.Lost;
    }
}

internal enum JitterResult
{
    /// <summary>まだ溜めている (無音を出す)</summary>
    Silence,

    /// <summary>次のパケットがある</summary>
    Packet,

    /// <summary>欠け (コーデックで埋める)</summary>
    Lost,
}
