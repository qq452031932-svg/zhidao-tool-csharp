using System.IO;
using BaiduBatchTransfer.App.Features.ShareAnalytics;
using BaiduBatchTransfer.App.Features.Statistics;
using BaiduBatchTransfer.App.Services;
using BaiduBatchTransfer.Application.ShareAnalytics;
using BaiduBatchTransfer.Core.Domain;
using BaiduBatchTransfer.Infrastructure.Database;
using SuperPan.Licensing.Client;

namespace BaiduBatchTransfer.App.Tests.Features;

public sealed class StatisticsSyncTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "daily-stats-" + Guid.NewGuid().ToString("N"));
    private readonly Guid a = Guid.NewGuid(), b = Guid.NewGuid();
    private readonly Clock clock = new();
    private readonly FakeService service = new();
    private readonly Gate gate = new();
    private SqliteConnectionFactory Factory => new(Path.Combine(root, "data.db"));
    private StatisticsReader Reader => new(Factory, new StatisticsJournal(Path.Combine(root, "journal.db")));
    private StatisticsSync Sync => new(Reader, service, gate, clock);

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }

    private async Task Seed()
    {
        Directory.CreateDirectory(root);
        var factory = Factory;
        await new DatabaseMigrator(factory, new DatabaseBackupService(factory, root), "1.1.16").MigrateAsync();
        await using var db = await factory.OpenConnectionAsync();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Accounts(Id,BaiduUserId,DisplayName,LoginMethod,Status,DailyCountDateKey,IsEnabled,IsDeleted,EncryptedSession,SortOrder)
            VALUES ($a,'A','甲','test','Active','2026-12-24',1,0,X'01',0),
                   ($b,'B','乙','test','Active','2026-12-24',1,0,X'02',1),
                   ($c,'C','丙','test','Disabled','2026-12-24',0,0,X'03',2),
                   ($d,'D','丁','test','Active','2026-12-24',1,0,NULL,3),
                   ($e,'E','戊','test','Invalid','2026-12-24',1,0,X'04',4),
                   ($f,'F','己','test','Deleted','2026-12-24',0,1,X'05',5);
            INSERT INTO AccountShareSyncState(AccountId,LastSuccessfulSyncAtUtc)
            VALUES ($a,'2026-12-23T15:59:59Z'),($b,'2026-12-23T16:00:00Z');
            INSERT INTO AccountShareRecords(AccountId,ShareId,Title,ShareUrl,SharedAtUtc,Status,IsCurrent,LastSeenAtUtc)
            VALUES ($a,'one','示例','https://pan.baidu.com/s/example','2026-12-20T12:00:00Z','Valid',1,'2026-12-23T15:59:59Z');
            INSERT INTO AccountShareMetricSnapshots(AccountId,ShareId,Metric,DateKey,CapturedAtUtc,HistoricalTotal)
            VALUES ($a,'one','View','2026-12-23','2026-12-23T15:59:59Z',91);
            """;
        cmd.Parameters.AddWithValue("$a", a.ToString("D"));
        cmd.Parameters.AddWithValue("$b", b.ToString("D"));
        foreach (var name in new[] { "$c","$d","$e","$f" })
            cmd.Parameters.AddWithValue(name, Guid.NewGuid().ToString("D"));
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task OncePerBeijingDayAcrossRestartsAndManualAlwaysIncludesAllEligibleAccounts()
    {
        await Seed();
        var progress = new Recorder();
        await Sync.RefreshAsync(false, progress, default);
        Assert.Equal([a], service.Calls);
        Assert.Equal(["正在刷新 1/1 个账号"], progress.Messages);
        await Sync.RefreshAsync(false, null, default);
        Assert.Equal([a], service.Calls);
        progress.Messages.Clear();
        await Sync.RefreshAsync(true, progress, default);
        Assert.Equal([a,a,b], service.Calls);
        Assert.Equal(["正在刷新 1/2 个账号","正在刷新 2/2 个账号"], progress.Messages);
        clock.Now = clock.Now.AddSeconds(1);
        await Sync.RefreshAsync(false, null, default);
        Assert.Equal([a,a,b,a,b], service.Calls);
    }

    [Fact]
    public async Task FailureKeepsOldCountersDoesNotStopOtherAccountsOrExposeRawErrors()
    {
        await Seed();
        service.ThrowFor = a;
        var result = await Sync.RefreshAsync(true, null, default);
        Assert.Equal([a,b], service.Calls);
        Assert.Equal(1, result.Failed);
        Assert.Equal(1, result.Succeeded);
        Assert.Contains("甲", result.Detail);
        Assert.DoesNotContain("raw", result.Detail);
        var report = await Reader.LoadAsync(Sync.Today, Sync.Today, historical:true);
        Assert.Equal(91L, report.Total.Views);
        Assert.Equal(DateTimeOffset.Parse("2026-12-23T15:59:59Z"), report.AccountSyncTimes[a.ToString("D")]);
    }

    [Fact]
    public async Task AutomaticFailureWaitsForManualRetryAndAuthorizationAlwaysPrecedesRemoteWork()
    {
        await Seed();
        gate.Allowed = false;
        Assert.Equal(1, (await Sync.RefreshAsync(false, null, default)).Failed);
        Assert.Empty(service.Calls);
        gate.Allowed = true;
        service.FailFor = a;
        Assert.Equal(1, (await Sync.RefreshAsync(false, null, default)).Failed);
        await Sync.RefreshAsync(false, null, default);
        Assert.Equal([a], service.Calls);
        service.FailFor = null;
        Assert.Equal(2, (await Sync.RefreshAsync(true, null, default)).Succeeded);
        Assert.Equal([a,a,b], service.Calls);
        Assert.All(gate.Operations, op => Assert.Equal(LicenseOperationKind.ShareAnalyticsRefresh, op));
    }

    [Fact]
    public async Task OverlappingAutomaticChecksCannotDuplicateWorkAndCancellationStopsTheQueue()
    {
        await Seed();
        await Task.WhenAll(Sync.RefreshAsync(false, null, default), Sync.RefreshAsync(false, null, default));
        Assert.Equal([a], service.Calls);
        using var cts = new CancellationTokenSource();
        service.OnCall = cts.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Sync.RefreshAsync(true, null, cts.Token));
        Assert.Equal([a,a], service.Calls);
    }

    [Fact]
    public async Task AccountHistoryLoadsOnlyTheLocalSnapshotEvenIfNoSyncTimestampExists()
    {
        using var model = new ShareAnalyticsViewModel(service, new AccountShareAnalyticsProjector(),
            service, clock, service, service, service);
        await model.OpenHistoryAsync(a, "测试");
        Assert.Equal(["first","second"], model.VisibleItems.Select(r => r.ShareId).Order());
        model.SelectMetricCommand.Execute(AccountShareMetric.Download);
        Assert.Equal(2, model.VisibleItems.Count);
        Assert.Empty(service.Calls);
        model.Leave();
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.Parse("2026-12-24T15:59:59Z");
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Recorder : IProgress<string>
    {
        internal List<string> Messages { get; } = [];
        public void Report(string value) => Messages.Add(value);
    }
    private sealed class Gate : ILicenseAuthorizationGate
    {
        public bool Allowed = true;
        public List<LicenseOperationKind> Operations { get; } = [];
        public Task<LicenseGateResult> AuthorizeAsync(LicenseOperationKind operation, CancellationToken cancellationToken)
        {
            lock (Operations) Operations.Add(operation);
            return Task.FromResult(new LicenseGateResult(operation, Allowed, false, "test"));
        }
    }
    private sealed class FakeService : IShareAnalyticsWorkspaceService, IShareLinkLauncher,
        IShareAnalyticsDelay, IShareAnalyticsWorkbookExportService, IResultSaveDialog
    {
        public List<Guid> Calls { get; } = [];
        public Action? OnCall;
        public Guid? ThrowFor, FailFor;
        public Task<AccountShareSyncResult> SyncAsync(Guid accountId, CancellationToken cancellationToken = default)
        {
            lock (Calls) Calls.Add(accountId);
            OnCall?.Invoke();
            if (accountId == ThrowFor) throw new IOException("raw");
            return Task.FromResult(accountId == FailFor
                ? new AccountShareSyncResult(AccountShareSyncDisposition.LoginRequired, "请重新登录。")
                : new AccountShareSyncResult(AccountShareSyncDisposition.Updated, "成功"));
        }
        public Task<AccountShareCachedSnapshot> LoadCachedAsync(Guid accountId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AccountShareCachedSnapshot(accountId, null, new[] { "first", "second" }.Select(id =>
                new AccountShareCachedRecord(id, "同名分享", new Uri("https://pan.baidu.com/s/example"), DateTimeOffset.UtcNow,
                    AccountShareRemoteStatus.Valid, Enum.GetValues<AccountShareMetric>()
                        .Select(metric => new AccountShareMetricHistory(metric, 1)).ToArray())).ToArray()));
        public bool TryOpen(Uri uri, out string safeMessage) => throw new NotSupportedException();
        public Task WaitAsync(TimeSpan delay, CancellationToken token) => throw new NotSupportedException();
        public Task<ShareAnalyticsWorkbookExportResult> ExportAsync(ShareAnalyticsWorkbookExportRequest request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> PickDestinationDirectoryAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
