using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Koukan.Sip.Tests;

[TestClass]
public sealed class UdpSipTransportTests
{
    [TestMethod]
    public async Task 届いたものを読み届いた住所へ返す()
    {
        await using var transport = new UdpSipTransport(new IPEndPoint(IPAddress.Loopback, 0));
        using var phone = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var cts = new CancellationTokenSource(5000);
        // 読めないものは捨て、次のものを読む
        await phone.SendAsync("garbage\r\n\r\n"u8.ToArray(), transport.LocalEndPoint, cts.Token);
        var options = """
            OPTIONS sip:koukan@127.0.0.1 SIP/2.0
            Via: SIP/2.0/UDP 127.0.0.1;branch=z9hG4bKu1
            From: <sip:a@b>;tag=1
            To: <sip:koukan@127.0.0.1>
            Call-ID: u1
            CSeq: 1 OPTIONS
            Content-Length: 0


            """.ReplaceLineEndings("\r\n");
        await phone.SendAsync(Encoding.UTF8.GetBytes(options), transport.LocalEndPoint, cts.Token);
        var r = await transport.Received.ReadAsync(cts.Token);
        Assert.AreEqual("OPTIONS", r.Message.Method);
        Assert.AreEqual(phone.Client.LocalEndPoint, r.From.EndPoint);
        await transport.SendAsync(SipBuild.Response(r.Message, 200), r.From, cts.Token);
        var reply = await phone.ReceiveAsync(cts.Token);
        Assert.StartsWith("SIP/2.0 200 OK\r\n", Encoding.UTF8.GetString(reply.Buffer));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task 送り主を決めたらほかからのものは捨てる()
    {
        await using var transport = new UdpSipTransport(new IPEndPoint(IPAddress.Loopback, 0), IPAddress.Parse("127.0.0.2"));
        using var stranger = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var hgw = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));
        using var cts = new CancellationTokenSource(5000);
        static byte[] Options(string id) => Encoding.UTF8.GetBytes(
            $"OPTIONS sip:koukan@127.0.0.1 SIP/2.0\r\nVia: SIP/2.0/UDP 127.0.0.1;branch=z9hG4bK{id}\r\nFrom: <sip:a@b>;tag=1\r\nTo: <sip:koukan@127.0.0.1>\r\nCall-ID: {id}\r\nCSeq: 1 OPTIONS\r\nContent-Length: 0\r\n\r\n");
        await stranger.SendAsync(Options("s1"), transport.LocalEndPoint, cts.Token);
        await hgw.SendAsync(Options("h1"), transport.LocalEndPoint, cts.Token);
        var r = await transport.Received.ReadAsync(cts.Token);
        Assert.AreEqual("h1", r.Message.Headers.Get("Call-ID"));
    }
}
