using System.Globalization;

namespace Koukan.Sip;

/// <summary>登録し直す間合い (テストでは縮める)</summary>
/// <param name="RetryBase">失敗した最初の待ち時間。続けて失敗するたびに倍にする</param>
/// <param name="RetryMax">待ち時間の上限</param>
internal sealed record SipRegistrationTimers(TimeSpan RetryBase, TimeSpan RetryMax)
{
    public static readonly SipRegistrationTimers Default = new(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10));
}

/// <summary>
/// 登録先 (HGW) へ内線として登録する (UAC の REGISTER。RFC 3261 の 10.2)。401・407 にダイジェストで答え、期限の半分で登録し直す。
/// 失敗したら Retry-After か、決めた待ち時間 (30 秒から倍にして 10 分まで) の後に登録し直す (端末設備等規則 32 条の 4)。
/// <see cref="RunAsync"/> を止めると登録を消す (Expires: 0)
/// </summary>
public sealed class SipRegistration
{
    /// <summary>求める期限 (秒)</summary>
    internal const int RequestedExpires = 3600;

    readonly SipUserAgent ua;
    readonly SipAccount account;
    readonly SipRegistrationTimers timers;
    readonly string callId = SipBuild.NewCallId();
    readonly string tag = SipBuild.NewTag();
    uint cseq;

    internal SipRegistration(SipUserAgent ua, SipAccount account, SipRegistrationTimers timers)
    {
        this.ua = ua;
        this.account = account;
        this.timers = timers;
    }

    /// <summary>登録できた (true) か、できなかった (false と理由)。ログに使う</summary>
    public event Action<bool, string>? Changed;

    /// <summary>登録できているか</summary>
    public bool Registered { get; private set; }

    /// <summary>止めるまで登録し続ける</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var failures = 0;
        try
        {
            while (true)
            {
                var (expires, retryAfter, reason) = await RegisterAsync(RequestedExpires, ct);
                TimeSpan wait;
                if (expires is { } granted)
                {
                    failures = 0;
                    Set(true, $"期限 {granted} 秒");
                    wait = TimeSpan.FromSeconds(Math.Max(granted / 2, 1));
                }
                else
                {
                    failures++;
                    Set(false, reason);
                    wait = retryAfter ?? Backoff(failures);
                }
                await Task.Delay(wait, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        if (Registered)
        {
            // 消す応答は長く待たない (止める途中なので)
            using var cts = new CancellationTokenSource(ua.Layer.Timers.T2);
            try
            {
                await RegisterAsync(0, cts.Token);
            }
            catch (OperationCanceledException)
            {
            }
            Registered = false;
        }
    }

    TimeSpan Backoff(int failures)
    {
        var wait = timers.RetryBase * Math.Pow(2, Math.Min(failures - 1, 16));
        return wait > timers.RetryMax ? timers.RetryMax : wait;
    }

    void Set(bool registered, string reason)
    {
        var changed = registered != Registered;
        Registered = registered;
        // 続けて登録できている間は知らせない (登録し直すたびにログを出さない)
        if (changed || !registered) Changed?.Invoke(registered, reason);
    }

    /// <summary>1 回登録する (問いに答えて送り直すのも含む)。できたら認められた期限、できなければ Retry-After と理由</summary>
    async Task<(int? Expires, TimeSpan? RetryAfter, string Reason)> RegisterAsync(int expires, CancellationToken ct)
    {
        (string Name, string Value)? auth = null;
        for (var attempt = 0; ; attempt++)
        {
            var request = Request(expires, auth);
            var response = await SendAsync(request, ct);
            if (response is null) return (null, null, "応答がありません");
            var code = response.StatusCode;
            if (code is >= 200 and < 300) return (Granted(response, request) ?? expires, null, "");
            // 問いには 1 回だけ答える (同じ問いがまた来たらパスワードが違う)
            if (code is 401 or 407 && attempt == 0 && SipDigestClient.Authorize(response, "REGISTER", request.RequestUri!, account) is { } a)
            {
                auth = a;
                continue;
            }
            if (code == 423 && attempt == 0 && int.TryParse(response.Headers.Get("Min-Expires"), NumberStyles.None, CultureInfo.InvariantCulture, out var min) && min > expires)
            {
                expires = min;
                continue;
            }
            var retryAfter = int.TryParse(response.Headers.Get("Retry-After")?.Split(';')[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var s)
                ? TimeSpan.FromSeconds(s) : (TimeSpan?)null;
            return (null, retryAfter, $"{code} {response.ReasonPhrase}");
        }
    }

    SipMessage Request(int expires, (string Name, string Value)? auth)
    {
        var transport = ua.Layer.Transport(SipTransportKind.Udp);
        var aor = $"<sip:{account.User}@{account.Host}>";
        var m = new SipMessage { Method = "REGISTER", RequestUri = $"sip:{account.Host}" };
        m.Headers.Add("Via", SipUserAgent.Via(transport));
        m.Headers.Add("Max-Forwards", "70");
        m.Headers.Add("From", $"{aor};tag={tag}");
        m.Headers.Add("To", aor);
        m.Headers.Add("Call-ID", callId);
        m.Headers.Add("CSeq", $"{Interlocked.Increment(ref cseq)} REGISTER");
        m.Headers.Add("Contact", $"<{SipUserAgent.ContactUri(transport, account.User)}>");
        m.Headers.Add("Expires", expires.ToString(CultureInfo.InvariantCulture));
        if (auth is { } a) m.Headers.Add(a.Name, a.Value);
        return m;
    }

    /// <summary>200 で認められた期限。こちらの Contact の expires、無ければ Expires</summary>
    static int? Granted(SipMessage ok, SipMessage request)
    {
        var mine = SipSyntax.ParseNameAddr(request.Headers.Get("Contact")!)!.Uri;
        foreach (var contact in ok.Headers.GetAll("Contact").SelectMany(SipSyntax.SplitList))
            if (SipSyntax.ParseNameAddr(contact) is { } c && c.Uri == mine && c.Params.Get("expires") is { } e && int.TryParse(e, NumberStyles.None, CultureInfo.InvariantCulture, out var v))
                return v;
        return int.TryParse(ok.Headers.Get("Expires"), NumberStyles.None, CultureInfo.InvariantCulture, out var h) ? h : null;
    }

    /// <summary>送って最終の応答を待つ。時間切れ・送れなければ null</summary>
    async Task<SipMessage?> SendAsync(SipMessage request, CancellationToken ct)
    {
        var done = new TaskCompletionSource<SipMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tx = ua.Layer.Send(request, account.Peer, r =>
        {
            if (r.Message.StatusCode >= 200) done.TrySetResult(r.Message);
        }, () => done.TrySetResult(null));
        try
        {
            return await done.Task.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            tx.Abandon();
            throw;
        }
    }
}
