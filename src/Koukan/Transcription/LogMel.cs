namespace Koukan.Transcription;

/// <summary>
/// Haas に入れる特徴量 (NeMo の log-mel)。Haas-ASR の ondevice/common/runtime.py の MelFrontend と同じ計算:
/// 高域を持ち上げ、10 ms ごとに 512 点の FFT、メルの束ね、log、メルの段ごとに平均 0・標準偏差 1 にそろえる。
/// 窓とメルの束ねの重みはモデルに付くもの (mel_window.f32・mel_filterbank.f32)
/// </summary>
internal sealed class LogMel
{
    public const int Mels = 128;
    public const int Hop = 160;
    const int Fft = 512;
    const int Bins = Fft / 2 + 1;
    const float PreEmphasis = 0.97f;
    const double LogGuard = 5.960464477539063e-08; // 2^-24
    const double StdEps = 1e-5;

    readonly float[] window = new float[Fft];
    readonly float[] bank;
    /// <summary>メルの段ごとの、重みが 0 でない範囲</summary>
    readonly (int From, int To)[] ranges = new (int, int)[Mels];
    readonly double[] cos = new double[Fft / 2];
    readonly double[] sin = new double[Fft / 2];

    /// <param name="window">窓 (512 点以下。真ん中に置く)</param>
    /// <param name="bank">メルの束ねの重み [128, 257]</param>
    public LogMel(ReadOnlySpan<float> window, float[] bank)
    {
        if (window.Length > Fft || bank.Length != Mels * Bins) throw new InvalidOperationException("Haas の特徴量のファイルの大きさが違います");
        window.CopyTo(this.window.AsSpan((Fft - window.Length) / 2));
        this.bank = bank;
        for (var m = 0; m < Mels; m++)
        {
            var row = bank.AsSpan(m * Bins, Bins);
            var from = row.IndexOfAnyExcept(0f);
            ranges[m] = from < 0 ? (0, 0) : (from, row.LastIndexOfAnyExcept(0f) + 1);
        }
        for (var i = 0; i < Fft / 2; i++) (sin[i], cos[i]) = Math.SinCos(-2 * Math.PI * i / Fft);
    }

    /// <summary>16 kHz の標本から [128, コマ] を作る。コマは標本 160 ごとに 1 つ (端数は捨てる)</summary>
    public (float[] Data, int Frames) Compute(ReadOnlySpan<float> samples)
    {
        var frames = samples.Length / Hop;
        var mel = new float[Mels * frames];
        var re = new double[Fft];
        var im = new double[Fft];
        Span<double> power = stackalloc double[Bins];
        for (var t = 0; t < frames; t++)
        {
            // コマの真ん中が t × 160 に来る。音の外は 0
            var start = t * Hop - Fft / 2;
            for (var i = 0; i < Fft; i++)
            {
                var n = start + i;
                re[i] = n < 0 || n >= samples.Length ? 0 : window[i] * (samples[n] - (n > 0 ? PreEmphasis * samples[n - 1] : 0));
            }
            Array.Clear(im);
            Transform(re, im);
            for (var k = 0; k < Bins; k++) power[k] = re[k] * re[k] + im[k] * im[k];
            for (var m = 0; m < Mels; m++)
            {
                var sum = 0.0;
                for (var k = ranges[m].From; k < ranges[m].To; k++) sum += bank[m * Bins + k] * power[k];
                mel[m * frames + t] = (float)Math.Log(sum + LogGuard);
            }
        }
        for (var m = 0; m < Mels; m++) Normalize(mel.AsSpan(m * frames, frames));
        return (mel, frames);
    }

    static void Normalize(Span<float> row)
    {
        double mean = 0, square = 0;
        foreach (var v in row) mean += v;
        mean /= row.Length;
        foreach (var v in row) square += (v - mean) * (v - mean);
        var std = row.Length > 1 ? Math.Sqrt(square / (row.Length - 1)) : 0;
        foreach (ref var v in row) v = (float)((v - mean) / (std + StdEps));
    }

    /// <summary>その場で書き換える 2 基底の FFT</summary>
    void Transform(double[] re, double[] im)
    {
        for (int i = 1, j = 0; i < Fft; i++)
        {
            var bit = Fft >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (re[i], re[j]) = (re[j], re[i]); // im は全部 0
        }
        for (var size = 2; size <= Fft; size <<= 1)
        {
            var half = size / 2;
            var step = Fft / size;
            for (var i = 0; i < Fft; i += size)
                for (var k = 0; k < half; k++)
                {
                    int a = i + k, b = a + half;
                    double c = cos[k * step], s = sin[k * step];
                    var x = re[b] * c - im[b] * s;
                    var y = re[b] * s + im[b] * c;
                    (re[b], im[b]) = (re[a] - x, im[a] - y);
                    (re[a], im[a]) = (re[a] + x, im[a] + y);
                }
        }
    }
}
