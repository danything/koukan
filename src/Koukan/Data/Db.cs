using Microsoft.Data.Sqlite;

namespace Koukan.Data;

/// <summary>
/// SQLite の DB (DB_PATH)。接続は使うたびに開いて閉じる (Microsoft.Data.Sqlite が裏で使い回す)。
/// </summary>
public sealed class Db
{
    readonly string connectionString;

    public Db(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            ForeignKeys = true,
            // 入れ替えの間は古いプロセスと新しいプロセスが同じファイルを開く。書くのは順番を待つ
            DefaultTimeout = 5,
            Pooling = true,
        }.ToString();
        using var c = Open();
        c.Execute("PRAGMA journal_mode = WAL;");
        Migrations.Run(c, Migrations.Steps);
    }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(connectionString);
        c.Open();
        return c;
    }
}
