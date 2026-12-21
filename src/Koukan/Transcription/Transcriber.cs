using System.Diagnostics;
using Koukan.Data;

namespace Koukan.Transcription;

/// <summary>
/// 留守電と受けた FAX を文字にする順番待ち (docs/architecture.md の「文字起こし」)。新しいものから 1 件ずつ、子のプロセスで文字にして
/// 履歴の transcript に書く (できなければ空の文字列)。モデルのフォルダが無ければ何もしない。
/// 起動のときは、transcript が NULL の留守電と FAX を入れ直す
/// </summary>
public sealed class Transcriber(CallLog calls, string spoolDir, string modelsDir, TranscribeProcess process, ILogger<Transcriber> log) : BackgroundService
{
    sealed class Job(Call call)
    {
        public Call Call { get; } = call;
        public TaskCompletionSource<string?> FirstLine { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    readonly Lock gate = new();
    readonly Dictionary<string, Job> jobs = [];
    readonly SemaphoreSlim added = new(0);

    public bool Enabled => Directory.Exists(modelsDir);

    /// <summary>結果の決まった着信を順番待ちに入れる。留守電と受けた FAX だけ</summary>
    public void Enqueue(Call call)
    {
        if (!Enabled || call.Outcome is not (Outcomes.Voicemail or Outcomes.Fax) || call.File is null) return;
        lock (gate)
            if (!jobs.TryAdd(call.Id, new Job(call))) return;
        added.Release();
    }

    /// <summary>文字起こしの 1 行目を <paramref name="wait"/> まで待つ。順番待ちに無い・間に合わない・文字が無いときは null</summary>
    public async Task<string?> FirstLineAsync(string id, TimeSpan wait, CancellationToken ct)
    {
        Job? job;
        lock (gate) jobs.TryGetValue(id, out job);
        if (job is null) return null;
        try
        {
            return await job.FirstLine.Task.WaitAsync(wait, ct);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!Enabled)
        {
            log.LogInformation("{Dir} が無いので、留守電と FAX を文字にしません", modelsDir);
            return;
        }
        foreach (var call in calls.ListUntranscribed()) Enqueue(call);
        while (!ct.IsCancellationRequested)
        {
            await added.WaitAsync(ct);
            Job? job;
            lock (gate) job = jobs.Values.OrderByDescending(j => j.Call.StartedAt).FirstOrDefault();
            if (job is null) continue;
            try
            {
                await RunAsync(job, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // 子を起こせない・DB に書けないときも koukan は止めない (NULL のまま残り、次の起動で入れ直す)
                log.LogError(ex, "{Id} の文字起こしで失敗しました", job.Call.Id);
            }
            finally
            {
                lock (gate) jobs.Remove(job.Call.Id);
            }
        }
    }

    async Task RunAsync(Job job, CancellationToken ct)
    {
        var call = job.Call;
        var kind = call.Outcome == Outcomes.Voicemail ? TranscribeProcess.Voicemail : TranscribeProcess.Fax;
        var watch = Stopwatch.StartNew();
        string transcript;
        try
        {
            var lines = await process.RunAsync(kind, Path.Combine(spoolDir, call.File!), modelsDir, line => job.FirstLine.TrySetResult(line), ct);
            transcript = string.Join('\n', lines);
            log.LogInformation("{Id} を文字にしました ({Seconds:0.0} 秒、{Lines} 行)", call.Id, watch.Elapsed.TotalSeconds, lines.Count);
        }
        catch (TranscribeException ex)
        {
            log.LogWarning("{Id} を文字にできませんでした: {Message}", call.Id, LogText.Safe(ex.Message));
            transcript = "";
        }
        finally
        {
            job.FirstLine.TrySetResult(null);
        }
        calls.SetTranscript(call.Id, transcript);
    }
}

/// <summary>文字にできなかった (子が落ちた・時間切れ・読めないファイル)</summary>
public sealed class TranscribeException(string message) : Exception(message);

/// <summary>
/// 文字にする子のプロセス。koukan 自身を <c>transcribe &lt;voicemail|fax&gt; &lt;ファイル&gt; &lt;モデルのフォルダ&gt;</c> で起こす。
/// 子は読めた行を <c>text &lt;行&gt;</c>、FAX の 1 ページを終えるたびに <c>page &lt;n&gt;</c> と標準出力に書く。
/// 留守電は全部で <c>voicemailLimit</c>、FAX は 1 ページ <c>perPage</c> を超えたら子を殺す (FAX はページを終えるたびに測り直す)
/// </summary>
public sealed class TranscribeProcess(string fileName, IReadOnlyList<string> prefix, TimeSpan voicemailLimit, TimeSpan perPage)
{
    public const string Command = "transcribe";
    public const string Voicemail = "voicemail";
    public const string Fax = "fax";

    public static TranscribeProcess Self() =>
        new(Environment.ProcessPath ?? throw new InvalidOperationException("実行ファイルの場所が分かりません"), [Command], TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(1));

    public async Task<List<string>> RunAsync(string kind, string file, string modelsDir, Action<string> onLine, CancellationToken ct)
    {
        var start = new ProcessStartInfo(fileName) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        // 子は外から来たファイルを読むので、秘密 (OIDC_CLIENT_SECRET など) の入った環境変数を渡さない
        start.Environment.Clear();
        foreach (var a in prefix.Append(kind).Append(file).Append(modelsDir)) start.ArgumentList.Add(a);
        // nosemgrep: csharp_injection_rule-CommandInjection -- シェルを通さない (UseShellExecute=false + ArgumentList)。実行ファイルは koukan 自身
        using var child = Process.Start(start)!;
        var stderr = child.StandardError.ReadToEndAsync(CancellationToken.None);
        var lines = new List<string>();
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(kind == Fax ? perPage : voicemailLimit);
        try
        {
            while (await child.StandardOutput.ReadLineAsync(timer.Token).AsTask().WaitAsync(timer.Token) is { } line)
            {
                if (line.StartsWith("text ", StringComparison.Ordinal))
                {
                    lines.Add(line[5..]);
                    onLine(line[5..]);
                }
                else if (kind == Fax && line.StartsWith("page ", StringComparison.Ordinal)) timer.CancelAfter(perPage);
            }
            await child.WaitForExitAsync(timer.Token);
        }
        catch (OperationCanceledException)
        {
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync(CancellationToken.None);
            if (ct.IsCancellationRequested) throw;
            throw new TranscribeException("時間がかかりすぎました");
        }
        if (child.ExitCode == 0) return lines;
        var message = (await stderr).Trim();
        if (message.Length > 300) message = message[..300];
        throw new TranscribeException($"終了コード {child.ExitCode} {message}".TrimEnd());
    }

    /// <summary>子のプロセスの本体 (Program.cs の <c>transcribe</c>)。読めないファイルは終了コード 2 で、文は標準エラーに書く</summary>
    public static int RunChild(string kind, string file, string modelsDir)
    {
        var output = Console.Out;
        void Line(string text) => output.WriteLine("text " + text.ReplaceLineEndings(" "));
        try
        {
            if (kind == Voicemail)
            {
                using var stt = new VoicemailStt(modelsDir);
                foreach (var line in stt.Read(VoicemailStt.ReadWav(File.ReadAllBytes(file))))
                {
                    Line(line);
                    output.Flush();
                }
            }
            else if (kind == Fax)
            {
                using var ort = new Ort(threads: 4);
                using var ocr = new FaxOcr(ort.Open, modelsDir);
                var n = 0;
                foreach (var page in FaxPages.Read(file))
                {
                    foreach (var line in ocr.Read(page, firstPage: n == 0)) Line(line);
                    output.WriteLine($"page {++n}");
                    output.Flush();
                }
            }
            else throw new InvalidDataException($"知らない種類です: {kind}");
            return 0;
        }
        catch (InvalidDataException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
    }
}
