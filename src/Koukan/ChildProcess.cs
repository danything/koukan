using System.Diagnostics;

namespace Koukan;

/// <summary>
/// 外から来たファイルを読む子のプロセス (<see cref="Fax.FaxRenderer"/> と <see cref="Transcription.TranscribeProcess"/>) を動かす。
/// 子は進むたびに標準出力に 1 行書き、親はそのたびに時間を測り直す
/// </summary>
static class ChildProcess
{
    /// <summary>koukan 自身の実行ファイル</summary>
    public static string Self => Environment.ProcessPath ?? throw new InvalidOperationException("実行ファイルの場所が分かりません");

    /// <summary>
    /// 終わるまで待ち、終了コードと標準エラー (300 字まで) を返す。<paramref name="limit"/> の間に 1 行も来なければ子を殺して <see cref="TimeoutException"/>、
    /// <paramref name="ct"/> で止めたときも殺して <see cref="OperationCanceledException"/>
    /// </summary>
    public static async Task<(int ExitCode, string Error)> RunAsync(string fileName, IEnumerable<string> args, TimeSpan limit, Action<string> onLine, CancellationToken ct)
    {
        var start = new ProcessStartInfo(fileName, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        // 秘密 (OIDC_CLIENT_SECRET など) の入った環境変数を渡さない
        start.Environment.Clear();
        // nosemgrep: csharp_injection_rule-CommandInjection -- シェルを通さない (UseShellExecute=false + ArgumentList)。実行ファイルは koukan 自身
        using var child = Process.Start(start)!;
        var stderr = child.StandardError.ReadToEndAsync(CancellationToken.None);
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            while (true)
            {
                timer.CancelAfter(limit);
                // パイプの読みが取り消しで止まらなくても待ちは切る (子を殺せばパイプは閉じる)
                if (await child.StandardOutput.ReadLineAsync(timer.Token).AsTask().WaitAsync(timer.Token) is not { } line) break;
                onLine(line);
            }
            await child.WaitForExitAsync(timer.Token);
        }
        catch (OperationCanceledException)
        {
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync(CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("時間がかかりすぎました");
        }
        var error = (await stderr).Trim();
        return (child.ExitCode, error.Length > 300 ? error[..300] : error);
    }
}
