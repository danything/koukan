using Microsoft.Data.Sqlite;

namespace Koukan.Data;

/// <summary>
/// DB の形の版 (5ym/noren の Data/Migrations.cs を小さくしたもの)。<c>PRAGMA user_version</c> に今の版を持ち、
/// 足りない版の SQL を開いたときに古い順に流す。変更は <see cref="Steps"/> の末尾に足し、前の版は書き換えない。
/// 変更は足すだけにする (列を消さない) ので、ファイルの版がアプリより新しくてもそのまま開く (戻したアプリでも動く)。
/// </summary>
public static class Migrations
{
    /// <summary>i 番目 (0 から) が版 i + 1。</summary>
    public static readonly IReadOnlyList<string> Steps =
    [
        // 版 1: 着信の履歴。留守電と FAX も同じ行 (outcome と file)
        """
        CREATE TABLE call (
          id TEXT PRIMARY KEY,
          number TEXT NOT NULL,
          name TEXT NOT NULL,
          startedAt INTEGER NOT NULL,
          endedAt INTEGER,
          answeredBy TEXT,
          outcome TEXT NOT NULL,
          file TEXT
        );
        CREATE INDEX call_started ON call(startedAt);
        """,
        // 版 2: Web Push の購読と、VAPID の鍵などの設定
        """
        CREATE TABLE setting (
          key TEXT PRIMARY KEY,
          value TEXT NOT NULL
        );
        CREATE TABLE push_subscription (
          endpoint TEXT PRIMARY KEY,
          p256dh TEXT NOT NULL,
          auth TEXT NOT NULL,
          subject TEXT NOT NULL,
          createdAt INTEGER NOT NULL
        );
        """,
        // 版 3: 送った FAX の枚数と、送れなかった理由
        """
        ALTER TABLE call ADD COLUMN pages INTEGER;
        ALTER TABLE call ADD COLUMN error TEXT;
        """,
    ];

    public static long Version(SqliteConnection c) => c.ExecuteScalar<long>("PRAGMA user_version;");

    /// <summary>
    /// 足りない版を流す。版ごとに 1 つのトランザクションで、途中で落ちたらその版は戻る。
    /// 入れ替えの数秒間は古いプロセスと新しいプロセスが同じファイルを開くので、<c>BEGIN IMMEDIATE</c> で書く権利を取ってから版を読み直す
    /// </summary>
    public static void Run(SqliteConnection c, IReadOnlyList<string> steps)
    {
        while (true)
        {
            using var tx = c.BeginTransaction(deferred: false);
            var current = Version(c);
            if (current >= steps.Count) return;
            using (var cmd = c.CreateCommand())
            {
                // PRAGMA は引数を取れないので、自分で数えた数をそのまま書く
                cmd.CommandText = $"{steps[(int)current]}\nPRAGMA user_version = {current + 1};";
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }
}
