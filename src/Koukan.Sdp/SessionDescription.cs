using System.Globalization;
using System.Text;

namespace Koukan.Sdp;

/// <summary>
/// SDP (RFC 8866) のうち、音声の通話に要るところ。読み書きと申し出・答え (RFC 3264) はこのプロジェクトが持つ。
/// SIP と RTP の型には依らない (通話の制御が間をつなぐ)
/// </summary>
/// <param name="SessionId">o= の sess-id</param>
/// <param name="Version">o= の sess-version。同じ通話で中身を変えるたびに 1 足す</param>
/// <param name="Address">セッションの c= の住所 (メディアごとの c= が無いときに使う)</param>
/// <param name="Media">m= の並び (順は申し出と答えでそろえる)</param>
public sealed partial record SessionDescription(ulong SessionId, ulong Version, string Address, IReadOnlyList<MediaDescription> Media)
{
    /// <summary>
    /// 読む。読めなければ <see cref="FormatException"/>。行の終わりは CRLF でも LF でもよい。
    /// 知らない行と属性は読み捨てる。a=rtpmap の無い動的なペイロード型は <see cref="MediaDescription.Formats"/> に入れない
    /// </summary>
    public static SessionDescription Parse(string text)
    {
        var sawVersion = false;
        (ulong Id, ulong Version)? origin = null;
        string? sessionAddress = null;
        var sessionDirection = MediaDirection.SendRecv;
        var media = new List<MediaReader>();
        MediaReader? current = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }
            if (line.Length < 2 || line[1] != '=')
            {
                throw new FormatException($"SDP の行が読めない: {line}");
            }
            var value = line[2..];
            switch (line[0])
            {
                case 'v':
                    sawVersion = value == "0" ? true : throw new FormatException($"SDP の版が 0 でない: {value}");
                    break;
                case 'o' when current is null:
                    origin = ParseOrigin(value);
                    break;
                case 'c':
                    var address = ParseConnection(value);
                    if (current is null)
                    {
                        sessionAddress = address;
                    }
                    else
                    {
                        current.Address = address;
                    }
                    break;
                case 'm':
                    current = new MediaReader(value);
                    media.Add(current);
                    break;
                case 'a' when current is null:
                    sessionDirection = ParseDirection(value) ?? sessionDirection;
                    break;
                case 'a':
                    current.Attribute(value);
                    break;
            }
        }
        if (!sawVersion || origin is not { } o)
        {
            throw new FormatException("SDP に v= か o= が無い");
        }
        var built = media.Select(m => m.Build(sessionDirection)).ToList();
        if (sessionAddress is null && built.Any(m => m.Port != 0 && m.Address is null))
        {
            throw new FormatException("SDP に c= が無い");
        }
        var session = sessionAddress ?? built.Select(m => m.Address).FirstOrDefault(a => a is not null)
            ?? throw new FormatException("SDP に c= が無い");
        return new SessionDescription(o.Id, o.Version, session, built);
    }

    /// <summary>書く (行の終わりは CRLF)。Port 0 の m= は m= の行だけ</summary>
    public string Format()
    {
        var sb = new StringBuilder();
        void Line(string line) => sb.Append(line).Append("\r\n");
        Line("v=0");
        Line(string.Create(CultureInfo.InvariantCulture, $"o=- {SessionId} {Version} IN {AddressType(Address)} {Address}"));
        Line("s=-");
        Line($"c=IN {AddressType(Address)} {Address}");
        Line("t=0 0");
        foreach (var m in Media)
        {
            Line(string.Create(CultureInfo.InvariantCulture, $"m={m.Kind} {m.Port} {m.Protocol} {string.Join(' ', m.FormatTokens)}"));
            if (m.Port == 0)
            {
                continue;
            }
            if (m.Address is { } address && address != Address)
            {
                Line($"c=IN {AddressType(address)} {address}");
            }
            foreach (var f in m.Formats)
            {
                Line(string.Create(CultureInfo.InvariantCulture, $"a=rtpmap:{f.PayloadType} {f.Rtpmap}"));
                if (f.Fmtp is not null)
                {
                    Line(string.Create(CultureInfo.InvariantCulture, $"a=fmtp:{f.PayloadType} {f.Fmtp}"));
                }
            }
            foreach (var c in m.Crypto ?? [])
            {
                Line(string.Create(CultureInfo.InvariantCulture, $"a=crypto:{c.Tag} {c.Suite} inline:{c.KeyParams}"));
            }
            if (m.Ptime is { } ptime)
            {
                Line(string.Create(CultureInfo.InvariantCulture, $"a=ptime:{ptime}"));
            }
            Line("a=" + m.Direction.ToString().ToLowerInvariant());
        }
        return sb.ToString();
    }

    static string AddressType(string address) => address.Contains(':', StringComparison.Ordinal) ? "IP6" : "IP4";

    // o=<username> <sess-id> <sess-version> <nettype> <addrtype> <unicast-address>
    static (ulong, ulong) ParseOrigin(string value)
    {
        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 6
            || !ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            || !ulong.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var version))
        {
            throw new FormatException($"SDP の o= が読めない: {value}");
        }
        return (id, version);
    }

    // c=IN IP4 <address>[/ttl]
    static string ParseConnection(string value)
    {
        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || parts[0] != "IN" || parts[1] is not ("IP4" or "IP6"))
        {
            throw new FormatException($"SDP の c= が読めない: {value}");
        }
        return parts[2].Split('/')[0];
    }

    static MediaDirection? ParseDirection(string attribute) => attribute switch
    {
        "sendrecv" => MediaDirection.SendRecv,
        "sendonly" => MediaDirection.SendOnly,
        "recvonly" => MediaDirection.RecvOnly,
        "inactive" => MediaDirection.Inactive,
        _ => null,
    };

    static int ParseInt(string value, string line) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : throw new FormatException($"SDP の数が読めない: {line}");

    /// <summary>m= 1 つ分の行を集めて <see cref="MediaDescription"/> にする</summary>
    sealed class MediaReader
    {
        // RFC 3551 の静的なペイロード型 (a=rtpmap が無くてもよいもの) のうち、電話で見るもの
        static readonly Dictionary<int, (string Name, int ClockRate)> Static = new()
        {
            [0] = ("PCMU", 8000),
            [3] = ("GSM", 8000),
            [4] = ("G723", 8000),
            [8] = ("PCMA", 8000),
            [9] = ("G722", 8000),
            [18] = ("G729", 8000),
        };

        readonly string kind;
        readonly int port;
        readonly string protocol;
        readonly string[] tokens;
        readonly Dictionary<int, (string Name, int ClockRate, int Channels)> rtpmaps = [];
        readonly Dictionary<int, string> fmtps = [];
        readonly List<SdpCrypto> crypto = [];
        int? ptime;
        MediaDirection? direction;

        public string? Address { get; set; }

        // m=<media> <port>[/<count>] <proto> <fmt> ...
        public MediaReader(string value)
        {
            var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4)
            {
                throw new FormatException($"SDP の m= が読めない: {value}");
            }
            kind = parts[0];
            port = ParseInt(parts[1].Split('/')[0], value);
            protocol = parts[2];
            tokens = parts[3..];
        }

        public void Attribute(string value)
        {
            var colon = value.IndexOf(':', StringComparison.Ordinal);
            var name = colon < 0 ? value : value[..colon];
            var rest = colon < 0 ? "" : value[(colon + 1)..];
            switch (name)
            {
                case "rtpmap":
                    {
                        // <pt> <name>/<clock>[/<channels>]
                        var (pt, encoding) = SplitPayloadType(rest, value);
                        var e = encoding.Split('/');
                        if (e.Length is < 2 or > 3)
                        {
                            throw new FormatException($"SDP の rtpmap が読めない: {value}");
                        }
                        rtpmaps[pt] = (e[0], ParseInt(e[1], value), e.Length == 3 ? ParseInt(e[2], value) : 1);
                        break;
                    }
                case "fmtp":
                    {
                        var (pt, parameters) = SplitPayloadType(rest, value);
                        fmtps[pt] = parameters;
                        break;
                    }
                case "crypto":
                    {
                        // <tag> <suite> inline:<key||lifetime|MKI> [session-params]。
                        // 鍵が複数のものと session-params の付いたものは扱わないので読み捨てる (選べなければ答えない)
                        var parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length == 3
                            && parts[2].StartsWith("inline:", StringComparison.Ordinal)
                            && !parts[2].Contains(';', StringComparison.Ordinal))
                        {
                            crypto.Add(new SdpCrypto(ParseInt(parts[0], value), parts[1], parts[2]["inline:".Length..]));
                        }
                        break;
                    }
                case "ptime":
                    ptime = ParseInt(rest, value);
                    break;
                default:
                    direction = ParseDirection(value) ?? direction;
                    break;
            }
        }

        static (int, string) SplitPayloadType(string rest, string line)
        {
            var space = rest.IndexOf(' ', StringComparison.Ordinal);
            if (space < 0)
            {
                throw new FormatException($"SDP の属性が読めない: {line}");
            }
            return (ParseInt(rest[..space], line), rest[(space + 1)..].Trim());
        }

        public MediaDescription Build(MediaDirection sessionDirection)
        {
            var formats = new List<PayloadFormat>();
            foreach (var token in tokens)
            {
                if (!int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var pt))
                {
                    continue;
                }
                var fmtp = fmtps.GetValueOrDefault(pt);
                if (rtpmaps.TryGetValue(pt, out var map))
                {
                    formats.Add(new PayloadFormat(pt, map.Name, map.ClockRate, map.Channels, fmtp));
                }
                else if (Static.TryGetValue(pt, out var known))
                {
                    formats.Add(new PayloadFormat(pt, known.Name, known.ClockRate, 1, fmtp));
                }
            }
            return new MediaDescription(
                kind,
                port,
                protocol,
                formats,
                tokens,
                direction ?? sessionDirection,
                Address,
                crypto.Count == 0 ? null : crypto,
                ptime);
        }
    }
}

