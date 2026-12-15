namespace Koukan.Codecs;

/// <summary>koukan が扱うコーデック</summary>
public static class AudioCodecs
{
    /// <summary>内線との間で申し出る順 (良いものから)。HGW と Asterisk との間は PCMU だけ</summary>
    public static IReadOnlyList<CodecInfo> Preferred { get; } = [OpusCodec.Codec, G722Codec.Codec, UlawCodec.Codec];

    /// <summary>rtpmap の名前 (大文字と小文字は区別しない) から作る。知らない名前なら null</summary>
    public static IAudioCodec? Create(string name) => name.ToUpperInvariant() switch
    {
        "OPUS" => new OpusCodec(),
        "G722" => new G722Codec(),
        "PCMU" => new UlawCodec(),
        _ => null,
    };
}
