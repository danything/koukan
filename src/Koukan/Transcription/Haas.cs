using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Koukan.Transcription;

/// <summary>
/// 日本語の音声認識 Haas-ja-v1.5 の int8 (docs/architecture.md の「文字起こし」)。公式の ONNX を <see cref="Ort"/> で動かす。
/// Haas-ASR の ondevice/onnx/run.py の、区切らずに読む側 (transcribe) と同じ流れ: log-mel → エンコーダ → TDT を貪欲に復号。
/// 話し方は聞こえたとおり (verbatim)、声の指定と単語の登録は使わない。
/// 大きさの定数はモデルの config.json の値。モデルを替えるときは確かめ直す
/// </summary>
internal sealed class Haas : IDisposable
{
    public const int SampleRate = 16000;
    const int Blank = 3072;
    const int JointSize = 640;
    const int StateSize = 48640;
    const int SpeakerSize = 192;
    /// <summary>1 つのコマで続けて出せる文字の数 (max_symbols)</summary>
    const int MaxSymbols = 10;

    // 30 秒を超える音は、30 秒ごとの前後 2 秒でいちばん静かな 0.1 秒の真ん中で切る
    const int Chunk = 30 * SampleRate;
    const int Search = 2 * SampleRate;
    const int QuietFrames = 10;

    readonly LogMel mel;
    readonly string[] vocab;
    readonly Ort.Session encoder;
    readonly Ort.Session step;
    readonly Ort.Session joint;

