using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;

namespace Koukan.Tests;

/// <summary>偽の IdP とアプリを loopback に立て、ブラウザの代わりの HttpClient (クッキーあり・転送は手で追う) を持つ。</summary>
internal sealed class AppHost : IAsyncDisposable
{
    public required Temp Temp { get; init; }

    public required FakeIdp Idp { get; init; }
    public required WebApplication App { get; init; }
    public required Config Config { get; init; }
    public required HttpClient Http { get; init; }

    public string Url => Config.Origin;

    public static async Task<AppHost> StartAsync(CancellationToken ct, Func<Config, Config>? change = null, Action<WebApplicationBuilder>? configure = null)
    {
        var idp = await FakeIdp.StartAsync(ct);
        var temp = new Temp();
        return await FakeIdp.OnFreePortAsync(async port =>
        {
            var config = new Config
            {
                Urls = $"http://127.0.0.1:{port}",
                PublicUrl = new Uri($"http://127.0.0.1:{port}"),
                DbPath = temp.Path("koukan.db"),
                Oidc = new(idp.Issuer, idp.ClientId, "secret", "user"),
                Calls = new(["PJSIP/201", "PJSIP/202"], TimeSpan.FromSeconds(30), temp.Path("spool"), "sounds/vm-intro.ulaw", 180, TimeSpan.FromMilliseconds(50)),
            };
            if (change is not null) config = change(config);
            var app = Koukan.App.Build(config, b =>
            {
                b.Logging.ClearProviders();
                configure?.Invoke(b);
            });
            await FakeIdp.StartOrDisposeAsync(app, ct);
            var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer() }) { BaseAddress = new Uri(config.Origin) };
            return new AppHost { Temp = temp, Idp = idp, App = app, Config = config, Http = http };
        });
    }

    /// <summary>転送を追って、最後の応答を返す (偽の IdP も通る)</summary>
    public async Task<HttpResponseMessage> FollowAsync(string path, CancellationToken ct)
    {
        var res = await Http.GetAsync(path, ct);
        for (var i = 0; i < 10 && res.StatusCode is HttpStatusCode.Found or HttpStatusCode.SeeOther; i++)
            res = await Http.GetAsync(new Uri(Http.BaseAddress!, res.Headers.Location!), ct);
        return res;
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await App.DisposeAsync();
        await Idp.DisposeAsync();
        Temp.Dispose();
    }
}
