using System.Globalization;
using System.Net;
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

    /// <summary>内線と HGW。無ければ通話を動かさない (画面だけ)</summary>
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
        string[] List(string name, string fallback) => (Get(name) ?? fallback).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var required = new List<string> { "PUBLIC_URL", "OIDC_ISSUER", "OIDC_CLIENT_ID", "OIDC_CLIENT_SECRET" };
        // 外線は HGW の内線 (LINE=hgw、既定) か、ひかり電話の網に直接 (LINE=ngn、段階 5)。HGW は揃えるか、どれも入れない (外線があれば内線も受ける)
        var ngn = (Get("LINE") ?? "hgw") switch
        {
            "hgw" => false,
            "ngn" => true,
            var other => throw new InvalidOperationException($"LINE が hgw か ngn ではありません: {other}"),
        };
        if (ngn) required.AddRange(["NGN_ADDRESS", "NGN_PROXY", "NGN_NUMBER", "NGN_DOMAIN", "SIP_ADDRESS"]);
        else if (Get("HGW_ADDRESS") is not null) required.AddRange(["HGW_USER", "SIP_ADDRESS"]);
        var missing = required.Where(n => Get(n) is null).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException($"環境変数が足りません: {string.Join(", ", missing)}");
        if (!Uri.TryCreate(Get("PUBLIC_URL"), UriKind.Absolute, out var publicUrl) || publicUrl.Scheme is not ("http" or "https") || publicUrl.AbsolutePath != "/")
            throw new InvalidOperationException($"PUBLIC_URL が http(s) の origin (パスなし) ではありません: {Get("PUBLIC_URL")}");
        PhoneConfig? phones = null;
        if (Address(ngn ? "NGN_PROXY" : "HGW_ADDRESS") is { } hgw)
        {
            // 番号とドメインは URI に書くので、数字だけとドメイン名だけ
            if (ngn && !Get("NGN_NUMBER")!.All(char.IsAsciiDigit))
                throw new InvalidOperationException($"NGN_NUMBER が数字ではありません: {Get("NGN_NUMBER")}");
            if (ngn && Uri.CheckHostName(Get("NGN_DOMAIN")) != UriHostNameType.Dns)
                throw new InvalidOperationException($"NGN_DOMAIN がドメイン名ではありません: {Get("NGN_DOMAIN")}");
            // 内線の番号はファイル名と SIP の宛先に使うので数字だけ。0 と 1 から始まる番号 (外線・緊急通報) と重ねない
            var extensions = List("EXTENSIONS", "201,202,203,204");
            // 無ければ全部の内線。空なら外線を許す内線は無い
            var outbound = env("OUTBOUND_EXTENSIONS") is null ? extensions : List("OUTBOUND_EXTENSIONS", "");
            if (extensions.Concat(outbound).FirstOrDefault(e => !e.All(char.IsAsciiDigit) || e[0] is '0' or '1') is { } bad)
                throw new InvalidOperationException($"EXTENSIONS か OUTBOUND_EXTENSIONS の内線が 2〜9 から始まる数字ではありません: {bad}");
            // 1 つの通話で 2 つ (内線の側と HGW の側) 使う
            var rtpPorts = (Get("RTP_PORTS") ?? "10000-10039").Split('-');
            if (rtpPorts is not [var min, var max] || !int.TryParse(min, CultureInfo.InvariantCulture, out var lo) || !int.TryParse(max, CultureInfo.InvariantCulture, out var hi)
                || lo is < 1024 or > 65535 || hi is < 1024 or > 65535 || lo % 2 != 0 || hi - lo < 2)
                throw new InvalidOperationException($"RTP_PORTS が「偶数-数」の範囲ではありません: {Get("RTP_PORTS")}");
            phones = new PhoneConfig(extensions, outbound, Address("SIP_ADDRESS")!, Address("SIP_EXTERNAL_ADDRESS"), Get("SIP_SECRETS_DIR") ?? "/run/secrets/koukan-sip",
                (lo, hi), hgw, ngn ? Get("NGN_NUMBER")! : Get("HGW_USER")!, ngn ? Get("NGN_DOMAIN") : null, ngn ? Address("NGN_ADDRESS") : null);
        }
        // 留守電の長さは標本の数を int で数えるので 1 時間まで
        var voicemailMax = Int("VOICEMAIL_MAX_SECONDS", 180);
        if (voicemailMax > 3600) throw new InvalidOperationException($"VOICEMAIL_MAX_SECONDS は 3600 までです: {voicemailMax}");
        return new Config
        {
            Urls = $"http://{Get("HOST") ?? "0.0.0.0"}:{Get("PORT") ?? "8080"}",
            PublicUrl = publicUrl,
            DbPath = Get("DB_PATH") ?? "data/koukan.db",
            Oidc = new(Get("OIDC_ISSUER")!.TrimEnd('/'), Get("OIDC_CLIENT_ID")!, Get("OIDC_CLIENT_SECRET")!, Get("OIDC_ROLE") ?? "user"),
            Phones = phones,
            Calls = new CallFlowConfig(
                RingTimeout: TimeSpan.FromSeconds(Int("RING_SECONDS", 20)),
                SpoolDir: Get("SPOOL_DIR") ?? "spool",
                Greeting: Get("GREETING") ?? "sounds/vm-intro.ulaw",
                VoicemailMaxSeconds: voicemailMax),
        };
    }
}
