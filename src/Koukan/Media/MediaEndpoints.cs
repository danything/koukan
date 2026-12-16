using Koukan.Calls;
using Koukan.Data;
using Koukan.Fax;

namespace Koukan.Media;

/// <summary>留守電の WAV と FAX の PDF。ファイルは SPOOL_DIR から、履歴にある着信のものだけ出す</summary>
public static class MediaEndpoints
{
    /// <summary>履歴の file を SPOOL_DIR の中の絶対パスにする。外に出るものと、無いファイルは null</summary>
    public static string? SpoolPath(CallFlowConfig config, Call call)
    {
        if (call.File is not { } file) return null;
        var root = Path.GetFullPath(config.SpoolDir) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(root, file));
        return path.StartsWith(root, StringComparison.Ordinal) && File.Exists(path) ? path : null;
    }

    public static void MapMedia(this WebApplication app, Config config)
    {
        app.MapGet("/voicemail/{id}.wav", IResult (string id, CallLog calls) =>
            calls.Get(id) is { Outcome: Outcomes.Voicemail } call && SpoolPath(config.Calls, call) is { } path
                ? Results.File(path, "audio/wav", enableRangeProcessing: true)
                : Results.NotFound());

        app.MapGet("/fax/{id}.pdf", async Task<IResult> (string id, CallLog calls, ILoggerFactory log, CancellationToken ct) =>
        {
            if (calls.Get(id) is not { } call || SpoolPath(config.Calls, call) is not { } path) return Results.NotFound();
            // 送った FAX は、送った PDF をそのまま出す
            if (call.Outcome is Outcomes.FaxSending or Outcomes.FaxSent or Outcomes.FaxBusy or Outcomes.FaxSendFailed) return Results.File(path, "application/pdf");
            if (call.Outcome != Outcomes.Fax) return Results.NotFound();
            try
            {
                var pdf = FaxPdf.Convert(await File.ReadAllBytesAsync(path, ct));
                // 名前を付けると保存になる。PWA の中でそのまま開く
                return Results.File(pdf, "application/pdf");
            }
            catch (InvalidDataException ex)
            {
                log.CreateLogger(typeof(MediaEndpoints)).LogWarning("FAX {Id} の TIFF を読めませんでした: {Message}", LogText.Safe(id), LogText.Safe(ex.Message));
                return Results.Problem("FAX のファイルを読めませんでした", statusCode: 500);
            }
        });
    }
}
