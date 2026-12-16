using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Koukan.Transcription;

/// <summary>
/// 留守電の音声認識。WAV (8 kHz・16 bit・mono) を silero VAD で声の区間に分け、前後を 0.4 秒延ばして ReazonSpeech の k2 で読む。
/// 1 区間が 1 行。スレッドは 1 つ (4 つにしても速くならなかった)。
/// k2 は区間の頭に無音が無いと、頭の数秒をまとめて落とすことがある。ReazonSpeech の Python のパッケージと同じく、前後に 0.9 秒の無音を足して読む
/// </summary>
internal sealed unsafe class VoicemailStt : IDisposable
{
    public const int SampleRate = 8000;
    const int Pad = SampleRate * 4 / 10;
    const int Silence = SampleRate * 9 / 10;

    readonly nint recognizer;
    readonly nint vad;

    public VoicemailStt(string modelsDir)
    {
        var k2 = Path.Combine(modelsDir, "reazonspeech-k2-v2");
        var strings = new List<nint>();
        nint S(string s)
        {
            var p = Marshal.StringToCoTaskMemUTF8(s);
            strings.Add(p);
            return p;
        }
        try
        {
            var config = new Sherpa.RecognizerConfig
            {
                SampleRate = 16000,
                FeatureDim = 80,
                Encoder = S(Path.Combine(k2, "encoder-epoch-99-avg-1.int8.onnx")),
                Decoder = S(Path.Combine(k2, "decoder-epoch-99-avg-1.int8.onnx")),
                Joiner = S(Path.Combine(k2, "joiner-epoch-99-avg-1.int8.onnx")),
                Tokens = S(Path.Combine(k2, "tokens.txt")),
                NumThreads = 1,
                Provider = S("cpu"),
                DecodingMethod = S("greedy_search"),
            };
            recognizer = Sherpa.CreateOfflineRecognizer(config);
            if (recognizer == 0) throw new InvalidOperationException("ReazonSpeech のモデルを読めません");
            var vadConfig = new Sherpa.VadConfig
            {
                Model = S(Path.Combine(modelsDir, "silero_vad.onnx")),
                Threshold = 0.5f,
                MinSilenceDuration = 0.5f,
                MinSpeechDuration = 0.25f,
                WindowSize = 512,
                MaxSpeechDuration = 20,
                SampleRate = 2 * SampleRate,
                NumThreads = 1,
                Provider = S("cpu"),
            };
            vad = Sherpa.CreateVoiceActivityDetector(vadConfig, 600);
            if (vad == 0) throw new InvalidOperationException("silero VAD のモデルを読めません");
        }
        finally
        {
            foreach (var p in strings) Marshal.FreeCoTaskMem(p);
        }
    }

    /// <summary>区間ごとに読み、読めた行を順に返す</summary>
    public IEnumerable<string> Read(float[] samples)
    {
        foreach (var (start, end) in Segments(samples))
        {
            var text = Recognize(samples.AsSpan(start, end - start));
            if (text.Length > 0) yield return text;
        }
    }

    /// <summary>VAD の区間を前後に延ばす。silero VAD は 16 kHz しか受けないので、区間を探すときだけ線形に補って 2 倍にする</summary>
    List<(int Start, int End)> Segments(float[] samples)
    {
        var raw = new List<(int, int)>();
        var wide = new float[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
        {
            wide[2 * i] = samples[i];
            wide[2 * i + 1] = i + 1 < samples.Length ? (samples[i] + samples[i + 1]) / 2 : samples[i];
        }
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
        return Extend(raw, Pad, samples.Length);
    }

    void Drain(List<(int, int)> segments)
    {
        while (Sherpa.VadEmpty(vad) == 0)
        {
            var s = Sherpa.VadFront(vad);
            segments.Add(((int)s->Start / 2, ((int)s->Start + s->N) / 2));
            Sherpa.DestroySpeechSegment(s);
            Sherpa.VadPop(vad);
        }
    }

    /// <summary>区間を前後に <paramref name="pad"/> 標本ずつ延ばす。音の端と、隣の区間との間の真ん中で止める (つなぐと長くなり、k2 が落としやすい)</summary>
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

    string Recognize(ReadOnlySpan<float> samples)
    {
        var stream = Sherpa.CreateOfflineStream(recognizer);
        try
        {
            var padded = new float[Silence + samples.Length + Silence];
            samples.CopyTo(padded.AsSpan(Silence));
            fixed (float* p = padded) Sherpa.AcceptWaveformOffline(stream, SampleRate, p, padded.Length);
            Sherpa.DecodeOfflineStream(recognizer, stream);
            var result = Sherpa.GetOfflineStreamResult(stream);
            try
            {
                return PhoneNumbers.Normalize((Marshal.PtrToStringUTF8(*result) ?? "").Trim());
            }
            finally
            {
                Sherpa.DestroyOfflineRecognizerResult(result);
            }
        }
        finally
        {
            Sherpa.DestroyOfflineStream(stream);
        }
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
        Sherpa.DestroyOfflineRecognizer(recognizer);
    }
}
