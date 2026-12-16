using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Koukan.Dhcp.Tests;

/// <summary>
/// 本物のソケットと netlink の通し。2 つのコンテナを同じ網に置いて手で流す (CI では流さない。KOUKAN_DHCP_E2E が無ければ飛ばす)。
/// <code>
/// wslc network create --subnet 10.231.7.0/24 koukan-dhcp
/// wslc run -d --name dhcp-server --network koukan-dhcp -e KOUKAN_DHCP_E2E=server -v ...:/src -w /src SDK dotnet run --project tests/Koukan.Dhcp.Tests -- --filter Name=Server
/// wslc run --rm --network koukan-dhcp --cap-add NET_ADMIN --cap-add NET_RAW -e KOUKAN_DHCP_E2E=client -v ...:/src -w /src SDK dotnet run --project tests/Koukan.Dhcp.Tests -- --filter Name=Client
/// </code>
/// 端末の側は eth0 に、偽のサーバから受けた 10.231.7.200/24 と経路 (198.51.100.0/24) を koukan の表に付け、止めたら外す
/// </summary>
[TestClass]
public sealed class LinuxEndToEndTests
{
    static readonly IPAddress Leased = IPAddress.Parse("10.231.7.200");

    public TestContext TestContext { get; set; } = null!;

    static string? Mode => Environment.GetEnvironmentVariable("KOUKAN_DHCP_E2E");

    /// <summary>偽のサーバ。UDP の 67 で受け、答えは 68 へブロードキャストする。2 分で終わる</summary>
    [TestMethod]
    public async Task Server()
    {
        if (Mode != "server") Assert.Inconclusive("KOUKAN_DHCP_E2E=server のときだけ");
        var server = new FakeDhcpServer(Leased, 24, IPAddress.Parse("10.231.7.2"));
        using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
        udp.Bind(new IPEndPoint(IPAddress.Any, DhcpMessage.ServerPort));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        var buffer = new byte[2048];
        var released = false;
        while (!released)
        {
            var r = await udp.ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.Any, 0), limit.Token);
            if (DhcpMessage.Parse(buffer.AsSpan(0, r.ReceivedBytes)) is not { Op: 1 } m) continue;
            released = m.Type == DhcpMessageType.Release;
            if (server.Handle(m, unicast: false) is { } reply)
                await udp.SendToAsync(reply.Encode(), new IPEndPoint(IPAddress.Broadcast, DhcpMessage.ClientPort), limit.Token);
        }
    }

    [TestMethod]
    public async Task Client()
    {
        if (Mode != "client") Assert.Inconclusive("KOUKAN_DHCP_E2E=client のときだけ");
        using var transport = new LinuxDhcpTransport("eth0");
        using var host = new NetlinkHost("eth0", transport.InterfaceIndex);
        var client = new DhcpClient(transport, host, transport.Mac, TimeProvider.System);
        var bound = new TaskCompletionSource<DhcpLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Bound += l => bound.TrySetResult(l);
        using var stop = new CancellationTokenSource();
        var running = client.RunAsync(stop.Token);
        var lease = await bound.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.CancellationToken);
        Assert.AreEqual(Leased, lease.Address);
        Assert.AreEqual(FakeDhcpServer.Number, lease.Number);
        Assert.AreEqual(FakeDhcpServer.Domain, lease.Domain);
        Assert.Contains(Leased, Addresses());
        // 経路は koukan の表に、サブネットと 121 の 198.51.100.0/24 と、届かない既定経路の 3 つ
        Assert.HasCount(3, host.OwnedRoutes());
        await stop.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => running);
        Assert.DoesNotContain(Leased, Addresses());
        Assert.IsEmpty(host.OwnedRoutes());
    }

    static IPAddress[] Addresses() =>
        [.. NetworkInterface.GetAllNetworkInterfaces().Single(n => n.Name == "eth0").GetIPProperties().UnicastAddresses
            .Select(a => a.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork)];
}
