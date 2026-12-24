using System.Globalization;

namespace Koukan.Sip;

/// <summary>
/// 内線の認証 (REGISTER と、内線からの INVITE など)。TLS で、自前の CA のクライアント証明書があり、
/// その証明書の内線とダイジェスト認証の username とパスワードが合うものだけ通す。ダイジェストの失敗は締め出しに数える
/// </summary>
internal sealed class SipAuthenticator(ISipCredentials credentials, SipBans bans, SipDigest digest, Func<string, bool> isEmergency)
{
    /// <summary>通れば内線の番号。通らなければ応答 (401・407・403) を返して null</summary>
    public async ValueTask<string?> AuthenticateAsync(SipServerTransaction tx, CancellationToken ct)
    {
        var request = tx.Request;
        var peer = tx.Peer;
        // TLS の握手で自前の CA の証明書を確かめてある。どの内線のものでもない (外した端末) なら断る
        if (peer is not { Transport: SipTransportKind.Tls, ClientCertificate: { } cert } || credentials.ExtensionOf(cert) is not { } extension)
        {
            await tx.RespondAsync(SipBuild.Response(request, 403), ct);
            return null;
        }
        // 緊急通報は内線の証明書だけで通す (パスワードを替えて締め出された端末からもかけられるように。端末設備等規則 32 条の 6)
        if (request.Method == "INVITE" && SipSyntax.ParseUri(request.RequestUri!)?.User is { } user && isEmergency(user)) return extension;
        if (bans.IsBanned(cert))
        {
            await tx.RespondAsync(SipBuild.Response(request, 403), ct);
            return null;
        }
        // REGISTER は 401 と Authorization、ほかは 407 と Proxy-Authorization (RFC 3261 の 22.3)
        var register = request.Method == "REGISTER";
        var result = digest.Verify(request.Headers.Get(register ? "Authorization" : "Proxy-Authorization"), request.Method!,
            user => user == extension ? credentials.Password(user) : null);
        switch (result)
        {
            case SipDigestResult.Ok:
                bans.Succeed(cert);
                return extension;
            case SipDigestResult.Failed:
                bans.Fail(cert);
                await tx.RespondAsync(SipBuild.Response(request, 403), ct);
                return null;
            default:
                var challenge = SipBuild.Response(request, register ? 401 : 407);
                challenge.Headers.Add(register ? "WWW-Authenticate" : "Proxy-Authenticate", digest.Challenge(result == SipDigestResult.Stale));
                await tx.RespondAsync(challenge, ct);
                return null;
        }
    }
}

/// <summary>内線の登録 (REGISTER を受ける側。RFC 3261 の 10 章)。登録は覚えるだけで、koukan を起動し直すと消える (内線がすぐ登録し直す)</summary>
public sealed class SipRegistrar : IRegistrar
{
    /// <summary>これより短い登録は 423 で断る</summary>
    internal const int MinExpires = 60;

    /// <summary>これより長い登録は縮める</summary>
    internal const int MaxExpires = 3600;

    /// <summary>1 つの内線の連絡先の数の上限 (端末と SIPIS と、入れ直した端末の古いもの)。超えたら古いものから消す</summary>
    const int MaxContacts = 8;

    readonly TimeProvider time;
    readonly ISipCredentials credentials;
    readonly SipAuthenticator authenticator;
    readonly Dictionary<string, List<SipContact>> bindings = [];

    /// <summary>切れたばかりのつながり (切れたのと行き違った REGISTER で登録しない)。新しいものだけ覚える</summary>
    readonly HashSet<string> closed = [];
    readonly Queue<string> closedOrder = new();
    readonly Lock gate = new();

    /// <param name="realm">ダイジェスト認証の realm (内線の設定に書くもの)</param>
    /// <param name="isEmergency">緊急通報の番号か (koukan の番号の表。締め出し中でも証明書だけで通す)</param>
    public SipRegistrar(ISipCredentials credentials, SipBans bans, string realm, Func<string, bool> isEmergency, TimeProvider? time = null)
    {
        this.time = time ?? TimeProvider.System;
        this.credentials = credentials;
        authenticator = new SipAuthenticator(credentials, bans, new SipDigest(realm, this.time), isEmergency);
    }

    internal SipAuthenticator Authenticator => authenticator;

    /// <summary>登録した (つなぎ直した内線の通話を新しいつながりへ移すのに使う)</summary>
    internal event Action<SipContact>? Registered;

