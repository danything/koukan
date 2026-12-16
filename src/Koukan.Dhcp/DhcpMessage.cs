using System.Buffers.Binary;
using System.Net;

namespace Koukan.Dhcp;

/// <summary>DHCP のメッセージの種類 (option 53、RFC 2132 の 9.6)</summary>
public enum DhcpMessageType : byte
{
    Discover = 1,
    Offer = 2,
    Request = 3,
    Decline = 4,
    Ack = 5,
    Nak = 6,
    Release = 7,
}

/// <summary>
/// DHCPv4 の 1 通 (RFC 2131 の 2 章)。ハードウェアは Ethernet (MAC は 6 バイト) だけ。
/// 同じ番号のオプションが並べば 1 つにつなぎ (RFC 3396)、option 52 (overload) なら sname と file の中も読む
/// </summary>
public sealed class DhcpMessage
{
    public const int ServerPort = 67;
    public const int ClientPort = 68;

    const int FixedLength = 236;
    static ReadOnlySpan<byte> Cookie => [99, 130, 83, 99];

    /// <summary>1 は端末から (BOOTREQUEST)、2 はサーバから (BOOTREPLY)</summary>
    public byte Op { get; init; } = 1;

    public uint TransactionId { get; init; }

    /// <summary>始めてからの秒 (secs)</summary>
    public ushort Seconds { get; init; }

    /// <summary>答えをブロードキャストで求める (flags の一番上のビット)</summary>
    public bool Broadcast { get; init; }

    /// <summary>ciaddr。住所を持っていて延ばすときだけ入れる</summary>
    public IPAddress ClientAddress { get; init; } = IPAddress.Any;

    /// <summary>yiaddr。サーバが渡す住所</summary>
    public IPAddress YourAddress { get; init; } = IPAddress.Any;

    public IPAddress ServerAddress { get; init; } = IPAddress.Any;

    public IPAddress RelayAddress { get; init; } = IPAddress.Any;

    /// <summary>chaddr (MAC)</summary>
    public required byte[] HardwareAddress { get; init; }

    /// <summary>オプション (番号と中身)。書く順はこの順</summary>
    public List<(byte Code, byte[] Data)> Options { get; init; } = [];

    public DhcpMessageType? Type => Get(DhcpOption.MessageType) is [var t] ? (DhcpMessageType)t : null;

    public byte[]? Get(byte code) => Options.FirstOrDefault(o => o.Code == code).Data;

    public byte[] Encode()
    {
        var options = new List<byte>();
        foreach (var (code, data) in Options)
        {
            // 255 バイトを超えるものは同じ番号で分けて書く (RFC 3396)
            for (var i = 0; i == 0 || i < data.Length; i += 255)
            {
                var n = Math.Min(255, data.Length - i);
                options.Add(code);
                options.Add((byte)n);
                options.AddRange(data.AsSpan(i, n));
            }
        }
        options.Add(DhcpOption.End);
        // BOOTP の端末が受ける最小の 300 バイトまで埋める
        var b = new byte[Math.Max(300, FixedLength + 4 + options.Count)];
        b[0] = Op;
        b[1] = 1;
        b[2] = 6;
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(4), TransactionId);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(8), Seconds);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(10), Broadcast ? (ushort)0x8000 : (ushort)0);
        ClientAddress.TryWriteBytes(b.AsSpan(12, 4), out _);
        YourAddress.TryWriteBytes(b.AsSpan(16, 4), out _);
        ServerAddress.TryWriteBytes(b.AsSpan(20, 4), out _);
        RelayAddress.TryWriteBytes(b.AsSpan(24, 4), out _);
        HardwareAddress.CopyTo(b.AsSpan(28, 16));
        Cookie.CopyTo(b.AsSpan(FixedLength));
        options.CopyTo(b, FixedLength + 4);
        return b;
    }

    /// <summary>読めなければ null (短い・magic cookie が違う・Ethernet でない・オプションが壊れている)</summary>
    public static DhcpMessage? Parse(ReadOnlySpan<byte> b)
    {
        if (b.Length < FixedLength + 4 || b[0] is not (1 or 2) || b[1] != 1 || b[2] != 6 || !b.Slice(FixedLength, 4).SequenceEqual(Cookie)) return null;
        var options = new List<(byte, byte[])>();
        if (!ReadOptions(b[(FixedLength + 4)..], options, out var overload)) return null;
        // option 52: 1 は file、2 は sname、3 は両方にもオプションがある (RFC 2132 の 9.3。file から読む)
        if ((overload & 1) != 0 && !ReadOptions(b.Slice(108, 128), options, out _)) return null;
        if ((overload & 2) != 0 && !ReadOptions(b.Slice(44, 64), options, out _)) return null;
        // 同じ番号はつなぐ (RFC 3396)
        var joined = options.GroupBy(o => o.Item1).Select(g => (g.Key, g.SelectMany(o => o.Item2).ToArray())).ToList();
        return new DhcpMessage
        {
            Op = b[0],
            TransactionId = BinaryPrimitives.ReadUInt32BigEndian(b[4..]),
            Seconds = BinaryPrimitives.ReadUInt16BigEndian(b[8..]),
            Broadcast = (b[10] & 0x80) != 0,
            ClientAddress = new IPAddress(b.Slice(12, 4)),
            YourAddress = new IPAddress(b.Slice(16, 4)),
            ServerAddress = new IPAddress(b.Slice(20, 4)),
            RelayAddress = new IPAddress(b.Slice(24, 4)),
            HardwareAddress = b.Slice(28, 6).ToArray(),
            Options = joined,
        };
    }

    static bool ReadOptions(ReadOnlySpan<byte> b, List<(byte, byte[])> into, out int overload)
    {
        overload = 0;
        var i = 0;
        while (i < b.Length)
        {
            var code = b[i++];
            if (code == DhcpOption.Pad) continue;
            if (code == DhcpOption.End) return true;
            if (i >= b.Length || i + 1 + b[i] > b.Length) return false;
            var data = b.Slice(i + 1, b[i]).ToArray();
            i += 1 + data.Length;
            if (code == DhcpOption.Overload)
            {
                if (data is not [var o and >= 1 and <= 3]) return false;
                overload = o;
                continue;
            }
            into.Add((code, data));
        }
        // End が無いまま終わったものも、ここまでで受ける
        return true;
    }
}

/// <summary>使うオプションの番号 (RFC 2132 ほか)</summary>
public static class DhcpOption
{
    public const byte Pad = 0;
    public const byte SubnetMask = 1;
    public const byte Router = 3;
    public const byte RequestedAddress = 50;
    public const byte LeaseTime = 51;
    public const byte Overload = 52;
    public const byte MessageType = 53;
    public const byte ServerId = 54;
    public const byte ParameterRequestList = 55;
    public const byte MaxMessageSize = 57;
    public const byte RenewalTime = 58;
    public const byte RebindingTime = 59;
    public const byte ClientId = 61;
    /// <summary>SIP サーバ (RFC 3361)</summary>
    public const byte SipServers = 120;
    /// <summary>経路 (RFC 3442)</summary>
    public const byte ClasslessRoutes = 121;
    /// <summary>V-I Vendor Class (RFC 3925)</summary>
    public const byte VendorClass = 124;
    /// <summary>V-I Vendor-Specific Information (RFC 3925)</summary>
    public const byte VendorSpecific = 125;
    public const byte End = 255;
}
