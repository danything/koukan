namespace Koukan.Data;

/// <summary>着信 1 件 (call の行)。時刻は UNIX ミリ秒</summary>
public sealed class Call
{
    /// <summary>着信か送った FAX の id (koukan が作る Guid)</summary>
    public string Id { get; set; } = "";
    public string Number { get; set; } = "";
    public string Name { get; set; } = "";
    public long StartedAt { get; set; }
    public long? EndedAt { get; set; }
    /// <summary>出た内線 (201 など)</summary>
    public string? AnsweredBy { get; set; }
    /// <summary><see cref="Outcomes"/> のどれか</summary>
    public string Outcome { get; set; } = Outcomes.Ringing;
    /// <summary>留守電の WAV か FAX の TIFF の、SPOOL_DIR から見た場所 (voicemail/&lt;id&gt;.wav など)</summary>
    public string? File { get; set; }
    /// <summary>送った FAX の枚数 (送れた分)</summary>
    public int? Pages { get; set; }
    /// <summary>FAX を送れなかった理由</summary>
    public string? Error { get; set; }
    /// <summary>留守電と受けた FAX を文字にしたもの (行は \n で区切る)。まだなら null、できなかったら空の文字列</summary>
    public string? Transcript { get; set; }
}

public static class Outcomes
{
    public const string Ringing = "ringing";
    public const string Answered = "answered";
    /// <summary>誰も出ず、留守電も残さずに切れた</summary>
    public const string Missed = "missed";
    public const string Voicemail = "voicemail";
    /// <summary>FAX を受けている</summary>
    public const string FaxReceiving = "fax-receiving";
    public const string Fax = "fax";
    /// <summary>FAX を受けようとしたが、ファイルが残らなかった</summary>
    public const string FaxFailed = "fax-failed";

    // ここからは送る FAX。Number は宛先、File は送った PDF
    public const string FaxSending = "fax-sending";
    public const string FaxSent = "fax-sent";
    public const string FaxBusy = "fax-busy";
    public const string FaxSendFailed = "fax-send-failed";
}

/// <summary>着信の履歴 (call の表)</summary>
public sealed class CallLog(Db db)
{
    public void Start(string id, string number, string name, long at)
    {
        using var c = db.Open();
        c.Execute("INSERT OR IGNORE INTO call (id, number, name, startedAt, outcome) VALUES (@id, @number, @name, @at, @outcome)",
            new { id, number, name, at, outcome = Outcomes.Ringing });
    }

    public void Answer(string id, string by)
    {
        using var c = db.Open();
        c.Execute("UPDATE call SET outcome = @outcome, answeredBy = @by WHERE id = @id", new { id, by, outcome = Outcomes.Answered });
    }

    public void SetOutcome(string id, string outcome)
    {
        using var c = db.Open();
        c.Execute("UPDATE call SET outcome = @outcome WHERE id = @id", new { id, outcome });
    }

    /// <summary>
    /// 切れた。結果 (<paramref name="outcome"/>) も同じ 1 文で書く (間の状態を画面に見せない)。
    /// 結果を渡さなければ、まだ鳴っていた着信は missed にし、ほかはそのまま
    /// </summary>
    public void End(string id, long at, string? outcome = null, string? file = null)
    {
        using var c = db.Open();
        c.Execute("""
            UPDATE call SET endedAt = coalesce(endedAt, @at),
              outcome = coalesce(@outcome, CASE outcome WHEN @ringing THEN @missed ELSE outcome END),
              file = coalesce(@file, file)
            WHERE id = @id
            """,
            new { id, at, outcome, file, ringing = Outcomes.Ringing, missed = Outcomes.Missed });
    }

    public Call? Get(string id)
    {
        using var c = db.Open();
        return c.Query<Call>("SELECT * FROM call WHERE id = @id", Sql.Args(new { id })).SingleOrDefault();
    }

    /// <summary>FAX を送り始めた</summary>
    public void StartFax(string id, string number, string file, long at)
    {
        using var c = db.Open();
        c.Execute("INSERT INTO call (id, number, name, startedAt, outcome, file) VALUES (@id, @number, '', @at, @outcome, @file)",
            new { id, number, at, file, outcome = Outcomes.FaxSending });
    }

    /// <summary>送る FAX の結果。もう決まっていれば変えない</summary>
    public void FinishFax(string id, string outcome, int? pages, string? error, long at)
    {
        using var c = db.Open();
        c.Execute("UPDATE call SET outcome = @outcome, pages = @pages, error = @error, endedAt = @at WHERE id = @id AND outcome = @sending",
            new { id, outcome, pages, error, at, sending = Outcomes.FaxSending });
    }

    /// <summary>途中で koukan が止まった着信と FAX を閉じる (起動のとき)。鳴っていたものは不在、受けていた・送っていた FAX は失敗にする</summary>
    public void CloseUnfinished(long at)
    {
        using var c = db.Open();
        c.Execute("""
            UPDATE call SET endedAt = @at,
              error = CASE outcome WHEN @sending THEN @error ELSE error END,
              outcome = CASE outcome WHEN @sending THEN @sendFailed WHEN @receiving THEN @failed WHEN @ringing THEN @missed ELSE outcome END
            WHERE endedAt IS NULL
            """,
            new
            {
                at,
                error = "送っている途中で koukan が止まりました",
                sending = Outcomes.FaxSending,
                sendFailed = Outcomes.FaxSendFailed,
                receiving = Outcomes.FaxReceiving,
                failed = Outcomes.FaxFailed,
                ringing = Outcomes.Ringing,
                missed = Outcomes.Missed,
            });
    }

    public void SetTranscript(string id, string transcript)
    {
        using var c = db.Open();
        c.Execute("UPDATE call SET transcript = @transcript WHERE id = @id", new { id, transcript });
    }

    /// <summary>まだ文字にしていない留守電と受けた FAX。新しい順</summary>
    public List<Call> ListUntranscribed()
    {
        using var c = db.Open();
        return c.Query<Call>("SELECT * FROM call WHERE outcome IN (@voicemail, @fax) AND file IS NOT NULL AND transcript IS NULL ORDER BY startedAt DESC",
            Sql.Args(new { voicemail = Outcomes.Voicemail, fax = Outcomes.Fax }));
    }

    /// <summary>受けた FAX と送った FAX。新しい順</summary>
    public List<Call> ListFax(int limit = 200)
    {
        using var c = db.Open();
        return c.Query<Call>("SELECT * FROM call WHERE outcome IN (@fax, @sending, @sent, @busy, @failed) ORDER BY startedAt DESC LIMIT @limit",
            Sql.Args(new { fax = Outcomes.Fax, sending = Outcomes.FaxSending, sent = Outcomes.FaxSent, busy = Outcomes.FaxBusy, failed = Outcomes.FaxSendFailed, limit }));
    }

    /// <summary>新しい順</summary>
    public List<Call> List(int limit = 200, string? outcome = null)
    {
        using var c = db.Open();
        return c.Query<Call>("SELECT * FROM call WHERE @outcome IS NULL OR outcome = @outcome ORDER BY startedAt DESC LIMIT @limit", Sql.Args(new { outcome, limit }));
    }
}
