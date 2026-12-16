namespace Koukan.Codecs.Tests;

/// <summary>
/// コーデック。Opus と G.722 は Dockerfile の native の段で組んだ libopus と spandsp を読む
/// (<c>docker build --target test .</c> で流す。Windows の手元では読めない)
/// </summary>
[TestClass]
public sealed class CodecTests
{
    [TestMethod]
    public void μlawの決まった値()
    {
        // ITU-T G.711 の表の端と 0
        Assert.AreEqual(-32124, Ulaw.Decode(0x00));
        Assert.AreEqual(32124, Ulaw.Decode(0x80));
        Assert.AreEqual(0, Ulaw.Decode(0xFF));
        Assert.AreEqual(0, Ulaw.Decode(0x7F));
        Assert.AreEqual(0xFF, Ulaw.Encode(0));
        Assert.AreEqual(0x80, Ulaw.Encode(short.MaxValue));
        Assert.AreEqual(0x00, Ulaw.Encode(short.MinValue));
        Assert.AreEqual(0, Ulaw.Decode(Ulaw.Silence));
    }

    [TestMethod]
    public void μlawを行き来できる()
    {
        for (var pcm = short.MinValue + 1; pcm < short.MaxValue; pcm += 7)
        {
            var back = Ulaw.Decode(Ulaw.Encode((short)pcm));
            // μ-law は大きい値ほど粗い (段の幅の半分まで)
            Assert.IsLessThanOrEqualTo(Math.Max(8, Math.Abs(pcm) / 16), Math.Abs(back - pcm), $"{pcm} → {back}");
        }
        // 符号は表をそのまま引き直す
        for (var u = 0; u < 256; u++)
        {
            var pcm = Ulaw.Decode((byte)u);
            Assert.AreEqual(pcm, Ulaw.Decode(Ulaw.Encode(pcm)));
        }
    }

    [TestMethod]
    public void libopusは161()
    {
        Assert.StartsWith("libopus 1.6.1", OpusCodec.Version);
    }

    [TestMethod]
    [DataRow("opus")]
    [DataRow("G722")]
    [DataRow("PCMU")]
    public void 正弦波を行き来できる(string name)
    {
        using var codec = AudioCodecs.Create(name)!;
        var input = Sine(1000, 50);
        var output = new List<short>();
        var payload = new byte[AudioFrame.MaxPayloadBytes];
        var pcm = new short[AudioFrame.MaxSamples];
        for (var f = 0; f < 50; f++)
        {
            var bytes = codec.Encode(input.AsSpan(f * AudioFrame.Samples, AudioFrame.Samples), payload);
            if (name != "opus") Assert.AreEqual(AudioFrame.Samples, bytes);
            Assert.AreEqual(AudioFrame.Samples, codec.Decode(payload.AsSpan(0, bytes), pcm));
            output.AddRange(pcm.AsSpan(0, AudioFrame.Samples));
        }
        // 頭の 25 枚 (遅れと立ち上がり) は飛ばす
        var tail = output.Skip(25 * AudioFrame.Samples).ToArray();
        var at1k = Goertzel(tail, 1000);
        Assert.IsGreaterThan(20 * Goertzel(tail, 2500), at1k, $"{name}: 1 kHz の強さ");
        Assert.IsGreaterThan(0.5, at1k / Goertzel(input.Skip(25 * AudioFrame.Samples).ToArray(), 1000), $"{name}: 大きさ");
    }

    [TestMethod]
    [DataRow("opus")]
    [DataRow("G722")]
    [DataRow("PCMU")]
    public void 欠けを埋める(string name)
    {
        using var codec = AudioCodecs.Create(name)!;
        var input = Sine(1000, 10);
        var payload = new byte[AudioFrame.MaxPayloadBytes];
        var pcm = new short[AudioFrame.MaxSamples];
        var frame = new short[AudioFrame.Samples];
        for (var f = 0; f < 9; f++) codec.Decode(payload.AsSpan(0, codec.Encode(input.AsSpan(f * AudioFrame.Samples, AudioFrame.Samples), payload)), pcm);
        var next = payload.AsSpan(0, codec.Encode(input.AsSpan(9 * AudioFrame.Samples, AudioFrame.Samples), payload));
        // 次のパケットがあるとき (Opus は FEC) と無いとき (Opus は PLC)
        codec.Conceal(next, frame);
        if (name == "opus") Assert.IsGreaterThan(0.0, Goertzel(frame, 1000));
        codec.Conceal([], frame);
        if (name != "opus") Assert.IsTrue(frame.All(s => s == 0));
    }

    [TestMethod]
    [DataRow("opus", 0)]
    [DataRow("G722", AudioFrame.MaxSamples + 1)]
    [DataRow("PCMU", AudioFrame.MaxSamples + 1)]
    public void 読めないパケットはInvalidDataException(string name, int bytes)
    {
        using var codec = AudioCodecs.Create(name)!;
        Assert.ThrowsExactly<InvalidDataException>(() => codec.Decode(new byte[bytes], new short[AudioFrame.MaxSamples]));
    }

    [TestMethod]
    public void timestampの進み()
    {
        Assert.AreEqual(960, OpusCodec.Codec.TimestampStep);
        Assert.AreEqual(160, G722Codec.Codec.TimestampStep);
        Assert.IsNull(AudioCodecs.Create("PCMA"));
    }

    static short[] Sine(int hz, int frames) =>
        [.. Enumerable.Range(0, frames * AudioFrame.Samples).Select(i => (short)(8000 * Math.Sin(2 * Math.PI * hz * i / AudioFrame.SampleRate)))];

    /// <summary>ある周波数の強さ (Goertzel)</summary>
    static double Goertzel(ReadOnlySpan<short> x, int hz)
    {
        var coeff = 2 * Math.Cos(2 * Math.PI * hz / AudioFrame.SampleRate);
        double s1 = 0, s2 = 0;
        foreach (var v in x)
        {
            var s = v + coeff * s1 - s2;
            s2 = s1;
            s1 = s;
        }
        return Math.Sqrt(Math.Max(0, s1 * s1 + s2 * s2 - coeff * s1 * s2));
    }
}
