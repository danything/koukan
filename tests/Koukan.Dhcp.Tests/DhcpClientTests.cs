using System.Net;

namespace Koukan.Dhcp.Tests;

[TestClass]
public sealed class DhcpClientTests
{
    static readonly byte[] Mac = [0x02, 0x00, 0x5e, 0x00, 0x53, 0x01];
    static readonly IPAddress Address = IPAddress.Parse("192.0.2.2");
    static readonly IPAddress Server = IPAddress.Parse("192.0.2.1");

    public TestContext TestContext { get; set; } = null!;

    sealed class Rig : IAsyncDisposable
    {
        public FakeDhcpServer Server { get; } = new(Address, 30, DhcpClientTests.Server);
        public FakeHost Host { get; } = new();
        public DhcpClient Client { get; }
        public List<DhcpLease> Bound { get; } = [];
        public List<string> Lost { get; } = [];
        readonly CancellationTokenSource stop = new();
        public Task Running { get; private set; } = Task.CompletedTask;

        public Rig()
        {
            Client = new DhcpClient(new FakeNet(Server), Host, Mac, new ScaledTime(1000));
            Client.Bound += l => { lock (Bound) Bound.Add(l); };
            Client.Lost += r => { lock (Lost) Lost.Add(r); };
        }

        public Rig Start()
        {
            Running = Client.RunAsync(stop.Token);
            return this;
        }

        public async Task StopAsync()
        {
            await stop.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => Running);
        }

