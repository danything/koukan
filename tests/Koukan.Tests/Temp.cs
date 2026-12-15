using Microsoft.Data.Sqlite;

namespace Koukan.Tests;

/// <summary>テストごとの一時フォルダ。終わったら消す。</summary>
internal sealed class Temp : IDisposable
{
    public string Dir { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "koukan-tests", Guid.NewGuid().ToString("N"));

    public Temp() => Directory.CreateDirectory(Dir);

    public string Path(string name) => System.IO.Path.Combine(Dir, name);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(Dir, recursive: true);
        }
        catch (IOException)
        {
            // 一時フォルダなので、消せなくても困らない
        }
    }
}
