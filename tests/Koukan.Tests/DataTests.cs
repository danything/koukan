using Koukan.Data;
using Microsoft.Data.Sqlite;

namespace Koukan.Tests;

[TestClass]
public sealed class DataTests
{
    sealed class Row
    {
        public long A { get; set; }
        public string? B { get; set; }
        public bool C { get; set; }
    }

    [TestMethod]
    public void 引数を名前で渡して行を型に移す()
    {
        using var c = new SqliteConnection("Data Source=:memory:");
        c.Open();
        c.Execute("CREATE TABLE t (a INTEGER, b TEXT, c INTEGER)");
        Assert.AreEqual(1, c.Execute("INSERT INTO t VALUES (@a, @b, @c)", new { a = 1, b = "日本語", c = true }));
        Assert.AreEqual(1, c.Execute("INSERT INTO t VALUES (@a, @b, @c)", new { a = 2, b = (string?)null, c = false }));
        var rows = c.Query<Row>("SELECT a, b, c FROM t ORDER BY a");
        Assert.HasCount(2, rows);
        Assert.AreEqual("日本語", rows[0].B);
        Assert.IsTrue(rows[0].C);
        Assert.IsNull(rows[1].B);
        Assert.AreEqual(3L, c.ExecuteScalar<long>("SELECT sum(a) FROM t WHERE a >= @min", Sql.Args(new { min = 1 })));
    }

    [TestMethod]
    public void 足りない版だけを流し版の番号を残す()
    {
        using var temp = new Temp();
        using var c = new SqliteConnection($"Data Source={temp.Path("m.db")}");
        c.Open();
        Migrations.Run(c, ["CREATE TABLE a (x INTEGER);"]);
        Assert.AreEqual(1L, Migrations.Version(c));
        // 2 回目は版 1 を流し直さない (流し直すと CREATE TABLE が落ちる)
        Migrations.Run(c, ["CREATE TABLE a (x INTEGER);", "ALTER TABLE a ADD COLUMN y TEXT;"]);
        Assert.AreEqual(2L, Migrations.Version(c));
        // 新しい版のファイルを古いアプリが開いても、そのまま使う
        Migrations.Run(c, ["CREATE TABLE a (x INTEGER);"]);
        Assert.AreEqual(2L, Migrations.Version(c));
    }

    [TestMethod]
    public void 落ちた版は戻って番号も進まない()
    {
        using var temp = new Temp();
        using var c = new SqliteConnection($"Data Source={temp.Path("m.db")}");
        c.Open();
        Assert.ThrowsExactly<SqliteException>(() => Migrations.Run(c, ["CREATE TABLE a (x INTEGER); SELECT * FROM missing;"]));
        Assert.AreEqual(0L, Migrations.Version(c));
        Assert.AreEqual(0L, c.ExecuteScalar<long>("SELECT count(*) FROM sqlite_master WHERE name = 'a'"));
    }
}
