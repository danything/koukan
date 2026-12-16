using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace Koukan.Dhcp;

/// <summary>
/// Linux の NIC 1 つで DHCP を送り受けする。住所の無いうちのブロードキャストは AF_PACKET (IP と UDP の頭は自分で書く) で送り、
/// 答えは住所の無いうちは AF_PACKET (住所の無い NIC へのユニキャストも見える) と、NIC に縛った UDP の 68 番 (ICMP の到達不能を返さないため) の両方で受ける。
/// サーバへのユニキャスト (延ばす・RELEASE) は UDP で送る。CAP_NET_RAW が要る
/// </summary>
public sealed class LinuxDhcpTransport : IDhcpTransport, IDisposable
{
    const ushort EthPIp = 0x0800;

    readonly int packet;
    readonly int index;
    readonly Socket udp;
    readonly Channel<DhcpMessage> received = Channel.CreateBounded<DhcpMessage>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest });
    readonly CancellationTokenSource stop = new();
    readonly Thread reader;

    public byte[] Mac { get; }

    public int InterfaceIndex => index;

    public LinuxDhcpTransport(string interfaceName)
    {
        index = (int)Libc.IfNameToIndex(interfaceName);
        if (index == 0) throw Libc.Error($"NIC {interfaceName} を探すの");
        Mac = ParseMac(File.ReadAllText($"/sys/class/net/{interfaceName}/address"));
        packet = Libc.Socket(Libc.AfPacket, Libc.SockDgram | Libc.SockCloexec, BinaryPrimitives.ReverseEndianness((short)EthPIp));
        if (packet < 0) throw Libc.Error("AF_PACKET のソケットを開くの");
        if (Libc.Bind(packet, LinkAddress(index, null, EthPIp)) < 0)
        {
            Libc.Close(packet);
            throw Libc.Error("AF_PACKET のソケットを NIC に付けるの");
        }
        udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        udp.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        // SO_BINDTODEVICE (SOL_SOCKET 1、25)
        udp.SetRawSocketOption(1, 25, Encoding.ASCII.GetBytes(interfaceName + "\0"));
        udp.EnableBroadcast = true;
        udp.Bind(new IPEndPoint(IPAddress.Any, DhcpMessage.ClientPort));
        reader = new Thread(ReadPackets) { IsBackground = true, Name = "dhcp-packet" };
        reader.Start();
        _ = ReadUdpAsync();
    }

    /// <summary>/sys/class/net/NIC/address の「aa:bb:cc:dd:ee:ff」</summary>
    internal static byte[] ParseMac(string text) =>
        [.. text.Trim().Split(':').Select(h => byte.Parse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture))];

    public async ValueTask SendAsync(DhcpMessage message, IPAddress? server, CancellationToken ct)
    {
        var payload = message.Encode();
        // AF_PACKET で受けるのは住所が無いあいだだけ (住所が付いた後の NIC の IP の流れを全部写さない)。プロトコル 0 で付け直すと受けない
        if (Libc.Bind(packet, LinkAddress(index, null, message.Broadcast ? EthPIp : (ushort)0)) < 0) throw Libc.Error("AF_PACKET のソケットを付け直すの");
        if (server is not null)
        {
            await udp.SendToAsync(payload, new IPEndPoint(server, DhcpMessage.ServerPort), ct);
            return;
        }
        var frame = Frame(message.ClientAddress, IPAddress.Broadcast, payload);
        var to = LinkAddress(index, [0xff, 0xff, 0xff, 0xff, 0xff, 0xff], EthPIp);
        if (Libc.SendTo(packet, frame, to) < 0) throw Libc.Error("DHCP のブロードキャスト");
    }

    public ValueTask<DhcpMessage> ReceiveAsync(CancellationToken ct) => received.Reader.ReadAsync(ct);

    /// <summary>sockaddr_ll (20 バイト)。宛先の MAC があれば入れる</summary>
    static byte[] LinkAddress(int ifindex, byte[]? mac, ushort protocol)
    {
        var a = new byte[20];
        BinaryPrimitives.WriteUInt16LittleEndian(a, Libc.AfPacket);
        BinaryPrimitives.WriteUInt16BigEndian(a.AsSpan(2), protocol);
        BinaryPrimitives.WriteInt32LittleEndian(a.AsSpan(4), ifindex);
        if (mac is not null)
        {
            a[11] = (byte)mac.Length;
            mac.CopyTo(a, 12);
        }
        return a;
    }

    /// <summary>IPv4 と UDP (68 から 67) の頭を付ける</summary>
    internal static byte[] Frame(IPAddress source, IPAddress destination, byte[] payload)
    {
        var f = new byte[20 + 8 + payload.Length];
        f[0] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(2), (ushort)f.Length);
        f[8] = 64;
        f[9] = 17;
        source.TryWriteBytes(f.AsSpan(12, 4), out _);
        destination.TryWriteBytes(f.AsSpan(16, 4), out _);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(10), Checksum(f.AsSpan(0, 20), 0));
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(20), DhcpMessage.ClientPort);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(22), DhcpMessage.ServerPort);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(24), (ushort)(8 + payload.Length));
        payload.CopyTo(f, 28);
        // UDP の検査和は送り元・宛先・17・長さの疑似ヘッダーも足す
        var pseudo = (uint)17 + (uint)(8 + payload.Length) + Sum(f.AsSpan(12, 8));
        var sum = Checksum(f.AsSpan(20), pseudo);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(26), sum == 0 ? (ushort)0xffff : sum);
        return f;
    }

    static uint Sum(ReadOnlySpan<byte> b)
    {
        uint s = 0;
        for (var i = 0; i < b.Length; i += 2) s += (uint)(b[i] << 8 | (i + 1 < b.Length ? b[i + 1] : 0));
        return s;
    }

    static ushort Checksum(ReadOnlySpan<byte> b, uint initial)
    {
        var s = initial + Sum(b);
        while (s >> 16 != 0) s = (s & 0xffff) + (s >> 16);
        return (ushort)~s;
    }

    /// <summary>AF_PACKET で受けた IPv4 の中から、UDP の 68 番宛ての DHCP を取り出す (断片は捨てる)</summary>
    internal static DhcpMessage? Unframe(ReadOnlySpan<byte> ip)
    {
        if (ip.Length < 28 || ip[0] >> 4 != 4 || ip[9] != 17) return null;
        var ihl = (ip[0] & 0x0f) * 4;
        if (ihl < 20 || ip.Length < ihl + 8 || (BinaryPrimitives.ReadUInt16BigEndian(ip[6..]) & 0x3fff) != 0) return null;
        var udpHeader = ip[ihl..];
        if (BinaryPrimitives.ReadUInt16BigEndian(udpHeader[2..]) != DhcpMessage.ClientPort) return null;
        var length = BinaryPrimitives.ReadUInt16BigEndian(udpHeader[4..]);
        if (length < 8 || length > udpHeader.Length) return null;
        return DhcpMessage.Parse(udpHeader[8..length]);
    }

    void ReadPackets()
    {
        var buffer = new byte[2048];
        while (!stop.IsCancellationRequested)
        {
            try
            {
                if (!Libc.WaitReadable(packet, 500)) continue;
                var n = Libc.Recv(packet, buffer);
                if (n > 0 && Unframe(buffer.AsSpan(0, (int)n)) is { Op: 2 } m) received.Writer.TryWrite(m);
            }
            catch (IOException)
            {
                if (stop.IsCancellationRequested) return;
                // 続けて失敗しても空回りしない
                Thread.Sleep(100);
            }
        }
    }

    async Task ReadUdpAsync()
    {
        var buffer = new byte[2048];
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var r = await udp.ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.Any, 0), stop.Token);
                if (DhcpMessage.Parse(buffer.AsSpan(0, r.ReceivedBytes)) is { Op: 2 } m) received.Writer.TryWrite(m);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                if (stop.IsCancellationRequested) return;
                await Task.Delay(100);
            }
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        reader.Join();
        Libc.Close(packet);
        udp.Dispose();
        stop.Dispose();
    }
}
