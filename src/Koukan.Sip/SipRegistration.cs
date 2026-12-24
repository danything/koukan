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
/// 失敗したら、Retry-After があればそれ (短くても 30 秒)、無ければ 30 秒から倍にして 10 分までの後に登録し直す (端末設備等規則 32 条の 4)。
/// <see cref="RunAsync"/> を止めると、一度でも登録できていれば消す (Expires: 0。最初の 200 の前に止めたら消さない)
/// </summary>
public sealed class SipRegistration
{
    /// <summary>求める期限 (秒)。HGW が再起動して登録を忘れても、半分 (2 分半) で登録し直して着信を受けられるように短くする</summary>
    internal const int RequestedExpires = 300;

    readonly SipUserAgent ua;
    readonly SipAccount account;
    readonly SipRegistrationTimers timers;
    readonly string callId = SipBuild.NewCallId();
    readonly string tag = SipBuild.NewTag();
    uint cseq;

    /// <summary>求める期限。423 の Min-Expires で延ばす (RFC 3261 の 10.2.8)</summary>
    int requested = RequestedExpires;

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

    /// <summary>最後の 200 の Service-Route (RFC 3608)。発信の INVITE の Route にする。無ければ空</summary>
    public IReadOnlyList<string> ServiceRoute { get; private set; } = [];

    /// <summary>最後の 200 の P-Associated-URI (RFC 3455) に登録した番号があるか。ヘッダーが無ければ true</summary>
    public bool OwnsNumber { get; private set; } = true;

    bool everRegistered;