        public async ValueTask DisposeAsync()
        {
            if (!stop.IsCancellationRequested) await stop.CancelAsync();
            try
            {
                await Running;
            }
            catch (OperationCanceledException)
            {
            }
            stop.Dispose();
        }
    }

    static async Task UntilAsync(Func<bool> done, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        while (!done()) await Task.Delay(5, limit.Token);
    }

    List<DhcpMessage> Sent(Rig rig, DhcpMessageType type, bool? unicast = null)
    {
        lock (rig.Server.Received) return [.. rig.Server.Received.Where(r => r.Message.Type == type && (unicast is null || r.Unicast == unicast)).Select(r => r.Message)];
    }

    [TestMethod]
    public async Task 網が求めるオプションを付けて住所を受ける()
    {
        await using var rig = new Rig().Start();
        await UntilAsync(() => rig.Bound.Count > 0, TestContext.CancellationToken);
        var lease = rig.Bound[0];
        Assert.AreEqual(Address, lease.Address);
        Assert.AreEqual(30, lease.PrefixLength);
        Assert.AreEqual(IPAddress.Parse("192.0.2.9"), lease.SipServers.Single());
        Assert.AreEqual(FakeDhcpServer.Number, lease.Number);
        Assert.AreEqual(FakeDhcpServer.Domain, lease.Domain);
        Assert.AreEqual(new DhcpRoute(IPAddress.Parse("198.51.100.0"), 24, IPAddress.Parse("192.0.2.1")), lease.Routes.Single());
        Assert.AreEqual(1, rig.Host.Flushed);
        Assert.AreEqual(lease, rig.Host.Applied[0]);

        foreach (var m in Sent(rig, DhcpMessageType.Discover).Concat(Sent(rig, DhcpMessageType.Request)).Take(2))
        {
            Assert.AreSequenceEqual(new byte[] { 1, 3, 120, 121, 125 }, m.Get(DhcpOption.ParameterRequestList));
            Assert.AreSequenceEqual(new byte[] { 0x04, 0xb0 }, m.Get(DhcpOption.MaxMessageSize));
            Assert.AreSequenceEqual((byte[])[1, .. Mac], m.Get(DhcpOption.ClientId));
            Assert.AreSequenceEqual(FakeDhcpServer.ExpectedVendorClass(Mac), m.Get(DhcpOption.VendorClass));
            Assert.IsTrue(m.Broadcast);
            Assert.AreSequenceEqual(Mac, m.HardwareAddress);
        }
        var request = Sent(rig, DhcpMessageType.Request)[0];
        Assert.AreSequenceEqual(Address.GetAddressBytes(), request.Get(DhcpOption.RequestedAddress));
        Assert.AreSequenceEqual(Server.GetAddressBytes(), request.Get(DhcpOption.ServerId));
        Assert.AreEqual(IPAddress.Any, request.ClientAddress);
    }

    [TestMethod]
    public async Task T1でサーバへ延ばし_変わったときだけ知らせる()
    {
        await using var rig = new Rig().Start();
        await UntilAsync(() => rig.Host.Applied.Count >= 3, TestContext.CancellationToken);
        var renew = Sent(rig, DhcpMessageType.Request, unicast: true)[0];
        Assert.AreEqual(Address, renew.ClientAddress);
        Assert.IsNull(renew.Get(DhcpOption.RequestedAddress));
        Assert.IsNull(renew.Get(DhcpOption.ServerId));
        Assert.IsFalse(renew.Broadcast);
        // 中身が同じなら知らせない
        Assert.HasCount(1, rig.Bound);
        Assert.IsEmpty(rig.Lost);
    }

    [TestMethod]
    public async Task サーバが答えなければT2からブロードキャストで延ばす()
    {
        await using var rig = new Rig().Start();
        await UntilAsync(() => rig.Bound.Count > 0, TestContext.CancellationToken);
        rig.Server.IgnoreUnicast = true;
        await UntilAsync(() => Sent(rig, DhcpMessageType.Request, unicast: false).Any(m => m.ClientAddress.Equals(Address)), TestContext.CancellationToken);
        await UntilAsync(() => rig.Host.Applied.Count >= 2, TestContext.CancellationToken);
        Assert.IsEmpty(rig.Lost);
    }

    [TestMethod]
    public async Task サーバへ送れなくても落ちずにブロードキャストで延ばす()
    {
        await using var rig = new Rig().Start();
        await UntilAsync(() => rig.Bound.Count > 0, TestContext.CancellationToken);
        rig.Server.Unreachable = true;
        await UntilAsync(() => rig.Host.Applied.Count >= 2, TestContext.CancellationToken);
        Assert.IsFalse(rig.Running.IsCompleted);
        Assert.IsEmpty(rig.Lost);
    }

    [TestMethod]
    public async Task 期限が切れたら外して初めから()
    {
        await using var rig = new Rig().Start();
        await UntilAsync(() => rig.Bound.Count > 0, TestContext.CancellationToken);
        rig.Server.Silent = true;
        await UntilAsync(() => rig.Lost.Count > 0, TestContext.CancellationToken);
        Assert.AreEqual("期限が切れました", rig.Lost[0]);
        Assert.AreEqual(Address, rig.Host.Removed.Single().Address);
        Assert.IsNull(rig.Client.Lease);
        // 初めから (DISCOVER) やり直し、答えればまた付ける
        var discovers = Sent(rig, DhcpMessageType.Discover).Count;
        await UntilAsync(() => Sent(rig, DhcpMessageType.Discover).Count > discovers, TestContext.CancellationToken);
        rig.Server.Silent = false;
        await UntilAsync(() => rig.Bound.Count > 1, TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task NAKで外す()
    {
        await using var rig = new Rig().Start();
        await UntilAsync(() => rig.Bound.Count > 0, TestContext.CancellationToken);
        rig.Server.NakRenew = true;
        await UntilAsync(() => rig.Lost.Count > 0, TestContext.CancellationToken);
        Assert.AreEqual("延ばす REQUEST に NAK が来ました", rig.Lost[0]);
        Assert.HasCount(1, rig.Host.Removed);
    }

    [TestMethod]
    public async Task 止めたらRELEASEを送って外す()
    {
        var rig = new Rig();
        rig.Server.LeaseSeconds = 3600;
        await using (rig.Start())
        {
            await UntilAsync(() => rig.Bound.Count > 0, TestContext.CancellationToken);
            await rig.StopAsync();
            var release = Sent(rig, DhcpMessageType.Release, unicast: true).Single();
            Assert.AreEqual(Address, release.ClientAddress);
            Assert.AreSequenceEqual(Server.GetAddressBytes(), release.Get(DhcpOption.ServerId));
            Assert.HasCount(1, rig.Host.Removed);
        }
    }

    [TestMethod]
    public void option124が合わなければ番号もSIPサーバも来ない()
    {
        // 124 が合わなければ網は 120・121・125 を返さない (偽のサーバの作り)。そのときは番号もドメインも無い
        var ack = new FakeDhcpServer(Address, 30, Server).Handle(new DhcpMessage
        {
            TransactionId = 1,
            HardwareAddress = Mac,
            Options = [(DhcpOption.MessageType, [(byte)DhcpMessageType.Request]), (DhcpOption.RequestedAddress, Address.GetAddressBytes())],
        }, unicast: false)!;
        var lease = DhcpLease.From(ack)!;
        Assert.IsNull(lease.Number);
        Assert.IsEmpty(lease.SipServers);
    }
}
