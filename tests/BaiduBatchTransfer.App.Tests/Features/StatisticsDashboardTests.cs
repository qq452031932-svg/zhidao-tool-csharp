using System.IO;
using BaiduBatchTransfer.App.Features.Collect;
using BaiduBatchTransfer.App.Features.Statistics;
using BaiduBatchTransfer.Infrastructure.Database;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Validation;

namespace BaiduBatchTransfer.App.Tests.Features;

public sealed class StatisticsDashboardTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "stats-test-" + Guid.NewGuid().ToString("N"));
    private readonly DateOnly day = new(2026,12,1);
    private readonly SqliteConnectionFactory factory;
    private readonly StatisticsJournal journal;
    private readonly StatisticsReader reader;
    private readonly Guid session = Guid.NewGuid();
    public StatisticsDashboardTests()
    {
        Directory.CreateDirectory(root);
        factory = new(Path.Combine(root,"db.sqlite"));
        journal = new(Path.Combine(root,"stats.sqlite"));
        reader = new(factory, journal);
    }
    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root,true); }

    private async Task Seed()
    {
        await using var db = await factory.OpenConnectionAsync();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE Accounts (Id,DisplayName,IsDeleted,SortOrder);
            INSERT INTO Accounts VALUES ('a','甲',0,0),('b','乙',0,1),('c','丙',1,2);
            CREATE TABLE BatchJobs (Id,AcceptanceOnly);
            INSERT INTO BatchJobs VALUES (1,0),(2,1);
            CREATE TABLE TransferOperations (CreatedAt,AssignedAccountId,Status,LastErrorCode,BatchJobId);
            INSERT INTO TransferOperations VALUES
             ('2026-11-30T16:00:00+00:00','a','Succeeded',NULL,1),
             ('2026-12-01T15:59:59+00:00','b','Succeeded',NULL,1),
             ('2026-12-01T16:00:00+00:00','a','Succeeded',NULL,1),
             ('2026-12-01','c','Succeeded',NULL,1),('2026-12-01','a','Succeeded',NULL,2),
             ('2026-12-01','a','Paused',NULL,1),('2026-12-01','a','Cancelled',NULL,1),
             ('2026-12-01','b','Failed','InvalidLink',1);
            CREATE TABLE ShareOperations (CreatedAt,AccountId,Status,LastErrorCode,BatchJobId,Id,ResourceItemId,Generation);
            INSERT INTO ShareOperations VALUES
             ('2026-12-01','a','Succeeded',NULL,1,1,1,1),('2026-12-01','b','ReusedExisting',NULL,1,2,1,1);
            CREATE TABLE StandaloneShareOperations (CreatedAt,AccountId,Status,LastErrorCode);
            INSERT INTO StandaloneShareOperations VALUES ('2026-12-01','a','Failed','ExpiredLogin');
            CREATE TABLE ResourceItems (Id, StagedImportRowId);
            INSERT INTO ResourceItems VALUES (1,9);
            CREATE TABLE StagedImportRows (Id,ImportSessionId,SourceRowNumber);
            INSERT INTO StagedImportRows VALUES (9,$sid,2);
            CREATE TABLE BaiduShareResults (ShareOperationId,AccountId,IsCurrent,IsAccepted,Generation,ShareId);
            INSERT INTO BaiduShareResults VALUES (1,'a',1,1,1,'same'),(2,'b',1,1,1,'same'),(2,'b',0,1,1,'old');
            CREATE TABLE AccountShareRecords (AccountId,ShareId,Title,Status,IsCurrent);
            INSERT INTO AccountShareRecords VALUES ('a','same','=1+1','Valid',1),('b','same','标题','Invalid',1),
                ('a','missing','无日值','Valid',1),('a','old','历史','Invalid',0);
            CREATE TABLE AccountShareSyncState (AccountId,LastSuccessfulSyncAtUtc);
            INSERT INTO AccountShareSyncState VALUES ('a','2026-12-01T09:00:00Z');
            CREATE TABLE AccountShareMetricSnapshots (AccountId,ShareId,Metric,DateKey,HistoricalTotal,DailyValue);
            INSERT INTO AccountShareMetricSnapshots VALUES
             ('a','same','View','2026-11-30',20,NULL),('a','same','View','2026-12-01',23,NULL),
             ('b','same','View','2026-12-01',120,11),('a','same','Download','2026-12-01',21,0),
             ('a','same','Transfer','2026-11-30',25,NULL),('a','same','Transfer','2026-12-01',22,NULL),
             ('a','missing','Transfer','2026-11-29',2,NULL),('a','missing','Transfer','2026-12-01',6,NULL);
            """;
        command.Parameters.AddWithValue("$sid",session.ToString("D"));
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task ProductionSchemaSupportsAnEmptyLocalReport()
    {
        await new DatabaseMigrator(factory,new DatabaseBackupService(factory,root),"1.1.16").MigrateAsync();
        journal.BindImport(session,[new(1,"","","","") { Keyword="x" }]);
        var report = await reader.LoadAsync(day,day);
        Assert.Empty(report.Accounts);
        Assert.Null(report.Total.Views);
        Assert.Null(report.Cards.Last().Value);
        Assert.Equal(7,report.BuildTables().Count);
    }

    [Fact]
    public async Task StatisticsOwnsOneShareDetailWithAllAccountsAndNoDuplicateMenu()
    {
        await Seed();
        var report = await reader.LoadAsync(day, day, historical:true);
        var sections = report.BuildTables();
        var detail = Assert.Single(sections, t => t.Title == "分享明细").Table;
        Assert.DoesNotContain(sections, t => t.Title == "资源热度");
        Assert.Equal(3, detail.Rows.Count);
        Assert.Equal(22L, detail.Rows[0]["被转存"]);
        Assert.Equal("甲", detail.Rows[0]["网盘账号"]);
        Assert.Equal("乙", Assert.Single(detail.Select("当前状态 = '失效'"))["网盘账号"]);
        var home = new BaiduBatchTransfer.App.Features.Settings.SoftwareInfo().Features;
        Assert.DoesNotContain(home, f => f.Title == "监控反馈");
        Assert.Contains(home, f => f.Title == "数据统计" && f.Description.Contains("分享"));
    }

    [Fact]
    public async Task FiveDaySharePanelKeepsAccountIdsSeparateAndDistinguishesMissingFromZero()
    {
        await Seed();
        var first = await reader.LoadHistoryAsync("a","same",day);
        var second = await reader.LoadHistoryAsync("b","same",day);
        Assert.Equal(5, first.Length);
        Assert.Equal(3L, first[0].Views);
        Assert.Equal(0L, first[0].Downloads);
        Assert.Null(first[0].Saves);
        Assert.Null(first[1].Views);
        Assert.Equal(11L, second[0].Views);
        Assert.Null(second[0].Downloads);
        Assert.Null((await reader.LoadHistoryAsync("a","missing",day))[0].Saves);
    }

    [Fact]
    public async Task AccountFilterUsesAccountIdentityAcrossIdenticalNamesAndShareIds()
    {
        await Seed();
        await using (var db = await factory.OpenConnectionAsync())
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE Accounts SET DisplayName='甲' WHERE Id='b'";
            await cmd.ExecuteNonQueryAsync();
        }
        var report = await reader.LoadAsync(day, day, historical:true);
        Assert.Equal(["全部账号", "甲", "甲（2）"], report.AccountChoices().Select(a => a.Name));
        Assert.Equal(report.Synced, report.AccountSyncTimes["a"]);
        Assert.False(report.AccountSyncTimes.ContainsKey("b"));
        var section = report.BuildTables().Single(t => t.Title == StatisticsSection.ShareDetails);
        Assert.Equal(3, section.ForAccount("",null,null).Count);
        Assert.Equal(2, section.ForAccount("",null,"a").Count);
        Assert.Empty(section.ForAccount("标题",null,"a").Cast<System.Data.DataRowView>());
        var filtered = section.ForAccount("标题","失效","b");
        Assert.Single(filtered.Cast<System.Data.DataRowView>());
        Assert.Equal(("b","same"),section.ShareKeys[filtered[0].Row]);
        Assert.Equal(6, filtered.ToTable().Columns.Count);
    }

    [Fact]
    public async Task SortingAndFilteringPreserveAccountAndLinkIdentityWithoutExportingUrls()
    {
        await Seed();
        await using (var db = await factory.OpenConnectionAsync())
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                ALTER TABLE AccountShareRecords ADD COLUMN ShareUrl TEXT;
                UPDATE AccountShareRecords SET ShareUrl='https://pan.baidu.com/s/'||AccountId||ShareId;
                UPDATE Accounts SET DisplayName='同名';
                UPDATE AccountShareRecords SET Title='同一标题';
                """;
            await cmd.ExecuteNonQueryAsync();
        }
        var report = await reader.LoadAsync(day, day, historical:true);
        Assert.False(report.Missed);
        var section = report.BuildTables().Single(t => t.Title == StatisticsSection.ShareDetails);
        var data = StatisticsSection.FilterShares(section.Table, "同一", null);
        data.Sort = "浏览 DESC";
        var key = section.ShareKeys[data[0].Row];
        Assert.Equal(("b","same"), key);
        Assert.Equal("/s/bsame", (await reader.ResolveCurrentShareAsync(key.AccountId,key.ShareId))!.AbsolutePath);
        Assert.Null(await reader.ResolveCurrentShareAsync("a","old"));
        Assert.Null(await reader.ResolveCurrentShareAsync("b","missing"));
        Assert.Equal(6,data.ToTable().Columns.Count);
        using var book = SpreadsheetDocument.Open(StatisticsWorkbook.Write(root,report,[section]),false);
        Assert.All(book.WorkbookPart!.WorksheetParts, p => Assert.DoesNotContain("pan.baidu.com",p.Worksheet!.InnerText));
    }

    [Fact]
    public async Task ShareFilterMatchesLiteralTitlesAndExportsOnlyTheVisibleRows()
    {
        await Seed();
        var report = await reader.LoadAsync(day, day, historical:true);
        var table = report.BuildTables().Single(t => t.Title == StatisticsSection.ShareDetails).Table;
        table.Rows.Add("a%[x]'*","乙","失效",55L,9L,4L);
        var filtered = StatisticsSection.FilterShares(table, " A%[x]'* ", "失效");
        Assert.Single(filtered.Cast<System.Data.DataRowView>());
        Assert.Empty(StatisticsSection.FilterShares(table, "%[x]", "有效").Cast<System.Data.DataRowView>());
        filtered = StatisticsSection.FilterShares(table, "", "失效");
        filtered.Sort = "浏览 DESC";
        Assert.Equal(2, filtered.Count);
        var frozen = filtered.ToTable(StatisticsSection.ShareDetails);
        Assert.Equal(120L, frozen.Rows[0]["浏览"]);
        using var book = SpreadsheetDocument.Open(StatisticsWorkbook.Write(root,report,
            [new StatisticsSection(frozen,"筛选结果")],detailsOnly:true), false);
        Assert.Empty(new OpenXmlValidator().Validate(book));
        var sheet = Assert.Single(book.WorkbookPart!.WorksheetParts).Worksheet!;
        Assert.Equal(4, sheet.Descendants<Row>().Count());
        Assert.DoesNotContain("=1+1",sheet.InnerText);
        Assert.Contains("a%[x]'*",sheet.InnerText);
        Assert.Equal(4,table.Rows.Count);
    }

    [Fact]
    public async Task DateBoundaryReplicationCancelledAndReusedRemainDistinct()
    {
        await Seed();
        var report = await reader.LoadAsync(day,day);
        Assert.Equal(2,report.Total.TransferOk);
        Assert.Equal(5,report.Total.Transfer);
        Assert.Equal(Measures.Rate(2,1),report.Total.TransferRate);
        Assert.Equal(2,report.Total.ShareOk);
        Assert.Equal(1,report.Total.Reused);
        Assert.Equal(1,report.Total.ShareFailed);
        Assert.Equal(1,report.InvalidShares);
        Assert.Equal(2,report.Errors.Count);
        Assert.Equal(2,report.Accounts.Count);
    }

    [Fact]
    public async Task HistoricalModeUsesOnlyLatestCounterForEachCurrentShare()
    {
        await Seed();
        var result = await reader.LoadAsync(day, day.AddDays(1), historical:true);
        Assert.Equal(3,result.Total.TransferOk);
        Assert.Equal(143,result.Total.Views);
        Assert.Equal(28,result.Total.Saves);
        Assert.Equal(20,result.Days["2026-11-30"].Views);
        Assert.Equal(143,result.Days["2026-12-01"].Views);
        Assert.Equal("历史明细",result.BuildTables().Last().Title);
    }

    [Fact]
    public async Task AdjacentTotalsOnlyAndDirectZeroIsNotMissing()
    {
        await Seed();
        var result = await reader.LoadAsync(day,day);
        Assert.Equal(14,result.Total.Views);
        Assert.Equal(3,result.Accounts["a"].Views);
        Assert.Equal(0,result.Total.Downloads);
        Assert.Null(result.Total.Saves);
        Assert.Null(result.Accounts["b"].Downloads);
        Assert.Equal(1,result.TrafficDays);
        Assert.Equal(3,result.Resources.Count);
        var next = await reader.LoadAsync(day.AddDays(1),day.AddDays(1));
        Assert.Null(next.Total.Views);
        Assert.Equal(0,next.TrafficDays);
    }

    [Fact]
    public async Task ResumeReplacesSnapshotAndSourceFollowsSelectedWorkbookOrder()
    {
        await Seed();
        var task = new CollectPausedTask("precise",["甲","乙"],0,0,2,true,DateTimeOffset.UtcNow) { StatisticsDay = day };
        var first = new CollectedRow(31,"标题","omitted","private","source") { Keyword = "乙" };
        var done = new CollectOutcome(1,false,new Dictionary<string,int> { ["duplicates"]=3 });
        journal.SaveCollection(task.StatisticsId,CollectionSummary.Capture(task,[first],done with { Paused=true }));
        first.ApplyCheck(new(CollectLinkStatus.Accessible,""),DateTimeOffset.UtcNow);
        journal.SaveCollection(task.StatisticsId,CollectionSummary.Capture(task,[first],done));
        journal.BindImport(session,[first]);
        var report = await reader.LoadAsync(day,day);
        Assert.False(report.Missed);
        Assert.Equal(1,report.Runs);
        Assert.Equal(1,report.Total.Collected);
        Assert.Equal(1,report.Total.Valid);
        Assert.Equal(3,report.Duplicates);
        Assert.Equal(1,report.NoResults);
        Assert.Equal(2,report.Keywords["乙"].ShareOk);
        Assert.Equal(14,report.Keywords["乙"].Views);
        Assert.Null(report.Keywords["甲"].Views);
        Assert.DoesNotContain("private",System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(root,"stats.sqlite"))));
    }

    [Fact]
    public async Task ExclusionApprovalIsIdempotentAndCopiesAccumulate()
    {
        await Seed();
        var id = Guid.NewGuid();
        journal.RecordExclusion(id,2,512);
        journal.RecordExclusion(id,2,512);
        journal.RecordCopies(new(2,1,0));
        journal.RecordCopies(new(0,2,1));
        var report = await reader.LoadAsync(StatisticsJournal.Today,StatisticsJournal.Today);
        Assert.Equal(2,report.Excluded);
        Assert.Equal(512,report.SavedBytes);
        Assert.Equal(2,report.Copied);
        Assert.Equal(3,report.CopySkipped);
        Assert.Equal(1,report.CopyFailed);
    }

    [Fact]
    public async Task ExportUsesNumericCellsAndNoFormulas()
    {
        await Seed();
        var report = await reader.LoadAsync(day,day);
        using var book = SpreadsheetDocument.Open(StatisticsWorkbook.Write(root,report,report.BuildTables()),false);
        Assert.Empty(new OpenXmlValidator().Validate(book));
        Assert.Equal(8,book.WorkbookPart!.WorksheetParts.Count());
        var cells = book.WorkbookPart.WorksheetParts.SelectMany(s => s.Worksheet!.Descendants<Cell>()).ToArray();
        Assert.DoesNotContain(cells,c => c.CellFormula != null);
        Assert.Contains(cells,c => c.DataType?.Value == CellValues.Number && c.CellValue?.Text == "14");
    }

    [Fact]
    public void InvalidIntervalsAndUnknownKeywordAreNotTreatedAsMisses()
    {
        Assert.Throws<ArgumentException>(() => new StatisticsReport(day,day.AddDays(-1)));
        Assert.Throws<ArgumentException>(() => new StatisticsReport(day,day.AddDays(366)));
        var data = new StatisticsReport(day,day);
        data.AddCollection(new(day,"完成",[new("甲",0,0,0,0,0),new("",2,0,0,0,0)],0,0,0,0,0));
        Assert.Equal(0,data.NoResults);
        Assert.Equal(2,data.Total.Collected);
        Assert.Equal("—",Measures.Rate(0,0));
    }
}
