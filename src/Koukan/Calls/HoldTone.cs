using Koukan.Codecs;

namespace Koukan.Calls;

/// <summary>
/// みなし保留で相手へ送る保留音 ([資料] 7.1.3。保留中も音を RTP で送る)。ド・ミ・ソ (0.3 秒ずつ) と 1.6 秒の無音を繰り返す。
/// 大きさは -21 dBm0 ほどで、端末設備等規則の別表第五号 (-3 dBm 以下) より十分小さい。回線では測って確かめる
/// </summary>
public sealed class HoldTone
{
    static readonly short[] Pattern = Build();

    int position;

    /// <summary>次の 1 枚 (<see cref="AudioFrame.Samples"/> 標本) を書く</summary>
    public void Next(Span<short> frame)
    {
        foreach (ref var sample in frame)
        {
            sample = Pattern[position];
            position = (position + 1) % Pattern.Length;
        }
    }

    static short[] Build()
    {
        const int note = AudioFrame.SampleRate * 3 / 10;
        // 頭と終わりを 20 ms で上げ下げする (ぶつっと鳴らさない)
        const double ramp = AudioFrame.Samples;
        double[] hertz = [523.25, 659.25, 783.99];
        var pattern = new short[note * hertz.Length + AudioFrame.SampleRate * 8 / 5];
        for (var n = 0; n < hertz.Length; n++)
            for (var i = 0; i < note; i++)
            {
                var fade = Math.Min(1, Math.Min(i, note - i) / ramp);
                pattern[n * note + i] = (short)(2000 * fade * Math.Sin(2 * Math.PI * hertz[n] * i / AudioFrame.SampleRate));
            }
        return pattern;
    }
}
