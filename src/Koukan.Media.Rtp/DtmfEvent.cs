namespace Koukan.Media.Rtp;

/// <summary>DTMF の 1 押し</summary>
/// <param name="Digit">0〜9・*・#・A〜D</param>
public readonly record struct DtmfEvent(char Digit, TimeSpan Duration)
{
    const string Digits = "0123456789*#ABCD";

    /// <summary>RFC 4733 の event の番号 (0〜15)。DTMF でなければ null</summary>
    public static int? ToEventCode(char digit)
    {
        var i = Digits.IndexOf(char.ToUpperInvariant(digit), StringComparison.Ordinal);
        return i < 0 ? null : i;
    }

    /// <summary>RFC 4733 の event の番号から。DTMF でなければ null</summary>
    public static char? FromEventCode(int code) => code is >= 0 and < 16 ? Digits[code] : null;
}