    /// <summary>このつながりで最後に登録した端末 (<see cref="SipContact.CallId"/>)。登録が無ければ null</summary>
    internal string? DeviceOn(string? connectionId)
    {
        lock (gate) return bindings.Values.SelectMany(l => l).LastOrDefault(c => c.Peer.ConnectionId is { } id && id == connectionId)?.CallId;
    }

    public IReadOnlyList<SipContact> Lookup(string extension)
    {
        var now = time.GetUtcNow();
        lock (gate)
        {
            if (!bindings.TryGetValue(extension, out var list)) return [];
            // 外した端末 (証明書がもうその内線を指さない) へは、登録の期限の前でも送らない
            list.RemoveAll(c => c.Expires <= now || (c.Peer.ClientCertificate is { } cert && credentials.ExtensionOf(cert) != c.Extension));
            return [.. list];
        }
    }

    /// <summary>TLS のつながりが切れたら、そこから登録した連絡先を消す (そこへはもう送れない)</summary>
    public void ForgetConnection(string connectionId)
    {
        lock (gate)
        {
            foreach (var list in bindings.Values)
                list.RemoveAll(c => c.Peer.ConnectionId == connectionId);
            if (closed.Add(connectionId)) closedOrder.Enqueue(connectionId);
            if (closedOrder.Count > 256) closed.Remove(closedOrder.Dequeue());
        }
    }

    /// <summary>REGISTER に答える</summary>
    internal async ValueTask HandleAsync(SipServerTransaction tx, CancellationToken ct)
    {
        var request = tx.Request;
        var extension = await authenticator.AuthenticateAsync(tx, ct);
        if (extension is null) return;
        // 登録できるのは自分の内線だけ
        if (SipSyntax.ParseUri(SipSyntax.ParseNameAddr(request.Headers.Get("To")!)!.Uri)?.User != extension)
        {
            await tx.RespondAsync(SipBuild.Response(request, 403), ct);
            return;
        }
        var contacts = request.Headers.GetAll("Contact").SelectMany(SipSyntax.SplitList).Where(c => c.Length > 0).ToList();
        var headerExpires = ParseExpires(request.Headers.Get("Expires"));
        var now = time.GetUtcNow();
        // 読めない Expires (負の値など) は黙って既定にせず断る
        if (headerExpires is null && request.Headers.Get("Expires") is not null)
        {
            await tx.RespondAsync(SipBuild.Response(request, 400), ct);
            return;
        }
        if (contacts is ["*"])
        {
            if (headerExpires != 0)
            {
                await tx.RespondAsync(SipBuild.Response(request, 400), ct);
                return;
            }
            lock (gate) bindings.Remove(extension);
            await tx.RespondAsync(SipBuild.Response(request, 200), ct);
            return;
        }
        var changes = new List<(string Uri, int Expires)>();
        foreach (var c in contacts)
        {
            if (SipSyntax.ParseNameAddr(c) is not { } addr || addr.Uri == "*"
                || (addr.Params.Get("expires") is { } e && ParseExpires(e) is null))
            {
                await tx.RespondAsync(SipBuild.Response(request, 400), ct);
                return;
            }
            var expires = ParseExpires(addr.Params.Get("expires")) ?? headerExpires ?? MaxExpires;
            if (expires is > 0 and < MinExpires)
            {
                var brief = SipBuild.Response(request, 423);
                brief.Headers.Add("Min-Expires", MinExpires.ToString(CultureInfo.InvariantCulture));
                await tx.RespondAsync(brief, ct);
                return;
            }
            changes.Add((addr.Uri, Math.Min(expires, MaxExpires)));
        }
        var ok = SipBuild.Response(request, 200);
        SipContact? added = null;
        lock (gate)
        {
            if (!bindings.TryGetValue(extension, out var list)) bindings[extension] = list = [];
            list.RemoveAll(b => b.Expires <= now);
            foreach (var (uri, expires) in changes)
            {
                list.RemoveAll(b => b.Uri == uri);
                if (expires > 0 && !(tx.Peer.ConnectionId is { } id && closed.Contains(id)))
                {
                    list.Add(added = new SipContact(extension, uri, tx.Peer, now.AddSeconds(expires), request.Headers.Get("Call-ID")!));
                }
            }
            if (list.Count > MaxContacts) list.RemoveRange(0, list.Count - MaxContacts);
            foreach (var b in list)
                ok.Headers.Add("Contact", $"<{b.Uri}>;expires={(int)Math.Ceiling((b.Expires - now).TotalSeconds)}");
        }
        if (added is not null) Registered?.Invoke(added);
        await tx.RespondAsync(ok, ct);
    }

    static int? ParseExpires(string? value) =>
        value is not null && uint.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? (int)Math.Min(v, int.MaxValue) : null;
}
