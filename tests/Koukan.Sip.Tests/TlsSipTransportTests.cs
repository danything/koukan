using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Koukan.Sip.Tests;

[TestClass]
public sealed class TlsSipTransportTests
{
    public TestContext TestContext { get; set; } = null!;

    static TestCerts Certs => TestCerts.Shared;

    /// <summary>受けるのは内線の証明書 (外した端末は <see cref="TestCredentials.Removed"/>)</summary>
    static TlsSipTransport Listen(TestCredentials? credentials = null)
    {
        credentials ??= new TestCredentials();
        return new(new IPEndPoint(IPAddress.Loopback, 0), "koukan.test", () => ServerContext, [Certs.Ca], c => credentials.ExtensionOf(c) is not null);
    }

    static readonly SslStreamCertificateContext ServerContext = SslStreamCertificateContext.Create(Certs.Server, null);

    /// <summary>内線のふりをしてつなぐ (サーバーの証明書はテストの CA で確かめる)</summary>
    static async Task<SslStream> ConnectAsync(TlsSipTransport transport, X509Certificate2? clientCert, CancellationToken ct)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(transport.LocalEndPoint, ct);
        var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "koukan.test",
            ClientCertificates = clientCert is null ? null : [clientCert],
            LocalCertificateSelectionCallback = (_, _, _, _, _) => clientCert!,
            CertificateChainPolicy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, CustomTrustStore = { Certs.Ca }, RevocationMode = X509RevocationMode.NoCheck },
        }, ct);
        return ssl;
    }

    const string Options = "OPTIONS sip:koukan.test SIP/2.0\r\nVia: SIP/2.0/TLS 10.0.0.2:50000;branch=z9hG4bKt1\r\nFrom: <sip:201@koukan.test>;tag=1\r\nTo: <sip:koukan.test>\r\nCall-ID: t1\r\nCSeq: 1 OPTIONS\r\nContent-Length: 0\r\n\r\n";

    /// <summary>つながりが切られたか (読むと 0 か例外)</summary>
    static async Task<bool> ClosedAsync(SslStream ssl, CancellationToken ct)
    {
        try
        {
            await ssl.WriteAsync(Encoding.ASCII.GetBytes(Options), ct);
            return await ssl.ReadAsync(new byte[16], ct) == 0;
        }
        catch (Exception e) when (e is IOException or System.Security.Authentication.AuthenticationException)
        {
            return true;
        }
    }

    [TestMethod]
    public async Task 証明書のある内線から読み同じつながりへ返す()
    {
        await using var transport = Listen();
        var closed = new TaskCompletionSource<string>();
        transport.ConnectionClosed += id => closed.TrySetResult(id);
        using var cts = new CancellationTokenSource(10_000);
        var ssl = await ConnectAsync(transport, Certs.Phone201, cts.Token);
        // キープアライブの後に 2 つ続けて
        await ssl.WriteAsync(Encoding.ASCII.GetBytes("\r\n\r\n" + Options + Options.Replace("CSeq: 1", "CSeq: 2")), cts.Token);
        var pong = new byte[2];
        await ssl.ReadExactlyAsync(pong, cts.Token);
        Assert.AreEqual("\r\n", Encoding.ASCII.GetString(pong));
        var first = await transport.Received.ReadAsync(cts.Token);
        var second = await transport.Received.ReadAsync(cts.Token);
        Assert.AreEqual((2u, "OPTIONS"), SipBuild.CSeq(second.Message));
        Assert.AreEqual(Certs.Phone201.Thumbprint, first.From.ClientCertificate!.Thumbprint);
        Assert.IsNotNull(first.From.ConnectionId);
        await transport.SendAsync(SipBuild.Response(first.Message, 200), first.From, cts.Token);
        var reply = new byte[16];
        await ssl.ReadExactlyAsync(reply, cts.Token);
        Assert.AreEqual("SIP/2.0 200 OK\r\n", Encoding.ASCII.GetString(reply));
        await ssl.DisposeAsync();
        Assert.AreEqual(first.From.ConnectionId, await closed.Task.WaitAsync(cts.Token));
        await Assert.ThrowsExactlyAsync<IOException>(async () => await transport.SendAsync(SipBuild.Response(first.Message, 200), first.From, cts.Token));
    }

    [TestMethod]
    public async Task 一枚の証明書のつながりが多すぎると古いものを切る()
    {
        await using var transport = Listen();
        var closed = new TaskCompletionSource<string>();
        transport.ConnectionClosed += id => closed.TrySetResult(id);
        using var cts = new CancellationTokenSource(10_000);
        var streams = new List<SslStream>();
        string? firstId = null;
        for (var i = 0; i < 9; i++)
        {
            var ssl = await ConnectAsync(transport, Certs.Phone201, cts.Token);
            streams.Add(ssl);
            await ssl.WriteAsync(Encoding.ASCII.GetBytes(Options), cts.Token);
            firstId ??= (await transport.Received.ReadAsync(cts.Token)).From.ConnectionId;
            if (i > 0) await transport.Received.ReadAsync(cts.Token);
        }
        Assert.AreEqual(firstId, await closed.Task.WaitAsync(cts.Token));
        Assert.IsTrue(await ClosedAsync(streams[0], cts.Token));
        foreach (var s in streams) await s.DisposeAsync();
    }

    /// <summary>つないで、切られるか (握手で落ちるか、SIP を送っても答えずに切る)</summary>
    static async Task<bool> RejectedAsync(TlsSipTransport transport, X509Certificate2? cert, CancellationToken ct)
    {
        SslStream ssl;
        try
        {
            // TLS 1.3 では内線の側の握手は通り、その後にサーバーが切る
            ssl = await ConnectAsync(transport, cert, ct);
        }
        catch (Exception e) when (e is IOException or SocketException or System.Security.Authentication.AuthenticationException)
        {
            return true;
        }
        await using (ssl) return await ClosedAsync(ssl, ct);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "証明書なし")]
    [DataRow(true, DisplayName = "ほかの CA の証明書")]
    public async Task 証明書が合わなければSIPを読まずに切る(bool stranger)
    {
        await using var transport = Listen();
        using var cts = new CancellationTokenSource(10_000);
        for (var i = 0; i < 2; i++)
            Assert.IsTrue(await RejectedAsync(transport, stranger ? Certs.Stranger : null, cts.Token));
        Assert.IsFalse(transport.Received.TryRead(out _));
        // 同じ住所の正しい内線は通る
        await using var ssl = await ConnectAsync(transport, Certs.Phone201, cts.Token);
        await ssl.WriteAsync(Encoding.ASCII.GetBytes(Options), cts.Token);
        Assert.AreEqual("OPTIONS", (await transport.Received.ReadAsync(cts.Token)).Message.Method);
    }

    [TestMethod]
    public async Task 外した端末の証明書は握手で切る()
    {
        var credentials = new TestCredentials();
        credentials.Removed.Add(Certs.Phone201.Thumbprint);
        await using var transport = Listen(credentials);
        using var cts = new CancellationTokenSource(10_000);
        // 自前の CA が出したが、どの内線のものでもない
        Assert.IsTrue(await RejectedAsync(transport, Certs.Phone201, cts.Token));
        Assert.IsFalse(transport.Received.TryRead(out _));
        await using var ssl = await ConnectAsync(transport, Certs.Phone202, cts.Token);
        await ssl.WriteAsync(Encoding.ASCII.GetBytes(Options), cts.Token);
        Assert.AreEqual("OPTIONS", (await transport.Received.ReadAsync(cts.Token)).Message.Method);
    }
}
