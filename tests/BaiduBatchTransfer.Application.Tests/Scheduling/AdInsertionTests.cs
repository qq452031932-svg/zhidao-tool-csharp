using System.Collections.Immutable;
using BaiduBatchTransfer.Application.Scheduling;
using BaiduBatchTransfer.Core.Domain;

namespace BaiduBatchTransfer.Application.Tests.Scheduling;

public sealed class AdInsertionTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly PromotionItem Pdf = new("1", "/资料库/说明.pdf", false, "a", 10);
    private static readonly PromotionItem Txt = new("2", "/资料库/小说.txt", false, "b", 10);
    private static readonly PromotionItem Folder = new("3", "/已保存/小说", true);
    private static readonly PromotionItem Child = new("4", "/已保存/小说/番外", true);
    private static PromotionPlan Plan(int mode = 0, int depth = 0) => new(Owner, mode, depth, false,
        [new(Pdf, "课程", "学习"), new(Txt, "小说，阅读", "阅读")], Guid.NewGuid());

    [Fact]
    public async Task PreviewIsReadOnlyAndApplyIsIdempotent()
    {
        var drive = new Drive();
        var plan = await PromotionEngine.ScanAsync(drive, Plan(1, 1), [Folder], default);
        Assert.Equal(4, plan.Count);
        Assert.Empty(drive.Copies);
        var first = await PromotionEngine.ApplyAsync(drive, plan, null, default);
        Assert.Equal(4, first.Copied);
        Assert.Equal(0, first.Failed);
        var again = await PromotionEngine.ApplyAsync(drive, plan, null, default);
        Assert.Equal(4, again.Skipped);
        Assert.Equal(4, drive.Copies.Count);
    }

    [Fact]
    public async Task DuplicateContentAcrossDifferentFileNamesIsVisibleInPreview()
    {
        var drive = new Drive();
        var plan = Plan(1) with { Assets = [new(Pdf, "", ""), new(Txt with { ContentTag = Pdf.ContentTag }, "", "")] };
        var rows = await PromotionEngine.ScanAsync(drive, plan, [Folder], default);
        Assert.Equal(Pdf, Assert.Single(rows, r => r.Ready).Source);
        Assert.Contains("素材内容重复", rows[1].State);
        Assert.Empty(drive.Copies);
    }

    [Fact]
    public async Task KeywordMatchingAndDepthAreIndependent()
    {
        var drive = new Drive();
        var plan = await PromotionEngine.ScanAsync(drive, Plan(3, 1), [Folder], default);
        Assert.Equal(Txt, Assert.Single(plan, x => x.Ready).Source);
        Assert.Contains(plan, p => !p.Ready && p.Folder == Child);
        var sub = await PromotionEngine.ScanAsync(drive, Plan(0, 1) with { ChildrenOnly = true }, [Folder], default);
        Assert.Equal(Child, Assert.Single(sub).Folder);
        Assert.Equal(Pdf, sub[0].Source);
    }

    [Fact]
    public async Task RandomSelectionIsStableAcrossRetries()
    {
        var plan = Plan(2);
        var one = await PromotionEngine.ScanAsync(new Drive(), plan, [Folder], default);
        var two = await PromotionEngine.ScanAsync(new Drive(), plan, [Folder], default);
        Assert.Equal(Assert.Single(one).Source, Assert.Single(two).Source);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangedFileOrReplacedDirectoryStopsCopy(bool replaceSource)
    {
        var drive = new Drive();
        var plan = await PromotionEngine.ScanAsync(drive, Plan(), [Folder], default);
        if (replaceSource) drive.Items[0] = Pdf with { ContentTag = "replaced" };
        else drive.Items[2] = Folder with { Id = "other" };
        var outcome = await PromotionEngine.ApplyAsync(drive, plan, null, default);
        Assert.Equal(1, outcome.Failed);
        Assert.Empty(drive.Copies);
    }

    [Fact]
    public async Task DuplicatesAreNeverOverwritten()
    {
        var drive = new Drive();
        drive.Items.Add(new("6", Folder.Path + "/" + Pdf.Name, false, "different", 10));
        var row = Assert.Single(await PromotionEngine.ScanAsync(drive, Plan(), [Folder], default));
        Assert.False(row.Ready);
        Assert.Contains("同名", row.State);
        Assert.Empty(drive.Copies);
    }

    [Fact]
    public async Task CancellationRecordsConfirmedCopiesOnceAndRetrySkipsThem()
    {
        var drive = new Drive();
        var plan = Plan(PromotionPlan.All);
        using var stop = new CancellationTokenSource();
        var totals = new List<InsertionSummary>();
        var first = await PromotionEngine.ScanAsync(drive, plan, [Folder], default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PromotionEngine.ApplyAsync(drive, first, (_, _) => stop.Cancel(), stop.Token, totals.Add));
        Assert.Equal(new InsertionSummary(1, 0, 0), Assert.Single(totals));
        var retry = await PromotionEngine.ScanAsync(drive, plan, [Folder], default);
        await PromotionEngine.ApplyAsync(drive, retry, null, default, totals.Add);
        Assert.Equal(2, totals.Count);
        Assert.Equal(2, totals.Sum(x => x.Copied));
        Assert.Equal(1, totals.Sum(x => x.Skipped));
        Assert.Equal(2, drive.Copies.Distinct().Count());
    }

    [Fact]
    public async Task CancelBeforeConfirmPerformsNoWrites()
    {
        var drive = new Drive();
        var rows = await PromotionEngine.ScanAsync(drive, Plan(), [Folder], default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PromotionEngine.ApplyAsync(drive, rows, null, new CancellationToken(true)));
        Assert.Empty(drive.Copies);
    }

    private sealed class Drive : IPromotionDrive
    {
        public List<PromotionItem> Items { get; } = [Pdf, Txt, Folder, Child];
        public List<string> Copies { get; } = [];
        public Task<IReadOnlyList<PromotionItem>> ListAsync(string directory, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<PromotionItem>>(Items.Where(x => x.Parent == directory).ToArray());
        public Task CopyAsync(PromotionItem file, PromotionItem target, CancellationToken token)
        {
            Copies.Add(target.Path + "/" + file.Name);
            Items.Add(file with { Id = Guid.NewGuid().ToString(), Path = Copies[^1] });
            return Task.CompletedTask;
        }
    }
}