    /// <summary>止めるまで登録し続ける。止めると (一度でも登録できていれば) 登録を消すので、UA を閉じる前にこれの終わりを待つ</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var failures = 0;
        try
        {
            while (true)
            {
                var (expires, retryAfter, reason) = await RegisterAsync(requested, ct);
                TimeSpan wait;
                // 期限 0 の 200 は登録できていない (すぐ送り直さない)
                if (expires is { } granted && granted > 0)
                {
                    failures = 0;
                    Set(true, $"期限 {granted} 秒");
                    // ひかり電話の網は期限を指すので、次からそれを求める (UNI 別表 1 の付表 ii-2 の 5、ii-5 の 3)
                    if (account.Domain is not null) requested = Math.Min(granted, 86_400);
                    // 登録先は求めた期限を延ばせない (RFC 3261 の 10.3)
                    var half = TimeSpan.FromSeconds(Math.Min(granted, requested) / 2.0);
                    // 短い期限でも決めた待ち時間より詰めない。ただし期限が切れる前 (8 割) には送る
                    var floor = TimeSpan.FromSeconds(granted * 0.8) < timers.RetryBase ? TimeSpan.FromSeconds(granted * 0.8) : timers.RetryBase;
                    wait = half > floor ? half : floor;
                }
                else
                {
                    failures++;
                    Set(false, reason);
                    // Retry-After (1 日まで) があれば、その時間を待つ (32 条の 4 の 1、[資料] 4.1.1 の (3))。0 や 1 で送り続けないよう RetryBase より詰めない
                    wait = retryAfter is not { } r ? Backoff(failures) : r > timers.RetryBase ? r : timers.RetryBase;
                }
                await Task.Delay(wait, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        // 一度でも登録できたら消しに行く (登録し直しに失敗していても、HGW には前の登録が残っている)
        if (everRegistered)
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
            ServiceRoute = [];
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
        everRegistered |= registered;
        // 登録できていない間の Route で発信しない
        if (!registered) ServiceRoute = [];
        // 続けて登録できている間は知らせない (登録し直すたびにログを出さない)
        if (!changed && registered) return;
        try
        {
            Changed?.Invoke(registered, reason);
        }
        catch (Exception)
        {
            // 知らせる側の失敗で登録を止めない
        }
    }

    /// <summary>1 回登録する (問いに答えて送り直すのも含む)。できたら認められた期限、できなければ Retry-After と理由</summary>
    async Task<(int? Expires, TimeSpan? RetryAfter, string Reason)> RegisterAsync(int expires, CancellationToken ct)
    {
        (string Name, string Value)? auth = null;
        var lengthened = false;
        while (true)
        {
            var request = Request(expires, auth);
            var response = await SendAsync(request, ct);
            if (response is null) return (null, null, "応答がありません");
            var code = response.StatusCode;
            if (code is >= 200 and < 300)
            {
                if (expires > 0)
                {
                    ServiceRoute = [.. response.Headers.GetAll("Service-Route").SelectMany(SipSyntax.SplitList)];
                    OwnsNumber = Owns(response);
                }
                return (Granted(response, request) ?? expires, null, "200 で期限が 0");
            }
            // 期限が短すぎる (423) なら、Min-Expires で 1 回だけ送り直し、次からもそれを求める
            if (code == 423 && !lengthened && expires > 0
                && int.TryParse(response.Headers.Get("Min-Expires"), NumberStyles.None, CultureInfo.InvariantCulture, out var min) && min > expires && min <= 86_400)
            {
                lengthened = true;
                expires = requested = min;
                auth = null;
                continue;
            }
            // 問いには 1 回だけ答える (答えてもまた来たらパスワードが違う)
            if (code is 401 or 407 && auth is null && SipDigestClient.Authorize(response, "REGISTER", request.RequestUri!, account) is { } a)
            {
                auth = a;
                continue;
            }
            // 頭の数字だけ読む (後ろに ;duration や (コメント) が付く)
            var retryAfter = int.TryParse(new string([.. (response.Headers.Get("Retry-After") ?? "").TrimStart().TakeWhile(char.IsAsciiDigit)]), NumberStyles.None, CultureInfo.InvariantCulture, out var s)
                ? TimeSpan.FromSeconds(Math.Min(s, 86_400)) : (TimeSpan?)null;
            return (null, retryAfter, $"{code} {response.ReasonPhrase}");
        }
    }

    SipMessage Request(int expires, (string Name, string Value)? auth)
    {
        var transport = ua.Layer.Transport(SipTransportKind.Udp);
        var aor = $"<sip:{account.User}@{account.Host}>";
        var m = new SipMessage { Method = "REGISTER", RequestUri = $"sip:{account.Host}" };
        m.Headers.Add("Via", ua.Via(transport));
        m.Headers.Add("Max-Forwards", "70");
        m.Headers.Add("From", $"{aor};tag={tag}");
        m.Headers.Add("To", aor);
        m.Headers.Add("Call-ID", callId);
        m.Headers.Add("CSeq", $"{Interlocked.Increment(ref cseq)} REGISTER");
        m.Headers.Add("Contact", $"<{SipUserAgent.ContactUri(transport, account.User)}>");
        m.Headers.Add("Expires", expires.ToString(CultureInfo.InvariantCulture));
        // ひかり電話の網へは Supported の path と Allow を書く (UNI 別表 1 の付表 ii-5 の 6・7)
        if (account.Domain is not null)
        {
            m.Headers.Add("Supported", "path");
            m.Headers.Add("Allow", ua.Allows);
        }
        if (auth is { } a) m.Headers.Add(a.Name, a.Value);
        return m;
    }

    /// <summary>P-Associated-URI が無いか、その sip: のユーザーか tel: の番号 (+81 は 0 に直す) に登録した番号がある</summary>
    bool Owns(SipMessage ok)
    {
        var uris = ok.Headers.GetAll("P-Associated-URI").SelectMany(SipSyntax.SplitList).Select(SipSyntax.ParseNameAddr).OfType<SipNameAddr>().ToList();
        return uris.Count == 0 || uris.Any(a => National(SipSyntax.NumberOf(a)) == account.User);
    }

    /// <summary>+81 で始まる番号を 0 で始まる形にする</summary>
    static string? National(string? number) => number?.StartsWith("+81", StringComparison.Ordinal) == true ? "0" + number[3..] : number;

    /// <summary>200 で認められた期限。こちらの Contact (ユーザー・住所・ポートで見る。1 つだけならそれ) の expires、無ければ Expires</summary>
    static int? Granted(SipMessage ok, SipMessage request)
    {
        var mine = SipSyntax.ParseUri(SipSyntax.ParseNameAddr(request.Headers.Get("Contact")!)!.Uri)!;
        var contacts = ok.Headers.GetAll("Contact").SelectMany(SipSyntax.SplitList).Select(SipSyntax.ParseNameAddr).OfType<SipNameAddr>().ToList();
        foreach (var c in contacts)
            if ((contacts.Count == 1 || (SipSyntax.ParseUri(c.Uri) is { } u && u.User == mine.User && string.Equals(u.Host, mine.Host, StringComparison.OrdinalIgnoreCase) && u.Port == mine.Port))
                && int.TryParse(c.Params.Get("expires"), NumberStyles.None, CultureInfo.InvariantCulture, out var v))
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
