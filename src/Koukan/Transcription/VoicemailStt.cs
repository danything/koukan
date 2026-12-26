using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Koukan.Transcription;

/// <summary>
/// 留守電の音声認識。WAV (8 kHz・16 bit・mono) を 16 kHz にし、silero VAD で声の区間に分け、前後を 0.4 秒延ばして <see cref="Haas"/> で読む。
/// 1 区間が 1 行
/// </summary>
internal sealed unsafe class VoicemailStt : IDisposable
{
    public const int SampleRate = 8000;
    const int Pad = Haas.SampleRate * 4 / 10;

    readonly nint vad;
    readonly Haas haas;

    public VoicemailStt(Ort ort, string modelsDir)
    {
        var model = Marshal.StringToCoTaskMemUTF8(Path.Combine(modelsDir, "silero_vad.onnx"));
        var provider = Marshal.StringToCoTaskMemUTF8("cpu");
        try
        {
            var config = new Sherpa.VadConfig
            {
                Model = model,
                Threshold = 0.5f,
                MinSilenceDuration = 0.5f,
                MinSpeechDuration = 0.25f,
                WindowSize = 512,
                MaxSpeechDuration = 20,
                SampleRate = Haas.SampleRate,
                NumThreads = 1,
                Provider = provider,
            };
            vad = Sherpa.CreateVoiceActivityDetector(config, 600);
            if (vad == 0) throw new InvalidOperationException("silero VAD のモデルを読めません");
        }
        finally
        {
            Marshal.FreeCoTaskMem(model);
            Marshal.FreeCoTaskMem(provider);
        }
        haas = new Haas(ort, Path.Combine(modelsDir, "haas-ja-v1.5"));
    }

    /// <summary>区間ごとに読み、読めた行を順に返す</summary>
    public IEnumerable<string> Read(float[] samples)
    {
        var wide = Upsample(samples);
        foreach (var (start, end) in Segments(wide))
        {
            var text = PhoneNumbers.Normalize(haas.Read(wide.AsSpan(start, end - start)));
            if (text.Length > 0) yield return text;
        }
    }

    /// <summary>
    /// 8 kHz を 16 kHz にする。間の標本を、カイザー窓 (β 5) を掛けた sinc の前後 10 点ずつで補う。
    /// モデルを測ったときの SciPy の resample_poly(x, 2, 1) と同じ値になる
    /// </summary>
    public static float[] Upsample(ReadOnlySpan<float> samples)
    {
        const int Taps = 10;
        const double Beta = 5;
        var taps = new double[Taps];
        var sum = 1.0;
        for (var k = 0; k < Taps; k++)
        {
            var d = 2 * k + 1;
            taps[k] = Math.Sin(Math.PI * d / 2) / (Math.PI * d / 2) * Bessel(Beta * Math.Sqrt(1 - d * d / 400.0)) / Bessel(Beta);
            sum += 2 * taps[k];
        }
        // 係数の和を 2 (倍率) にそろえる
        var gain = 2 / sum;
        var wide = new float[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
        {
            wide[2 * i] = (float)(gain * samples[i]);
            var between = 0.0;
            for (var k = 0; k < Taps; k++)
            {
                if (i - k >= 0) between += taps[k] * samples[i - k];
                if (i + 1 + k < samples.Length) between += taps[k] * samples[i + 1 + k];
            }
            wide[2 * i + 1] = (float)(gain * between);
        }
        return wide;

        // 第 1 種の変形ベッセル関数 I0
        static double Bessel(double x)
        {
            double term = 1, total = 1;
            for (var n = 1; n < 30; n++) total += term *= x * x / (4.0 * n * n);
            return total;
        }
    }

    /// <summary>VAD の区間を前後に延ばす</summary>
    List<(int Start, int End)> Segments(float[] wide)
    {
        var raw = new List<(int, int)>();
        fixed (float* p = wide)
        {
            const int Window = 512;
            for (var i = 0; i + Window <= wide.Length; i += Window)
            {
                Sherpa.VadAcceptWaveform(vad, p + i, Window);
                Drain(raw);
            }
            Sherpa.VadFlush(vad);
            Drain(raw);
        }
        return Extend(raw, Pad, wide.Length);
    }

    void Drain(List<(int, int)> segments)
    {
        while (Sherpa.VadEmpty(vad) == 0)
        {
            var s = Sherpa.VadFront(vad);
            segments.Add(((int)s->Start, (int)s->Start + s->N));
            Sherpa.DestroySpeechSegment(s);
            Sherpa.VadPop(vad);
        }
    }

    /// <summary>区間を前後に <paramref name="pad"/> 標本ずつ延ばす。音の端と、隣の区間との間の真ん中で止める (同じ音を 2 度読まない)</summary>
    public static List<(int Start, int End)> Extend(List<(int Start, int End)> segments, int pad, int length)
    {
        var sorted = segments.OrderBy(x => x.Start).ToList();
        var result = new List<(int Start, int End)>(sorted.Count);
        for (var i = 0; i < sorted.Count; i++)
        {
            var (s, e) = sorted[i];
            var start = Math.Max(s - pad, i > 0 ? (sorted[i - 1].End + s) / 2 : 0);
            var end = Math.Min(e + pad, i + 1 < sorted.Count ? (e + sorted[i + 1].Start) / 2 : length);
            result.Add((Math.Max(0, start), Math.Min(length, end)));
        }
        return result;
    }

    /// <summary>WAV (PCM 16 bit・mono) を -1〜1 の標本にする。8 kHz でなければ <see cref="InvalidDataException"/></summary>
    public static float[] ReadWav(ReadOnlySpan<byte> wav)
    {
        if (wav.Length < 12 || !wav[..4].SequenceEqual("RIFF"u8) || !wav[8..12].SequenceEqual("WAVE"u8)) throw new InvalidDataException("WAV ではありません");
        var at = 12;
        var formatOk = false;
        while (at + 8 <= wav.Length)
        {
            var id = wav.Slice(at, 4);
            var size = BinaryPrimitives.ReadInt32LittleEndian(wav[(at + 4)..]);
            var body = wav.Slice(at + 8, Math.Clamp(size, 0, wav.Length - at - 8));
            if (id.SequenceEqual("fmt "u8) && body.Length >= 16)
                formatOk = BinaryPrimitives.ReadUInt16LittleEndian(body) == 1 && BinaryPrimitives.ReadUInt16LittleEndian(body[2..]) == 1
                    && BinaryPrimitives.ReadInt32LittleEndian(body[4..]) == SampleRate && BinaryPrimitives.ReadUInt16LittleEndian(body[14..]) == 16;
            else if (id.SequenceEqual("data"u8))
            {
                if (!formatOk) throw new InvalidDataException("8 kHz・16 bit・mono の WAV ではありません");
                var samples = new float[body.Length / 2];
                for (var i = 0; i < samples.Length; i++) samples[i] = BinaryPrimitives.ReadInt16LittleEndian(body[(i * 2)..]) / 32768f;
                return samples;
            }
            at += 8 + size + (size & 1);
            if (size < 0) break;
        }
        throw new InvalidDataException("WAV に音がありません");
    }

    public void Dispose()
    {
        Sherpa.DestroyVoiceActivityDetector(vad);
        haas.Dispose();
    }
}