/// <param name="Kind">audio・video など</param>
/// <param name="Port">0 なら断った m=</param>
/// <param name="Protocol">RTP/AVP か RTP/SAVP (SRTP)</param>
/// <param name="Formats">申し出る順 (良いものから)。telephone-event もここに入る</param>
/// <param name="FormatTokens">m= の書式の字句のまま (断る m= を同じ書式で返すため)。書くときは m= にこれを並べる</param>
/// <param name="Address">この m= の c= の住所。無ければ null (セッションのものを使う)</param>
/// <param name="Crypto">a=crypto (SDES、RFC 4568)。RTP/SAVP のときだけ</param>
/// <param name="Ptime">a=ptime (ms)。無ければ null</param>
public sealed record MediaDescription(
    string Kind,
    int Port,
    string Protocol,
    IReadOnlyList<PayloadFormat> Formats,
    IReadOnlyList<string> FormatTokens,
    MediaDirection Direction,
    string? Address = null,
    IReadOnlyList<SdpCrypto>? Crypto = null,
    int? Ptime = null);

/// <summary>m= のペイロード型 1 つと、その a=rtpmap・a=fmtp</summary>
public sealed record PayloadFormat(int PayloadType, string Name, int ClockRate, int Channels = 1, string? Fmtp = null)
{
    /// <summary>a=rtpmap の値 (ペイロード型の後ろ)</summary>
    public string Rtpmap => Channels == 1 ? $"{Name}/{ClockRate}" : $"{Name}/{ClockRate}/{Channels}";
}

/// <summary>a=crypto の値。<paramref name="KeyParams"/> は「inline:」の後ろ (base64 の鍵と塩、| の続き) をそのまま持つ</summary>
public sealed record SdpCrypto(int Tag, string Suite, string KeyParams);

/// <summary>a=sendrecv など。書いていなければ SendRecv</summary>
public enum MediaDirection
{
    SendRecv,
    SendOnly,
    RecvOnly,
    Inactive,
}
