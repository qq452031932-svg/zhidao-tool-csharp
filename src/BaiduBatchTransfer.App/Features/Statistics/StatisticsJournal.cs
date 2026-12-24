using System.IO;
using System.Text.Json;
using BaiduBatchTransfer.App.Features.Collect;
using BaiduBatchTransfer.App.Services;
using BaiduBatchTransfer.Application.Scheduling;
using Microsoft.Data.Sqlite;

namespace BaiduBatchTransfer.App.Features.Statistics;

public sealed record KeywordCounts(string Word, int Found, int Valid, int Invalid, int Password, int Unknown);
public sealed record CollectionSummary(DateOnly Day, string State, KeywordCounts[] Words,
    int Duplicates, int NoLink, int NoPassword, int Dead, int Empty)
{
    // 老记录只有日期。重新检查链接只改检测结果，不把旧任务挪到今天。
    public DateTimeOffset? FinishedAt { get; init; }

    public static CollectionSummary Capture(CollectPausedTask task, IEnumerable<CollectedRow> items, CollectOutcome outcome)
    {
        var requested = task.Keywords.ToHashSet(StringComparer.Ordinal);
        var byWord = items.ToLookup(x => requested.Contains(x.Keyword) ? x.Keyword : "");
        if (byWord.Contains("")) requested.Add("");
        var counts = requested.Select(word =>
        {
            var rows = byWord[word].ToArray();
            int Count(CollectLinkStatus status) => rows.Count(x => x.LinkStatus == status);
            return new KeywordCounts(word, rows.Length, Count(CollectLinkStatus.Accessible), Count(CollectLinkStatus.Invalid),
                Count(CollectLinkStatus.PasswordProblem), Count(CollectLinkStatus.Undetermined));
        }).ToArray();
        int Metric(string key) => outcome.Stats.GetValueOrDefault(key);
        return new(task.StatisticsDay, outcome.Failed ? "中断" : outcome.Paused ? "暂停" : outcome.Stopped ? "停止" : "完成",
            counts, Metric("duplicates"), Metric("no_link"), Metric("no_pwd"), Metric("dead"), Metric("detail_empty"));
    }
}

