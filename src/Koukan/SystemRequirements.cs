namespace Koukan;

/// <summary>
/// 通話を動かすのに要る機械の条件 (docs/requirements.md)。合わなければ起動しない。
/// CPU の種類は、イメージが amd64 だけなので合わなければ始まらない (命令は Native AOT の実行ファイルが自分で確かめる)
/// </summary>
public static class SystemRequirements
{
    const long MinMemory = 3L << 29;

    public static void Check()
    {
        if (!OperatingSystem.IsLinux()) throw new InvalidOperationException("通話は Linux でだけ動きます");
        const string limit = "/sys/fs/cgroup/memory.max";
        CheckMemory(File.ReadAllText("/proc/meminfo"), File.Exists(limit) ? File.ReadAllText(limit) : "max");
    }

    /// <param name="meminfo"><c>/proc/meminfo</c> の中身</param>
    /// <param name="limit">コンテナの上限 (cgroup v2 の <c>memory.max</c>。無ければ <c>max</c>)</param>
    internal static void CheckMemory(string meminfo, string limit)
    {
        // 1 行目は「MemTotal:       16303428 kB」
        var memory = long.Parse(meminfo.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries)[1]) * 1024;
        if (long.TryParse(limit, out var max)) memory = Math.Min(memory, max);
        if (memory < MinMemory)
            throw new InvalidOperationException($"メモリが足りません。1536 MiB 要りますが、使えるのは {memory >> 20} MiB です (コンテナの上限も含む)");
    }
}
