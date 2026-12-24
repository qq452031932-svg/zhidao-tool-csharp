using System.Globalization;
using BaiduBatchTransfer.Infrastructure.Database;
using Microsoft.Data.Sqlite;

namespace BaiduBatchTransfer.App.Features.Statistics;

public sealed class StatisticsReader(SqliteConnectionFactory factory, StatisticsJournal journal)
{
    // 只查同步所需的本机标识和时间，不加载会话内容或整张分享表。
    internal async Task<List<SyncAccount>> SyncAccountsAsync(CancellationToken token)
    {
        await using var db = await factory.OpenConnectionAsync(token).ConfigureAwait(false);
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT a.Id,a.DisplayName,s.LastSuccessfulSyncAtUtc
            FROM Accounts a LEFT JOIN AccountShareSyncState s ON s.AccountId=a.Id
            WHERE a.IsDeleted=0 AND a.IsEnabled=1 AND a.Status='Active'
              AND a.RemovalState='None' AND length(a.EncryptedSession)>0
            ORDER BY a.SortOrder,a.Id
            """;
        var accounts = new List<SyncAccount>();
        using var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await rows.ReadAsync(token).ConfigureAwait(false))
        {
            if (!Guid.TryParse(rows.GetString(0), out var id) || id == Guid.Empty) continue;
            accounts.Add(new(id, rows.GetString(1), rows.IsDBNull(2) ? null :
                DateTimeOffset.Parse(rows.GetString(2), CultureInfo.InvariantCulture)));
        }
        return accounts;
    }

    internal Task<bool> ClaimDailySyncAsync(Guid localId, DateOnly day) => journal.ClaimDailySyncAsync(localId, day);

    // 单条明细只查询所选账号与分享，避免为一行读完整个账号的快照。
    internal Task<Measures[]> LoadHistoryAsync(string accountId, string shareId, DateOnly today,
        CancellationToken token = default) => Task.Run(async () =>
    {
        var days = Enumerable.Range(0, 5).Select(n => today.AddDays(-n)).ToArray();
        var rows = days.Select(day => new Measures(day.ToString("MM-dd", CultureInfo.InvariantCulture))).ToArray();
        await using var db = await factory.OpenConnectionAsync(token).ConfigureAwait(false);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT d.DateKey,d.Metric,coalesce(d.DailyValue,
                CASE WHEN d.HistoricalTotal>=p.HistoricalTotal THEN d.HistoricalTotal-p.HistoricalTotal END)
            FROM AccountShareMetricSnapshots d JOIN Accounts a ON a.Id=d.AccountId AND a.IsDeleted=0
            LEFT JOIN AccountShareMetricSnapshots p ON p.AccountId=d.AccountId AND p.ShareId=d.ShareId
                AND p.Metric=d.Metric AND p.DateKey=date(d.DateKey,'-1 day') AND d.DailyValue IS NULL
            WHERE d.AccountId=$account AND d.ShareId=$share AND d.DateKey BETWEEN $first AND $last
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$share", shareId);
        cmd.Parameters.AddWithValue("$first", days[^1].ToString("yyyy-MM-dd",CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$last", today.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture));
        using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            if (reader.IsDBNull(2)) continue;
            var day = DateOnly.ParseExact(reader.GetString(0),"yyyy-MM-dd",CultureInfo.InvariantCulture);
            rows[today.DayNumber - day.DayNumber].Traffic(reader.GetString(1), reader.GetInt64(2));
        }
        return rows;
    }, token);

    internal Task<Uri?> ResolveCurrentShareAsync(string accountId, string shareId) => Task.Run(async () =>
    {
        await using var db = await factory.OpenConnectionAsync().ConfigureAwait(false);
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT s.ShareUrl FROM AccountShareRecords s
            JOIN Accounts a ON s.AccountId=a.Id AND a.IsDeleted=0
            WHERE s.AccountId=$account AND s.ShareId=$share AND s.IsCurrent=1
            """;
        command.Parameters.AddWithValue("$account", accountId);
        command.Parameters.AddWithValue("$share", shareId);
        var address = await command.ExecuteScalarAsync().ConfigureAwait(false) as string;
        return Uri.TryCreate(address, UriKind.Absolute, out var uri) ? uri : null;
    });

    public async Task<StatisticsReport> LoadAsync(DateOnly from, DateOnly to, CancellationToken token = default, bool historical = false)
    {
        var report = new StatisticsReport(from, to, historical);
        await journal.FlushAsync().WaitAsync(token).ConfigureAwait(false);
        await Task.Run(async () =>
        {
            var origins = new Dictionary<(string,int),string>();
            report.Missed = journal.Missed;
            try { journal.Read(report, origins); }
            catch (Exception e) when (e is not OutOfMemoryException) { report.Missed = true; }
            token.ThrowIfCancellationRequested();
            await using var db = await factory.OpenConnectionAsync(token).ConfigureAwait(false);
            using var tx = db.BeginTransaction(deferred:true);
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandTimeout = 20;
            cmd.Parameters.AddWithValue("$from", report.From.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$to", to.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture));
            void Query(string sql, Action<SqliteDataReader> row)
            {
                token.ThrowIfCancellationRequested();
                cmd.CommandText = sql;
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) { token.ThrowIfCancellationRequested(); row(reader); }
            }
            Query("SELECT Id,DisplayName FROM Accounts WHERE IsDeleted=0 ORDER BY SortOrder,Id", r =>
                report.Accounts[r.GetString(0)] = new(r.GetString(1)));
            Query("SELECT AccountId,LastSuccessfulSyncAtUtc FROM AccountShareSyncState s JOIN Accounts a ON a.Id=s.AccountId WHERE a.IsDeleted=0 AND LastSuccessfulSyncAtUtc IS NOT NULL",
                r =>
                {
                    var synced = DateTimeOffset.Parse(r.GetString(1),CultureInfo.InvariantCulture);
                    report.AccountSyncTimes[r.GetString(0)] = synced;
                    if (report.Synced is null || report.Synced < synced) report.Synced = synced;
                });

            // 按操作创建日归属，一个账号复制一次算一次。直接按操作表计数，不与多日流量表联结。
            Query("""
                WITH activity(day,owner,kind,state,code) AS (
                  SELECT date(t.CreatedAt,'+8 hours'),t.AssignedAccountId,0,t.Status,t.LastErrorCode
                  FROM TransferOperations t JOIN BatchJobs b ON b.Id=t.BatchJobId WHERE b.AcceptanceOnly=0
                  UNION ALL
                  SELECT date(s.CreatedAt,'+8 hours'),s.AccountId,1,s.Status,s.LastErrorCode
                  FROM ShareOperations s JOIN BatchJobs b ON b.Id=s.BatchJobId WHERE b.AcceptanceOnly=0
                  UNION ALL
                  SELECT date(CreatedAt,'+8 hours'),AccountId,1,Status,LastErrorCode FROM StandaloneShareOperations
                )
                SELECT day,owner,kind,state,coalesce(code,'未记录'),count(*) FROM activity
                WHERE day BETWEEN $from AND $to GROUP BY day,owner,kind,state,code
                """, r =>
            {
                if (!report.Accounts.TryGetValue(r.GetString(1), out var a)) return;
                var isShare = r.GetInt32(2) == 1;
                var state = r.GetString(3);
                var count = r.GetInt64(5);
                a.Operation(isShare, state, count);
                report.Total.Operation(isShare, state, count);
                report.Day(r.GetString(0)).Operation(isShare, state, count);
                if (state == "Failed")
                {
                    var code = r.GetString(4);
                    if (code.Length > 80 || code.Any(c => !char.IsLetterOrDigit(c) && c is not ('_' or '-' or '.'))) code = "未记录";
                    var k = (isShare ? "分享" : "转存",code);
                    report.Errors[k] = report.Errors.GetValueOrDefault(k) + count;
                }
            });

            // 同一分享出现多个来源时不猜测，也不把它的一份流量分配给多个词。
            var byShare = new Dictionary<(string,string),string?>();
            if (origins.Count > 0)
                Query("""
                    SELECT s.AccountId,s.Id,st.ImportSessionId,st.SourceRowNumber,
                           date(s.CreatedAt,'+8 hours'),br.ShareId
                    FROM ShareOperations s JOIN BatchJobs b ON b.Id=s.BatchJobId
                    JOIN ResourceItems item ON item.Id=s.ResourceItemId
                    LEFT JOIN StagedImportRows st ON st.Id=item.StagedImportRowId
                    LEFT JOIN BaiduShareResults br ON br.ShareOperationId=s.Id AND br.AccountId=s.AccountId
                      AND br.IsCurrent=1 AND br.IsAccepted=1 AND br.Generation=s.Generation
                    WHERE b.AcceptanceOnly=0 AND s.Status IN ('Succeeded','ReusedExisting')
                    """, r =>
                {
                    var owner = r.GetString(0);
                    if (!report.Accounts.ContainsKey(owner)) return;
                    var word = r.IsDBNull(2) ? null : origins.GetValueOrDefault((r.GetString(2),r.GetInt32(3)));
                    if (word is not null && !r.IsDBNull(4) && (historical || report.Days.ContainsKey(r.GetString(4)))) report.Word(word).ShareOk++;
                    if (r.IsDBNull(5)) return;
                    var key = (owner,r.GetString(5));
                    byShare[key] = !byShare.TryGetValue(key,out var previous) || word == previous ? word : null;
                });
            Query("""
                SELECT AccountId, ShareId, Title, Status FROM AccountShareRecords WHERE IsCurrent=1
                """, r =>
            {
                var key = (r.GetString(0), r.GetString(1));
                if (!report.Accounts.ContainsKey(key.Item1)) return;
                var invalid = r.GetString(3) == "Invalid";
                report.Monitored++;
                if (invalid) report.InvalidShares++;
                report.Resources[key] = new(r.GetString(2));
                report.ResourceOwners[key.Item1 + "/" + key.Item2] = invalid ? "失效" : "有效";
            });
            // 历史趋势显示各次同步的累计值。总览与排行按当前分享各取最后一份，不把快照直接累加。
            if (historical)
                Query("""
                    SELECT d.DateKey,d.Metric,sum(d.HistoricalTotal) FROM AccountShareMetricSnapshots d
                    JOIN Accounts a ON a.Id=d.AccountId AND a.IsDeleted=0
                    WHERE d.HistoricalTotal IS NOT NULL GROUP BY d.DateKey,d.Metric
                    """, r => report.Day(r.GetString(0)).Traffic(r.GetString(1), r.GetInt64(2)));
            // 区间内严格使用相邻两日的累计值之差，回落或断档保留未知。已有的直接日值优先。
            Query(historical ? """
                WITH latest AS (
                    SELECT d.AccountId,d.ShareId,d.Metric,d.DateKey,d.HistoricalTotal,a.Title,
                        row_number() OVER(PARTITION BY d.AccountId,d.ShareId,d.Metric ORDER BY d.DateKey DESC) AS seq
                    FROM AccountShareMetricSnapshots d
                    JOIN AccountShareRecords a ON a.AccountId=d.AccountId AND a.ShareId=d.ShareId AND a.IsCurrent=1
                    WHERE d.HistoricalTotal IS NOT NULL
                )
                SELECT AccountId,ShareId,Metric,DateKey,HistoricalTotal,Title FROM latest WHERE seq=1
                """ : """
                SELECT d.AccountId,d.ShareId,d.Metric,d.DateKey,coalesce(d.DailyValue,
                    CASE WHEN d.HistoricalTotal>=p.HistoricalTotal THEN d.HistoricalTotal-p.HistoricalTotal END),
                    a.Title
                FROM AccountShareMetricSnapshots d
                JOIN AccountShareRecords a ON a.AccountId=d.AccountId AND a.ShareId=d.ShareId
                LEFT JOIN AccountShareMetricSnapshots p ON p.AccountId=d.AccountId AND p.ShareId=d.ShareId
                    AND p.Metric=d.Metric AND p.DateKey=date(d.DateKey,'-1 day') AND d.DailyValue IS NULL
                WHERE d.DateKey BETWEEN $from AND $to
                """, r =>
            {
                if (r.IsDBNull(4)) return;
                var key = (r.GetString(0),r.GetString(1));
                if (!report.Accounts.TryGetValue(key.Item1, out var a)) return;
                if (!report.Resources.TryGetValue(key,out var resource))
                {
                    report.Resources[key] = resource = new(r.GetString(5));
                    report.ResourceOwners[key.Item1 + "/" + key.Item2] = "历史";
                }
                var metric = r.GetString(2);
                var n = r.GetInt64(4);
                report.Total.Traffic(metric,n);
                if (!historical) report.Day(r.GetString(3)).Traffic(metric,n);
                a.Traffic(metric,n);
                resource.Traffic(metric,n);
                if (byShare.GetValueOrDefault(key) is { } word) report.Word(word).Traffic(metric,n);
            });
            report.TrafficDays = report.Days.Values.Count(d => d.Views != null || d.Downloads != null || d.Saves != null);
            report.Unattributed = report.Total.ShareOk - report.Keywords.Values.Sum(w => w.ShareOk);
        }, token).ConfigureAwait(false);
        return report;
    }
}