// 独立的本机统计库。采集侧只保留关键词、汇总、导入批次与行号，不存链接、密码、用户账号或会话。
public sealed class StatisticsJournal(string file, IRunLog? log = null)
{
    public static DateOnly Today => DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).DateTime);
    private readonly object gate = new();
    private Task pending = Task.CompletedTask;
    private volatile bool missed;
    public bool Missed => missed;
    public Task FlushAsync() { lock (gate) return pending; }

    private SqliteConnection Open(bool readOnly)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file, Pooling = false, DefaultTimeout = 5,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate
        }.ToString());
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    private Task Enqueue(Action<SqliteConnection,SqliteTransaction> write, Action? onFailure = null)
    {
        lock (gate)
        {
            pending = pending.ContinueWith(_ =>
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    using var db = Open(false);
                    using var tx = db.BeginTransaction();
                    using var schema = db.CreateCommand();
                    schema.Transaction = tx;
                    schema.CommandText = """
                        CREATE TABLE IF NOT EXISTS Collections(Id TEXT PRIMARY KEY, Day TEXT NOT NULL, Payload TEXT NOT NULL);
                        CREATE TABLE IF NOT EXISTS Origins(Session TEXT NOT NULL, Number INTEGER NOT NULL, Word TEXT NOT NULL,
                            PRIMARY KEY(Session, Number));
                        CREATE TABLE IF NOT EXISTS Filters(Batch TEXT PRIMARY KEY, Day TEXT NOT NULL, Excluded INTEGER NOT NULL, Bytes INTEGER NOT NULL);
                        CREATE TABLE IF NOT EXISTS Copies(Day TEXT PRIMARY KEY, Copied INTEGER NOT NULL, Skipped INTEGER NOT NULL, Failed INTEGER NOT NULL);
                        CREATE TABLE IF NOT EXISTS DailySync(LocalId TEXT PRIMARY KEY, Day INTEGER NOT NULL);
                        """;
                    schema.ExecuteNonQuery();
                    write(db, tx);
                    tx.Commit();
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    onFailure?.Invoke();
                    missed = true;
                    log?.Write("数据统计", "本机统计写入失败，统计可能不完整。业务任务照常运行。");
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return pending;
        }
    }

    // 只记录本机内部标识和尝试日期。重启、失败或同时开两个窗口都不重复发起自动同步。
    internal async Task<bool> ClaimDailySyncAsync(Guid localId, DateOnly day)
    {
        var changed = -1;
        await Enqueue((db, tx) =>
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO DailySync(LocalId,Day) VALUES($id,$day)
                ON CONFLICT(LocalId) DO UPDATE SET Day=excluded.Day WHERE DailySync.Day<excluded.Day
                """;
            cmd.Parameters.AddWithValue("$id", localId.ToString("D"));
            cmd.Parameters.AddWithValue("$day", day.DayNumber);
            changed = cmd.ExecuteNonQuery();
        }, () => changed = -1).ConfigureAwait(false);
        if (changed < 0) throw new IOException("无法保存自动同步日期。");
        return changed == 1;
    }
    public void SaveCollection(Guid id, CollectionSummary summary) => Enqueue((db, tx) =>
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR REPLACE INTO Collections VALUES($id,$day,$payload)";
        cmd.Parameters.AddWithValue("$id", id.ToString("D"));
        cmd.Parameters.AddWithValue("$day", summary.Day.ToString("yyyy-MM-dd"));
        cmd.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(summary));
        cmd.ExecuteNonQuery();
    });

    // 重启后主动结束暂停任务时，列表尚未从断点重建，必须保留原有的采集数量。
    internal void EndPausedCollection(Guid id, DateTimeOffset endedAt) => Enqueue((db, tx) =>
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT Payload FROM Collections WHERE Id=$id";
        cmd.Parameters.AddWithValue("$id", id.ToString("D"));
        if (cmd.ExecuteScalar() is not string json ||
            JsonSerializer.Deserialize<CollectionSummary>(json) is not { State: "暂停" } previous) return;
        cmd.CommandText = "INSERT OR REPLACE INTO Collections SELECT Id, Day, $payload FROM Collections WHERE Id=$id";
        cmd.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(previous with { State = "停止", FinishedAt = endedAt }));
        cmd.ExecuteNonQuery();
    });

    internal async Task<IReadOnlyList<(Guid Id, CollectionSummary Summary)>> RecentCollectionsAsync(CancellationToken token)
    {
        await FlushAsync().WaitAsync(token).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            var result = new List<(Guid, CollectionSummary)>();
            if (!File.Exists(file)) return result;
            using var db = Open(true);
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT Id, Payload FROM Collections ORDER BY rowid DESC";
            using var reader = cmd.ExecuteReader();
            while (result.Count < 6 && reader.Read())
            {
                token.ThrowIfCancellationRequested();
                var summary = JsonSerializer.Deserialize<CollectionSummary>(reader.GetString(1));
                if (summary is { State: not "暂停", Words: not null } && Guid.TryParse(reader.GetString(0), out var id))
                    result.Add((id, summary));
            }
            return result;
        }, token).ConfigureAwait(false);
    }

    public void BindImport(Guid session, IReadOnlyList<CollectedRow> rows)
    {
        var words = rows.Select(x => x.Keyword).ToArray();
        if (words.All(string.IsNullOrWhiteSpace)) return;
        Enqueue((db, tx) =>
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR REPLACE INTO Origins VALUES($session,$n,$word)";
            cmd.Parameters.AddWithValue("$session", session.ToString("D"));
            var n = cmd.Parameters.Add("$n", SqliteType.Integer);
            var word = cmd.Parameters.Add("$word", SqliteType.Text);
            for (int i = 0; i < words.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(words[i])) continue;
                n.Value = i + 2; // 工作簿第 1 行为表头，使用这次实际送出的行序。
                word.Value = words[i];
                cmd.ExecuteNonQuery();
            }
        });
    }

    public void RecordExclusion(Guid batch, int excluded, long bytes)
    {
        var day = Today;
        Enqueue((db, tx) =>
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR IGNORE INTO Filters VALUES($batch,$day,$n,$bytes)";
            cmd.Parameters.AddWithValue("$batch", batch.ToString("D"));
            cmd.Parameters.AddWithValue("$day", day.ToString("yyyy-MM-dd"));
            cmd.Parameters.AddWithValue("$n", excluded);
            cmd.Parameters.AddWithValue("$bytes", bytes);
            cmd.ExecuteNonQuery();
        });
    }
    public void RecordCopies(InsertionSummary summary)
    {
        var day = Today;
        Enqueue((db, tx) =>
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO Copies VALUES($day,$ok,$skip,$bad)
                ON CONFLICT(Day) DO UPDATE SET Copied=Copied+$ok,Skipped=Skipped+$skip,Failed=Failed+$bad
                """;
            cmd.Parameters.AddWithValue("$day", day.ToString("yyyy-MM-dd"));
            cmd.Parameters.AddWithValue("$ok", summary.Copied);
            cmd.Parameters.AddWithValue("$skip", summary.Skipped);
            cmd.Parameters.AddWithValue("$bad", summary.Failed);
            cmd.ExecuteNonQuery();
        });
    }

    internal void Read(StatisticsReport report, Dictionary<(string,int),string> origins)
    {
        if (!File.Exists(file)) return;
        using var db = Open(true);
        using var tx = db.BeginTransaction(deferred:true);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$a", report.From.ToString("yyyy-MM-dd"));
        cmd.Parameters.AddWithValue("$b", report.To.ToString("yyyy-MM-dd"));
        cmd.CommandText = """
            SELECT Payload FROM Collections WHERE Day BETWEEN $a AND $b;
            SELECT sum(Excluded),sum(Bytes) FROM Filters WHERE Day BETWEEN $a AND $b;
            SELECT sum(Copied),sum(Skipped),sum(Failed) FROM Copies WHERE Day BETWEEN $a AND $b;
            SELECT Session, Number, Word FROM Origins;
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read()) report.AddCollection(JsonSerializer.Deserialize<CollectionSummary>(r.GetString(0))!);
        r.NextResult();
        if (r.Read() && !r.IsDBNull(0)) { report.Excluded = r.GetInt64(0); report.SavedBytes = r.GetInt64(1); }
        r.NextResult();
        if (r.Read() && !r.IsDBNull(0)) { report.Copied = r.GetInt64(0); report.CopySkipped = r.GetInt64(1); report.CopyFailed = r.GetInt64(2); }
        r.NextResult();
        while (r.Read()) origins[(r.GetString(0), r.GetInt32(1))] = r.GetString(2);
    }
}
