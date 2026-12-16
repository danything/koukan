using Microsoft.AspNetCore.Http.Features;

namespace Koukan.Fax;

/// <summary>FAX を送る口 (画面のフォームが multipart で送る: number と file)。失敗は文で返す (画面がそのまま出す)</summary>
public static class FaxEndpoints
{
    public static void MapFaxSend(this WebApplication app) =>
        app.MapPost("/fax/send", async Task<IResult> (HttpContext http, IServiceProvider services, CancellationToken ct) =>
        {
            if (services.GetService<FaxSender>() is not { } faxes) return Results.Text("ARI が無いので送れません", statusCode: 503);
            // ファイル 1 つとフォームの残り
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = FaxSender.MaxBytes + (64 << 10);
            if (!http.Request.HasFormContentType) return Results.Text("フォームで送ってください", statusCode: 400);
            IFormCollection form;
            try
            {
                form = await http.Request.ReadFormAsync(ct);
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return Results.Text("ファイルが大きすぎます (20 MB まで)", statusCode: 413);
            }
            // 途中で切れた multipart は IOException (BadHttpRequestException もその仲間)
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                return Results.Text("フォームを読めませんでした", statusCode: 400);
            }
            if (FaxSender.Number(form["number"]) is not { } number) return Results.Text("宛先は 0 から始まる 10 桁か 11 桁の番号にしてください", statusCode: 400);
            if (form.Files["file"] is not { Length: > 0 } file) return Results.Text("ファイルを選んでください", statusCode: 400);
            if (file.Length > FaxSender.MaxBytes) return Results.Text("ファイルが大きすぎます (20 MB まで)", statusCode: 413);
            using var data = new MemoryStream((int)file.Length);
            await file.CopyToAsync(data, ct);
            try
            {
                await faxes.AcceptAsync(number, data.ToArray(), ct);
            }
            catch (FaxRenderException ex)
            {
                return Results.Text(ex.Message, statusCode: 400);
            }
            return Results.Redirect("/fax");
        });
}
