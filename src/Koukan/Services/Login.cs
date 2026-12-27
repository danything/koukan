using System.Security.Claims;
using Koukan.Push;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Koukan.Services;

/// <summary>
/// ログイン。プロトコル (discovery・state と nonce・PKCE・コードの引き換え・ID トークンの確認) は
/// Microsoft の OpenIdConnect のハンドラに任せ、ここでは誰を通すか (アプリのロール) だけを決める。
/// 通した人はクッキー (Data Protection で暗号化) に持つ。画面は全部ログインの後ろ (/healthz と静的ファイルを除く)。
/// </summary>
public static class Login
{
    public const string Oidc = "oidc";
    public const string CallbackPath = "/login/callback";

    /// <summary>ID トークンのアプリのロールに、通すロールがあるか</summary>
    public static bool Allowed(ClaimsPrincipal? user, string role) => user?.FindAll("roles").Any(c => c.Value == role) == true;

    public static IServiceCollection AddKoukanLogin(this IServiceCollection services, Config config)
    {
        var https = config.PublicUrl.Scheme == "https";
        services.AddAuthentication(o =>
            {
                o.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                o.DefaultChallengeScheme = Oidc;
            })
            .AddCookie(o =>
            {
                o.Cookie.Name = "koukan";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Lax;
                // 前段 (Gateway) が https を受けるので、要求が http でも PUBLIC_URL に合わせる (X-Forwarded-Proto は読まない)
                o.Cookie.SecurePolicy = https ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
                // 1 日で切り、IdP へ送り直してロールを確かめ直す (IdP のログインが続いていれば、画面は出ない)
                o.ExpireTimeSpan = TimeSpan.FromDays(1);
                o.SlidingExpiration = false;
            })
            .AddOpenIdConnect(Oidc, o =>
            {
                o.Authority = config.Oidc.Issuer;
                o.ClientId = config.Oidc.ClientId;
                o.ClientSecret = config.Oidc.ClientSecret;
                o.ResponseType = OpenIdConnectResponseType.Code;
                // 戻りはクエリで受ける (form_post は他所からの POST になり、SameSite=Lax のクッキーが付かない)
                o.ResponseMode = OpenIdConnectResponseMode.Query;
                o.UsePkce = true;
                o.CallbackPath = CallbackPath;
                // IdP からのログアウトの口は使わない (GET を踏ませるだけでログアウトさせられる)
                o.RemoteSignOutPath = default;
                o.Scope.Clear();
                o.Scope.Add("openid");
                o.Scope.Add("profile");
                // http の IdP は手元とテストの偽物 (loopback) だけ
                o.RequireHttpsMetadata = !(Uri.TryCreate(config.Oidc.Issuer, UriKind.Absolute, out var issuer) && issuer.IsLoopback);
                // 使うのは ID トークンの中身だけ
                o.SaveTokens = false;
                o.GetClaimsFromUserInfoEndpoint = false;
                o.MapInboundClaims = false;
                o.DisableTelemetry = true;
                // 署名は RS256 だけ (none や HS256 で通る道を作らない)
                o.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.RsaSha256];
                o.TokenValidationParameters.NameClaimType = "name";
                foreach (var cookie in new[] { o.CorrelationCookie, o.NonceCookie })
                {
                    cookie.SameSite = SameSiteMode.Lax;
                    cookie.SecurePolicy = https ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
                }
                o.Events = new OpenIdConnectEvents
                {
                    // 戻り先は PUBLIC_URL から組む (Host ヘッダに頼らない)。コードの引き換えでもこの値を使う
                    OnRedirectToIdentityProvider = ctx =>
                    {
                        // 画面のスクリプトが呼ぶ口 (/push と FAX を送る POST) は、IdP へ送らず 401 にする
                        if (ctx.Request.Path.StartsWithSegments("/push") || (HttpMethods.IsPost(ctx.Request.Method) && ctx.Request.Path == "/fax/send"))
                        {
                            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                            ctx.HandleResponse();
                            return Task.CompletedTask;
                        }
                        // htmx は IdP への転送を追えないので、ブラウザで開き直させる
                        if (Htmx.Is(ctx.Request))
                        {
                            Htmx.Reopen(ctx.HttpContext, config);
                            ctx.HandleResponse();
                            return Task.CompletedTask;
                        }
                        ctx.ProtocolMessage.RedirectUri = config.Origin + CallbackPath;
                        return Task.CompletedTask;
                    },
                    OnTokenValidated = ctx =>
                    {
                        // コードの引き換えで受けた ID トークンは、ハンドラが署名の無いもの (alg: none) も通す。ここで必ず求める
                        if (string.IsNullOrEmpty(ctx.SecurityToken.RawSignature) || ctx.SecurityToken.Header.Alg != SecurityAlgorithms.RsaSha256)
                        {
                            ctx.Fail("署名の無い ID トークンは受けません");
                            return Task.CompletedTask;
                        }
                        var sub = ctx.Principal!.FindFirstValue("sub") ?? "";
                        if (!Allowed(ctx.Principal, config.Oidc.Role))
                        {
                            // ロールを外された人には知らせも止める
                            ctx.HttpContext.RequestServices.GetRequiredService<PushStore>().DeleteAll(sub);
                            ctx.Fail($"アプリのロール {config.Oidc.Role} がありません");
                            return Task.CompletedTask;
                        }
                        // クッキーには要るものだけ持つ
                        var name = ctx.Principal!.FindFirstValue("name") ?? ctx.Principal!.FindFirstValue("preferred_username") ?? sub;
                        ctx.Principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", sub), new Claim("name", name)], Oidc, "name", null));
                        // PWA を閉じても残す
                        ctx.Properties!.IsPersistent = true;
                        return Task.CompletedTask;
                    },
                    // 理由はログにだけ出す
                    OnRemoteFailure = async ctx =>
                    {
                        var log = ctx.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(Login));
                        log.LogWarning("ログインを断りました: {Reason}", LogText.Safe(ctx.Failure?.Message ?? "不明な理由"));
                        ctx.HandleResponse();
                        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                        ctx.Response.ContentType = "text/plain; charset=utf-8";
                        await ctx.Response.WriteAsync("ログインできませんでした (理由はサーバーのログにあります)");
                    },
                };
            });
        // 何も書いていない口は、ログインした人だけ
        services.AddAuthorizationBuilder().SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        return services;
    }

    /// <summary>IdP の設定と鍵を、起動した後に裏で取っておく (最初に開いた人を待たせない)。取れなければ、ログインへ送るときにまた取る</summary>
    public static void PrefetchLogin(this WebApplication app) => app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
    {
        var stop = app.Lifetime.ApplicationStopping;
        try
        {
            await app.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(Oidc).ConfigurationManager!.GetConfigurationAsync(stop);
        }
        catch (Exception ex) when (!stop.IsCancellationRequested)
        {
            app.Logger.LogWarning("IdP の設定を先に取れませんでした: {Reason}", LogText.Safe(ex.Message));
        }
        catch (Exception)
        {
            // 止めるところ
        }
    }));

    /// <summary>
    /// 状態を変える要求 (GET・HEAD 以外) は、PUBLIC_URL の origin からだけ受ける。Origin が無ければ Sec-Fetch-Site で見る。
    /// クッキーの SameSite=Lax と重ねて、他所のページからの要求を断る
    /// </summary>
    public static void UseSameOrigin(this WebApplication app, Config config) =>
        app.Use((http, next) =>
        {
            var req = http.Request;
            if (HttpMethods.IsGet(req.Method) || HttpMethods.IsHead(req.Method)) return next(http);
            var ok = req.Headers.Origin.Count > 0
                ? string.Equals(req.Headers.Origin.ToString(), config.Origin, StringComparison.OrdinalIgnoreCase)
                : req.Headers["Sec-Fetch-Site"] == "same-origin";
            if (ok) return next(http);
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        });

    /// <summary>ログアウト。この端末の購読 (画面が endpoint に入れる) も消す。クッキーが切れていても受ける (endpoint は推測できない URL なので、知っているのはその端末だけ)</summary>
    public static void MapLogout(this WebApplication app) =>
        app.MapPost("/logout", async (HttpContext http, PushStore push) =>
        {
            if (http.Request.HasFormContentType && (await http.Request.ReadFormAsync())["endpoint"].ToString() is { Length: > 0 } endpoint) push.Delete(endpoint);
            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            // 戻るとき用にブラウザに持たせた画面 (Htmx.cs) を消させる
            http.Response.Headers["Clear-Site-Data"] = "\"cache\"";
            return Results.Redirect("/logged-out");
        }).AllowAnonymous();
}
