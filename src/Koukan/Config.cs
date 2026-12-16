using System.Globalization;
using System.Net;
using Koukan.Ari;
using Koukan.Calls;
using Koukan.Phones;

namespace Koukan;

/// <summary>ログインの設定 (Entra ID などの OIDC)。</summary>
/// <param name="Role">通すアプリのロール。ID トークンの roles にこの値がある人だけ入れる</param>
public sealed record OidcConfig(string Issuer, string ClientId, string ClientSecret, string Role);

/// <summary>
/// アプリの設定。環境変数から読む (README の「環境変数」)。足りなければ起動しない。
/// </summary>
public sealed record Config
{
    /// <summary>待ち受ける URL (Kestrel)</summary>
    public required string Urls { get; init; }

    /// <summary>外から見たこのアプリの origin (https://koukan.example)。OIDC の戻り先とクッキーの Secure と Origin の確かめに使う</summary>
    public required Uri PublicUrl { get; init; }

    public required string DbPath { get; init; }

    public required OidcConfig Oidc { get; init; }

    /// <summary>ARI の接続先。無ければ着信の流れを動かさない (画面だけ)</summary>
    public AriConfig? Ari { get; init; }

    /// <summary>内線 (SIP の TLS と Asterisk とのトランク)。ARI と SIP_ADDRESS があるときだけ</summary>
    public PhoneConfig? Phones { get; init; }

    public required CallFlowConfig Calls { get; init; }

    public string Origin => PublicUrl.GetLeftPart(UriPartial.Authority);

    public static Config FromEnvironment() => From(Environment.GetEnvironmentVariable);

    public static Config From(Func<string, string?> env)
    {
        string? Get(string name) => env(name) is { Length: > 0 } v ? v : null;
        IPAddress? Address(string name) => Get(name) is not { } v ? null
            : IPAddress.TryParse(v, out var ip) ? ip : throw new InvalidOperationException($"{name} が IP の住所ではありません: {v}");
        int Int(string name, int fallback) => Get(name) is { } v
            ? int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : throw new InvalidOperationException($"{name} が正の整数ではありません: {v}")
            : fallback;
        var required = new List<string> { "PUBLIC_URL", "OIDC_ISSUER", "OIDC_CLIENT_ID", "OIDC_CLIENT_SECRET" };
        // ARI は 3 つ揃えるか、どれも入れない
        if (Get("ARI_URL") is not null) required.AddRange(["ARI_USER", "ARI_PASSWORD"]);
        var missing = required.Where(n => Get(n) is null).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException($"環境変数が足りません: {string.Join(", ", missing)}");
        if (!Uri.TryCreate(Get("PUBLIC_URL"), UriKind.Absolute, out var publicUrl) || publicUrl.Scheme is not ("http" or "https") || publicUrl.AbsolutePath != "/")
            throw new InvalidOperationException($"PUBLIC_URL が http(s) の origin (パスなし) ではありません: {Get("PUBLIC_URL")}");
        var extensions = (Get("EXTENSIONS") ?? "201,202,203,204").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        AriConfig? ari = null;
        PhoneConfig? phones = null;
        if (Get("ARI_URL") is { } ariUrl)
        {
            if (!Uri.TryCreate(ariUrl.TrimEnd('/') + "/", UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
                throw new InvalidOperationException($"ARI_URL が http(s) の URL ではありません: {ariUrl}");
            ari = new AriConfig(url, Get("ARI_USER")!, Get("ARI_PASSWORD")!, Get("ARI_APP") ?? "koukan");
            if (Address("SIP_ADDRESS") is { } sip)
            {
                // 内線を受けるときは、番号をファイル名と SIP の宛先に使うので数字だけ
                if (extensions.FirstOrDefault(e => !e.All(char.IsAsciiDigit)) is { } bad)
                    throw new InvalidOperationException($"EXTENSIONS の内線が数字ではありません: {bad}");
                // 1 つの通話で 2 つ (内線の側と Asterisk の側) 使う
                var rtpPorts = (Get("RTP_PORTS") ?? "10000-10039").Split('-');
                if (rtpPorts is not [var min, var max] || !int.TryParse(min, CultureInfo.InvariantCulture, out var lo) || !int.TryParse(max, CultureInfo.InvariantCulture, out var hi)
                    || lo is < 1024 or > 65535 || hi is < 1024 or > 65535 || lo % 2 != 0 || hi - lo < 2)
                    throw new InvalidOperationException($"RTP_PORTS が「偶数-数」の範囲ではありません: {Get("RTP_PORTS")}");
                phones = new PhoneConfig(extensions, sip, Address("SIP_EXTERNAL_ADDRESS"), Get("SIP_SECRETS_DIR") ?? "/run/secrets/koukan-sip", (lo, hi));
            }
        }
        return new Config
        {
            Urls = $"http://{Get("HOST") ?? "0.0.0.0"}:{Get("PORT") ?? "8080"}",
            PublicUrl = publicUrl,
            DbPath = Get("DB_PATH") ?? "data/koukan.db",
            Oidc = new(Get("OIDC_ISSUER")!.TrimEnd('/'), Get("OIDC_CLIENT_ID")!, Get("OIDC_CLIENT_SECRET")!, Get("OIDC_ROLE") ?? "user"),
            Ari = ari,
            Phones = phones,
            Calls = new CallFlowConfig(
                Extensions: [.. extensions.Select(e => $"PJSIP/{e}")],
                RingTimeout: TimeSpan.FromSeconds(Int("RING_SECONDS", 20)),
                SpoolDir: Get("SPOOL_DIR") ?? "spool",
                Greeting: Get("GREETING") ?? "sounds/vm-intro.ulaw",
                VoicemailMaxSeconds: Int("VOICEMAIL_MAX_SECONDS", 180),
                PollInterval: TimeSpan.FromSeconds(2)),
        };
    }
}