    /// <param name="ort">閉じるのは呼ぶ側 (<see cref="Dispose"/> の後)</param>
    /// <param name="dir">モデルのフォルダ</param>
    public Haas(Ort ort, string dir)
    {
        mel = new LogMel(Floats(Path.Combine(dir, "mel_window.f32")), Floats(Path.Combine(dir, "mel_filterbank.f32")));
        using (var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, "vocab.json"))))
            vocab = [.. json.RootElement.EnumerateArray().Select(e => e.GetString()!)];
        // 重み (encoder_weights.bin) は encoder.onnx の隣から ONNX Runtime が読む
        encoder = ort.Open(Path.Combine(dir, "encoder.onnx"));
        step = ort.Open(Path.Combine(dir, "decoder_step.onnx"));
        joint = ort.Open(Path.Combine(dir, "decoder_joint.onnx"));
    }

    static float[] Floats(string path) => MemoryMarshal.Cast<byte, float>(File.ReadAllBytes(path)).ToArray();

    /// <summary>16 kHz の音を文字にする</summary>
    public string Read(ReadOnlySpan<float> samples)
    {
        var text = new StringBuilder();
        foreach (var (start, end) in Split(samples))
        {
            if (end - start < 2 * LogMel.Hop) continue;
            var (data, frames) = mel.Compute(samples[start..end]);
            text.Append(Detokenize(Decode(Encode(data, frames)).Select(i => vocab[i])));
        }
        return text.ToString();
    }

    /// <summary>エンコーダ。80 ms ごとに 640 個の値</summary>
    float[] Encode(float[] data, int frames)
    {
        var encoded = encoder.Run(
            [
                new("mel", data, [1, LogMel.Mels, frames]),
                new("speaker_embedding", new float[SpeakerSize], [1, SpeakerSize]),
                new("speaker_weight", new float[1], [1]),
            ],
            ["encoded_projected", "encoded_length"]);
        return ((float[])encoded[0].Data)[..(((int[])encoded[1].Data)[0] * JointSize)];
    }

    /// <summary>復号。文字の番号の列</summary>
    internal List<int> Decode(float[] features)
    {
        OrtTensor Frame(int t) => new("encoded_projected", features.AsSpan(t * JointSize, JointSize).ToArray(), [1, JointSize]);
        var state = new float[StateSize];
        float[] projected = [];
        return Greedy(features.Length / JointSize, Blank, MaxSymbols,
            t =>
            {
                var o = joint.Run([Frame(t), new("decoder_projected", projected, [1, JointSize])], ["token", "duration"]);
                return (((int[])o[0].Data)[0], ((int[])o[1].Data)[0]);
            },
            (label, t) =>
            {
                var o = step.Run(
                    [new("label", new[] { label }, [1]), new("decoder_state", state, [1, StateSize]), new("mode", new int[1], [1]), Frame(t)],
                    ["decoder_projected", "next_decoder_state", "token", "duration"]);
                (projected, state) = ((float[])o[0].Data, (float[])o[1].Data);
                return (((int[])o[2].Data)[0], ((int[])o[3].Data)[0]);
            });
    }

    /// <summary>
    /// TDT (文字と、次に見るコマまでの幅を一緒に出す transducer) の貪欲な復号。ondevice/common/decoder.py の greedy_chunk を、音を 1 度に渡す形にしたもの
    /// </summary>
    /// <param name="joint">今の文字の列のまま、コマ t で出す文字と幅 (0〜4)</param>
    /// <param name="step">文字を列に足し、コマ t で次に出す文字と幅。始まりは空 (blank) を足す</param>
    public static List<int> Greedy(int frames, int blank, int maxSymbols, Func<int, (int Token, int Duration)> joint, Func<int, int, (int Token, int Duration)> step)
    {
        var labels = new List<int>();
        if (frames == 0) return labels;
        int t = 0, last = -1, repeats = 0;
        var (token, duration) = step(blank, 0);
        while (t < frames)
        {
            var at = t;
            // 空は必ず 1 コマは進む
            t += token == blank ? Math.Max(duration, 1) : duration;
            while (token == blank && t < frames)
            {
                at = t;
                (token, duration) = joint(t);
                t += token == blank ? Math.Max(duration, 1) : duration;
            }
            if (token == blank) break;
            labels.Add(token);
            repeats = at == last ? repeats + 1 : 1;
            last = at;
            if (repeats >= maxSymbols && t == at) t++;
            if (t < frames) (token, duration) = step(token, t);
        }
        return labels;
    }

    /// <summary>SentencePiece の片をつなぐ。▁ は空白、&lt;0xNN&gt; は UTF-8 の 1 バイト。句読点の前の空白は消す</summary>
    public static string Detokenize(IEnumerable<string> pieces)
    {
        const string Punctuation = "!\"#%&,./:?‐’“”、。";
        var bytes = new List<byte>();
        foreach (var piece in pieces)
        {
            if (piece.Length == 6 && piece.StartsWith("<0x", StringComparison.Ordinal)) bytes.Add(byte.Parse(piece.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            else bytes.AddRange(Encoding.UTF8.GetBytes(piece == "<unk>" ? " ⁇ " : piece.Replace('▁', ' ')));
        }
        var text = Encoding.UTF8.GetString(CollectionsMarshal.AsSpan(bytes));
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
            if (!(char.IsWhiteSpace(text[i]) && i + 1 < text.Length && Punctuation.Contains(text[i + 1]))) result.Append(text[i]);
        return result.ToString().Trim();
    }

    /// <summary>30 秒を超える音を静かなところで切る。ondevice/common/runtime.py の split_at_quiet_points と同じく、10 ms 刻みで探す</summary>
    public static List<(int Start, int End)> Split(ReadOnlySpan<float> samples)
    {
        const int Window = QuietFrames * LogMel.Hop;
        var result = new List<(int, int)>();
        var start = 0;
        while (samples.Length - start > Chunk)
        {
            var low = start + Chunk - Search;
            var span = samples[low..Math.Min(samples.Length, start + Chunk + Search + Window)];
            var energy = new double[span.Length / LogMel.Hop];
            for (var i = 0; i < energy.Length; i++)
                foreach (var v in span.Slice(i * LogMel.Hop, LogMel.Hop)) energy[i] += v * v;
            var (best, quietest) = (0, double.MaxValue);
            for (var i = 0; i + QuietFrames <= energy.Length; i++)
            {
                var sum = 0.0;
                foreach (var e in energy.AsSpan(i, QuietFrames)) sum += e;
                if (sum < quietest) (best, quietest) = (i, sum);
            }
            var cut = low + best * LogMel.Hop + Window / 2;
            result.Add((start, cut));
            start = cut;
        }
        if (start < samples.Length) result.Add((start, samples.Length));
        return result;
    }

    public void Dispose()
    {
        joint.Dispose();
        step.Dispose();
        encoder.Dispose();
    }
}
