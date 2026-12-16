namespace Koukan.Phones;

/// <summary>
/// 網から DHCP で受けた値 (<c>NGN_ADDRESS</c>・<c>NGN_PROXY</c>・<c>NGN_NUMBER</c>・<c>NGN_DOMAIN</c>) のファイル。
/// 書くのは住所を付ける側の <see cref="LineDhcp"/> (root と NET_ADMIN)、読むのは koukan。1 行に「名前=値」
/// </summary>
public sealed class LineLease
{
    public string Path { get; }

    /// <summary>読んだときの中身 (変わったかを比べる)</summary>
    public string Text { get; }

    readonly Dictionary<string, string> values;

    LineLease(string path, string text)
    {
        Path = path;
        Text = text;
        values = Parse(text);
    }

    public string? Get(string name) => values.GetValueOrDefault(name);

    internal static Dictionary<string, string> Parse(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split('=', 2))
            .Where(p => p.Length == 2 && p[0].StartsWith("NGN_", StringComparison.Ordinal))
            .ToDictionary(p => p[0], p => p[1]);

    internal static string Format(IEnumerable<(string Name, string? Value)> values) =>
        // 網から来た値に改行などがあれば書かない (ほかの行を差し込ませない)
        string.Concat(values.Where(v => v.Value is { Length: > 0 } s && !s.Any(char.IsControl)).Select(v => $"{v.Name}={v.Value}\n"));

    /// <summary>
    /// LINE=ngn で <c>NGN_LEASE_FILE</c> があれば、ファイルができるまで待って読む (住所が付くまで網とは話せない)。無ければ null
    /// </summary>
    public static LineLease? Wait(Func<string, string?> env, CancellationToken ct = default)
    {
        if (env("LINE") != "ngn" || env("NGN_LEASE_FILE") is not { Length: > 0 } path) return null;
        var told = false;
        while (true)
        {
            try
            {
                return new LineLease(path, File.ReadAllText(path));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                if (!told) Console.Error.WriteLine($"網の住所を待っています ({path} ができるまで)");
                told = true;
            }
            Task.Delay(TimeSpan.FromSeconds(2), ct).GetAwaiter().GetResult();
        }
    }

    /// <summary>書く。読む側が半端なものを見ないよう、隣に書いてから置き換える</summary>
    public static void Write(string path, string text)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>受けた値が変わった (消えた) ら koukan を止める。Kubernetes が起こし直し、新しい値で始める</summary>
public sealed class LineLeaseWatch(LineLease lease, IHostApplicationLifetime life, ILogger<LineLeaseWatch> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(ct))
        {
            string? now;
            try
            {
                now = await File.ReadAllTextAsync(lease.Path, ct);
            }
            catch (FileNotFoundException)
            {
                now = null;
            }
            if (now == lease.Text) continue;
            log.LogWarning("網から受けた住所や番号が変わりました ({What})。起こし直します", now is null ? "住所を外した" : "中身が変わった");
            life.StopApplication();
            return;
        }
    }
}
