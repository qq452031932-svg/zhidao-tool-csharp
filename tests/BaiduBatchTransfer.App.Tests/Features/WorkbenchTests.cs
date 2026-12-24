using System.IO;
using BaiduBatchTransfer.App.Features.Collect;
using BaiduBatchTransfer.App.Features.Common;
using BaiduBatchTransfer.App.Features.Home;
using BaiduBatchTransfer.App.Features.Jobs;
using BaiduBatchTransfer.App.Features.Statistics;

namespace BaiduBatchTransfer.App.Tests.Features;

public class WorkbenchTests
{
    private static readonly KeywordCounts Empty = new("测试", 0, 0, 0, 0, 0);
    private static CollectionSummary Report(string state, params KeywordCounts[] words) =>
        new(StatisticsJournal.Today, state, words, 0, 0, 0, 0, 0);

    [Fact]
    public void OnlyConfirmedProblemsRequireAction()
    {
        Assert.Equal(1, Workbench.ExpiredCount([ZhidaoAccountState.Expired, ZhidaoAccountState.Unconfirmed,
            ZhidaoAccountState.NeedsReview]));
        Assert.Equal(1, Workbench.InvalidCount([CollectLinkStatus.Invalid, CollectLinkStatus.Undetermined,
            CollectLinkStatus.PasswordProblem, CollectLinkStatus.Checking]));
        Assert.Empty(Workbench.Missed(Report("暂停", Empty)));
        Assert.Empty(Workbench.Missed(Report("中断", Empty)));
        Assert.Empty(Workbench.Missed(Report("完成", Empty, Empty with { Word = "", Found = 1 })));
        Assert.Equal("测试", Assert.Single(Workbench.Missed(Report("完成", Empty))).Word);
    }

    [Fact]
    public void CompletedSelectionDoesNotHideWorkOrProvideItsProgress()
    {
        var done = new WorkspaceBatchItem(Guid.NewGuid(), "已完成", "Completed");
        var paused = new WorkspaceBatchItem(Guid.NewGuid(), "已暂停", "Paused");
        var running = new WorkspaceBatchItem(Guid.NewGuid(), "运行中", "Active");
        Assert.Same(paused, Workbench.CurrentTransfer(done, [done, paused]));
        Assert.Same(running, Workbench.CurrentTransfer(paused, [done, paused, running]));
        Assert.Same(paused, Workbench.CurrentTransfer(paused, [done, paused]));
        Assert.Null(Workbench.CurrentTransfer(done, [done]));
    }

    [Fact]
    public void HistoryDoesNotRedirectAnOldCollectionToTheCurrentLinks()
    {
        var id = Guid.NewGuid();
        var row = Workbench.Collection(id,Report("完成",Empty with { Found=3 }));
        Assert.False(row.HasLiveResults(Guid.NewGuid(),3));
        Assert.False(row.HasLiveResults(id,0));
        Assert.True(row.HasLiveResults(id,3));
        Assert.Empty(Workbench.Latest([row], id));
        Assert.Equal(5,Workbench.Latest(Enumerable.Range(0,8).Select(i=>row with
            { Id=Guid.NewGuid(), When=DateTimeOffset.Now.AddDays(-i) }), null).Count);
    }

    [Fact]
    public void OnlyTerminalBatchesEnterHistoryAndFailuresAreNotCancellations()
    {
        Assert.False(Workbench.Terminal("Paused"));
        Assert.False(Workbench.Terminal("Active"));
        Assert.False(Workbench.Terminal("Queued"));
        Assert.True(Workbench.Terminal("Cancelled"));
        var row=Workbench.Transfer(new WorkspaceBatchItem(Guid.NewGuid(),"练习","Cancelled"),
            new JobResultsSummary(10,10,1,0,5,5,4));
        Assert.Equal(1L,row.Failed);
        Assert.Contains("取消",row.Result);
        Assert.Equal(0,Workbench.Percent(0,0));
        Assert.Equal(100,Workbench.Percent(120,100));
        Assert.Equal(64,Workbench.Percent(128,200));
    }

    [Fact]
    public async Task JournalRestoresRecentSummariesWithoutDuplicatePauses()
    {
        var file=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".db");
        try
        {
            var journal = new StatisticsJournal(file);
            Assert.Empty(await journal.RecentCollectionsAsync(default));
            var id=Guid.NewGuid();
            journal.SaveCollection(id, Report("暂停",Empty));
            journal.SaveCollection(id, Report("完成",Empty));
            var paused = Guid.NewGuid();
            journal.SaveCollection(paused, Report("暂停",Empty with { Found = 12 }));
            var row=Assert.Single(await journal.RecentCollectionsAsync(default));
            Assert.Equal(id,row.Id);
            Assert.Equal("完成",row.Summary.State);
            Assert.Null(row.Summary.FinishedAt);
            var now = DateTimeOffset.Now;
            journal.EndPausedCollection(paused, now);
            journal.EndPausedCollection(id, now);
            var ended = await journal.RecentCollectionsAsync(default);
            Assert.Equal(2,ended.Count);
            Assert.Equal("停止",ended[0].Summary.State);
            Assert.Equal(12,Assert.Single(ended[0].Summary.Words).Found);
            Assert.Equal(now,ended[0].Summary.FinishedAt);
            Assert.Equal("完成",ended[1].Summary.State);
        }
        finally { File.Delete(file); }
    }
}
