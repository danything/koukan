using System.Runtime.InteropServices;
using Koukan.Dhcp;

namespace Koukan.Phones;

/// <summary>
/// <c>Koukan dhcp</c>: ONU の側の NIC (<c>NGN_INTERFACE</c>) で網から DHCP で住所を受けて付け、値を <c>NGN_LEASE_FILE</c> に書く (段階 5)。
/// 住所を付けるのに root と NET_ADMIN・NET_RAW が要るので、koukan とは別のコンテナ (同じイメージ) で動かす。止めると RELEASE を送って外す
/// </summary>
public static class LineDhcp
{
    public const string Command = "dhcp";

    public static int Run()
    {
        using var logs = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true));
        var log = logs.CreateLogger("Koukan.LineDhcp");
        if (Environment.GetEnvironmentVariable("NGN_INTERFACE") is not { Length: > 0 } name)
        {
            log.LogError("NGN_INTERFACE (ONU の側の NIC のカーネルの名前) がありません");
            return 2;
        }
        if (Environment.GetEnvironmentVariable("NGN_LEASE_FILE") is not { Length: > 0 } path)
        {
            log.LogError("NGN_LEASE_FILE (koukan に値を渡すファイル) がありません");
            return 2;
        }
        // 前に落ちたときの古い値を koukan に読ませない (住所はこの後で消す)
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Delete(path);
        using var stop = new CancellationTokenSource();
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Cancel(); });
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.Cancel(); });
        try
        {
            using var transport = new LinuxDhcpTransport(name);
            using var host = new NetlinkHost(name, transport.InterfaceIndex);
            var client = new DhcpClient(transport, host, transport.Mac, TimeProvider.System);
            client.Log += m => log.LogInformation("{Message}", m);
            client.Bound += lease =>
            {
                // 番号は家のものなのでログに出さない
                log.LogInformation("網の住所を付けました: {Address}/{Prefix}、SIP サーバ {Sip}、ドメイン {Domain}、番号 {Number}、期限 {Lease}",
                    lease.Address, lease.PrefixLength, string.Join(",", lease.SipServers), LogText.Safe(lease.Domain ?? "なし"), lease.Number is null ? "なし" : "あり", lease.LeaseTime);
                LineLease.Write(path, Values(lease));
            };
            client.Lost += reason =>
            {
                log.LogWarning("網の住所を外しました: {Reason}", reason);
                File.Delete(path);
            };
            client.RunAsync(stop.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            File.Delete(path);
            log.LogInformation("止めました (RELEASE を送り、住所を外した)");
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or UnauthorizedAccessException)
        {
            File.Delete(path);
            log.LogError(ex, "網の DHCP に失敗しました");
            return 1;
        }
        return 0;
    }

    /// <summary>koukan に渡す値。SIP サーバは IPv4 の最初のもの (網はドメイン名で渡さない)</summary>
    internal static string Values(DhcpLease lease) => LineLease.Format([
        ("NGN_ADDRESS", lease.Address.ToString()),
        ("NGN_PROXY", lease.SipServers.FirstOrDefault()?.ToString()),
        ("NGN_NUMBER", lease.Number),
        ("NGN_DOMAIN", lease.Domain),
    ]);
}
