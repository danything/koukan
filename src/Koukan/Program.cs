using Koukan;
using Koukan.Fax;
using Koukan.Phones;
using Koukan.Transcription;

// FAX を送るときに、PDFium を動かす子のプロセスとして自分を起こす (FaxRenderer)
if (args is [FaxRenderer.Command, var pdf, var tiff]) return FaxRenderer.RunChild(pdf, tiff);
// 留守電と FAX を文字にする子のプロセス (Transcriber)
if (args is [TranscribeProcess.Command, var kind, var file, var models]) return TranscribeProcess.RunChild(kind, file, models);
// 網の DHCP (段階 5。別のコンテナで root と NET_ADMIN で動かす)
if (args is [LineDhcp.Command]) return LineDhcp.Run();

// 網から受けた値 (NGN_*) は、環境変数が無いものだけ使う
string? Env(string name) => Environment.GetEnvironmentVariable(name);
var lease = LineLease.Wait(Env);
// 空の環境変数は Config では「無い」なので、ファイルの値を隠さない (空に意味がある OUTBOUND_EXTENSIONS などはファイルに無いので空のまま)
var config = Config.From(n => Env(n) is { Length: > 0 } v ? v : lease?.Get(n) ?? Env(n));
if (config.Phones is not null) SystemRequirements.Check();
App.Build(config, b =>
{
    if (lease is not null) b.Services.AddSingleton(lease).AddHostedService<LineLeaseWatch>();
}).Run();
return 0;
