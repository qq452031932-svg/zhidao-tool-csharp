using System.IO;
using BaiduBatchTransfer.App.Features.Jobs;
using BaiduBatchTransfer.App.Features.Promotions;
using BaiduBatchTransfer.Application.Jobs;
using BaiduBatchTransfer.Core.Domain;

namespace BaiduBatchTransfer.App.Tests.Features;

public sealed class AdInsertionViewModelTests
{
    private static WizardAccountOption Account(string name) => new(Guid.NewGuid(),name,"Active",true,false,null,null,
        0,0,0,0,0,0,0,0,0,BatchAccountSelectionDecision.Selected);
    private static readonly PromotionItem FileA = new("7", "/素材/介绍.txt", false, "hash", 123);
    private static readonly PromotionItem FileB = new("9", "/素材/试听.pdf", false);
    private static readonly PromotionItem Target = new("1", "/绘画课程", true);

    [Fact]
    public void LibrarySurvivesRestartAndKeepsOwnersSeparateButAutoResets()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            var a = Account("A");
            var b = Account("B");
            var vm = new AdInsertionViewModel(path, null) { Mode = 3, Enabled = true, Depth = 1, ChildrenOnly = true };
            vm.ReplaceAccounts([a,b]);
            vm.AddFiles([FileA, FileA]);
            var row = Assert.Single(vm.Assets);
            row.Keywords = "课程";
            row.Group = "绘画";
            Assert.Throws<InvalidOperationException>(() => vm.BuildPlans([a.AccountId,b.AccountId]));
            vm.Account = b;
            Assert.Empty(vm.Assets);
            vm.AddFiles([FileB]);
            Assert.Throws<ArgumentException>(() => vm.BuildPlans([b.AccountId]));
            vm.Assets[0].Keywords = "试听";
            vm.Save();
            var restored = new AdInsertionViewModel(path, null);
            restored.ReplaceAccounts([a,b]);
            var plans = restored.BuildPlans([a.AccountId,b.AccountId]);
            Assert.Equal(FileA, plans[0].Assets.Single().File);
            Assert.Equal(FileB, plans[1].Assets.Single().File);
            Assert.Equal("绘画", plans[0].Assets.Single().Group);
            Assert.Equal(3, plans[1].Mode);
            Assert.True(restored.ChildrenOnly);
            Assert.False(restored.Enabled);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SelectionChangesRevokePreviewAndExampleCannotExecute()
    {
        var vm = new AdInsertionViewModel(null, null);
        var a = Account("A");
        vm.ReplaceAccounts([a]);
        vm.AddFiles([FileA, FileB]);
        var plan = vm.BuildPlans([a.AccountId]).Single();
        Assert.Single(plan.Assets);
        vm.SetTargets([Target]);
        vm.ShowPreview(plan, [new(Target,FileA,"待插入")]);
        Assert.True(vm.CanExecute);
        vm.Assets[1].Group = "考试";
        vm.ChooseGroup(vm.Assets[1]);
        Assert.False(vm.CanExecute);
        Assert.Empty(vm.Rows);
        Assert.Equal(FileB, vm.BuildPlans([a.AccountId])[0].Assets[0].File);
        vm.ShowPreview(null, [new(Target,FileA,"待插入")]);
        Assert.False(vm.CanExecute);
        Assert.Throws<InvalidOperationException>(() => vm.TakePreview());
    }

    private sealed class Drive : IPromotionDrive
    {
        public Task<IReadOnlyList<PromotionItem>> ListAsync(string directory, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<PromotionItem>>([Target, new("22", "/旧课程", true), new("33", "/音频.mp3", false)]);
        public Task CopyAsync(PromotionItem file, PromotionItem target, CancellationToken token) => throw new NotSupportedException();
    }

    [Fact]
    public async Task AutomaticTargetsOnlyContainFoldersFromReceiptAndMissingIdsBlockAllWrites()
    {
        var drive = new Drive();
        var results = await PromotionServices.ResolveTransferredFoldersAsync(drive, "/",
            new([new("1","绘画课程"),new("33","音频.mp3")]), default);
        Assert.Equal(Target, Assert.Single(results));
        Assert.Empty(await PromotionServices.ResolveTransferredFoldersAsync(drive, "/",new([new("33","音频.mp3")]),default));
        await Assert.ThrowsAsync<InvalidDataException>(() => PromotionServices.ResolveTransferredFoldersAsync(
            drive, "/",new([new("88","绘画课程")]),default));
    }
}
