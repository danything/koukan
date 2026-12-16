using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace Koukan.Dhcp;

/// <summary>経路 (option 121)。Gateway が 0.0.0.0 なら同じリンクの上</summary>
public sealed record DhcpRoute(IPAddress Destination, int PrefixLength, IPAddress Gateway);

/// <summary>
/// ACK で受けた住所と設定。ひかり電話の網のもの (SIP サーバ・番号・ドメイン) も読む ([UNI] 本編の付属資料 B と、公開の実装で同じだった option 125 の中身)
/// </summary>
/// <param name="Renew">T1 (延ばしに行くまで)</param>
/// <param name="Rebind">T2 (どのサーバにでも聞くまで)</param>
/// <param name="SipServers">option 120 の IPv4 の住所</param>
/// <param name="SipServerNames">option 120 のドメイン名 (網は使わないが読む)</param>
/// <param name="Number">option 125 (企業番号 210) の 202。契約の番号</param>
/// <param name="Domain">option 125 (企業番号 210) の 204。SIP のドメイン</param>
public sealed record DhcpLease(
    IPAddress Address, int PrefixLength, IPAddress ServerId, TimeSpan LeaseTime, TimeSpan Renew, TimeSpan Rebind,
    IPAddress? Router, IReadOnlyList<DhcpRoute> Routes,
    IReadOnlyList<IPAddress> SipServers, IReadOnlyList<string> SipServerNames,
    string? Number, IReadOnlyList<string> AdditionalNumbers, string? Domain)
{
    /// <summary>NTT の企業番号 (IANA の Private Enterprise Number 210)</summary>
    public const uint NttEnterprise = 210;

    /// <summary>ACK から。住所・サーバの識別子・期限のどれかが無ければ null</summary>
    public static DhcpLease? From(DhcpMessage ack)
    {
        if (ack.YourAddress.Equals(IPAddress.Any) || ack.Get(DhcpOption.ServerId) is not [_, _, _, _] server
            || ack.Get(DhcpOption.LeaseTime) is not { Length: 4 } leaseBytes) return null;
        // 短すぎる期限は 60 秒にする (0 だと DISCOVER を止まらずに繰り返す)
        var lease = TimeSpan.FromSeconds(Math.Max(60, BinaryPrimitives.ReadUInt32BigEndian(leaseBytes)));
        TimeSpan? Seconds(byte code) => ack.Get(code) is { Length: 4 } v ? TimeSpan.FromSeconds(BinaryPrimitives.ReadUInt32BigEndian(v)) : null;
        // T1 < T2 < 期限にならなければ既定 (期限の 0.5 と 0.875。RFC 2131 の 4.4.5)
        var renew = Seconds(DhcpOption.RenewalTime) ?? lease * 0.5;
        var rebind = Seconds(DhcpOption.RebindingTime) ?? lease * 0.875;
        if (!(renew < rebind && rebind < lease)) (renew, rebind) = (lease * 0.5, lease * 0.875);
        var prefix = ack.Get(DhcpOption.SubnetMask) is { Length: 4 } mask && PrefixOf(mask) is { } p ? p : 32;
        var (sipAddresses, sipNames) = ack.Get(DhcpOption.SipServers) is { } sip ? ParseSipServers(sip) : ([], []);
        var (number, more, domain) = ack.Get(DhcpOption.VendorSpecific) is { } vendor ? ParseNtt(vendor) : (null, [], null);
        return new DhcpLease(ack.YourAddress, prefix, new IPAddress(server), lease, renew, rebind,
            ack.Get(DhcpOption.Router) is { Length: >= 4 } router ? new IPAddress(router.AsSpan(0, 4)) : null,
            ack.Get(DhcpOption.ClasslessRoutes) is { } routes ? ParseRoutes(routes) ?? [] : [],
            sipAddresses, sipNames, number, more, domain);
    }

    static int? PrefixOf(byte[] mask)
    {
        var m = BinaryPrimitives.ReadUInt32BigEndian(mask);
        var n = System.Numerics.BitOperations.PopCount(m);
        // 上から 1 が続くものだけ
        return n == 0 ? (m == 0 ? 0 : null) : m == uint.MaxValue << (32 - n) ? n : null;
    }

    /// <summary>option 120 (RFC 3361)。先頭の 0 はドメイン名の並び (RFC 1035 の 3.1、圧縮もある)、1 は IPv4 の住所の並び</summary>
    internal static (IReadOnlyList<IPAddress>, IReadOnlyList<string>) ParseSipServers(byte[] d)
    {
        if (d is [1, .. var rest] && rest.Length % 4 == 0 && rest.Length > 0)
            return ([.. rest.Chunk(4).Select(a => new IPAddress(a))], []);
        if (d is [0, ..])
        {
            var names = new List<string>();
            var i = 1;
            while (i < d.Length)
            {
                if (ReadName(d, ref i, 1) is not { } name) return ([], []);
                names.Add(name);
            }
            return ([], names);
        }
        return ([], []);
    }

    /// <summary>
    /// DNS の名前 (長さとラベルの並び、0 で終わる)。<paramref name="start"/> より前を指す圧縮 (RFC 1035 の 4.1.4) は、オプションの中身の中で追う。
    /// 読めなければ null
    /// </summary>
    internal static string? ReadName(byte[] d, ref int i, int start)
    {
        var labels = new List<string>();
        var pos = i;
        var jumped = false;
        for (var hops = 0; hops < 64; hops++)
        {
            if (pos >= d.Length) return null;
            var len = d[pos];
            if (len == 0)
            {
                if (!jumped) i = pos + 1;
                return labels.Count > 0 ? string.Join('.', labels) : null;
            }
            if ((len & 0xC0) == 0xC0)
            {
                if (pos + 1 >= d.Length) return null;
                var target = start + (((len & 0x3F) << 8) | d[pos + 1]);
                if (!jumped) i = pos + 2;
                jumped = true;
                if (target >= pos) return null;
                pos = target;
                continue;
            }
            if (len > 63 || pos + 1 + len > d.Length) return null;
            labels.Add(Encoding.ASCII.GetString(d, pos + 1, len));
            pos += 1 + len;
        }
        return null;
    }

    /// <summary>option 121 (RFC 3442)。幅・意味のあるバイト・ゲートウェイの並び。壊れていれば null</summary>
    internal static List<DhcpRoute>? ParseRoutes(byte[] d)
    {
        var routes = new List<DhcpRoute>();
        var i = 0;
        while (i < d.Length)
        {
            var width = d[i++];
            var significant = (width + 7) / 8;
            if (width > 32 || i + significant + 4 > d.Length) return null;
            var dest = new byte[4];
            d.AsSpan(i, significant).CopyTo(dest);
            i += significant;
            routes.Add(new DhcpRoute(new IPAddress(dest), width, new IPAddress(d.AsSpan(i, 4))));
            i += 4;
        }
        return routes;
    }

    /// <summary>
    /// option 125 (RFC 3925) の企業番号 210 の中。202 は番号 (文字)、203 は追加の番号 (カンマで並ぶか、203 が並ぶ)、204 はドメイン (DNS の名前の形)
    /// </summary>
    internal static (string?, IReadOnlyList<string>, string?) ParseNtt(byte[] d)
    {
        string? number = null, domain = null;
        var more = new List<string>();
        var i = 0;
        while (i + 5 <= d.Length)
        {
            var enterprise = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(i));
            var len = d[i + 4];
            var start = i + 5;
            if (start + len > d.Length) break;
            if (enterprise == NttEnterprise)
            {
                var j = start;
                while (j + 2 <= start + len)
                {
                    var code = d[j];
                    var n = d[j + 1];
                    if (j + 2 + n > start + len) break;
                    var value = d.AsSpan(j + 2, n);
                    switch (code)
                    {
                        case 202:
                            number = Encoding.ASCII.GetString(value);
                            break;
                        case 203:
                            more.AddRange(Encoding.ASCII.GetString(value).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                            break;
                        case 204:
                            var k = 0;
                            domain = ReadName(value.ToArray(), ref k, 0);
                            break;
                    }
                    j += 2 + n;
                }
            }
            i = start + len;
        }
        return (number, more, domain);
    }
}
