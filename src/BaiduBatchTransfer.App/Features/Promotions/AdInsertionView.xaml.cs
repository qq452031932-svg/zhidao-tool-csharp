using System.IO;
using System.Windows;
using System.Windows.Controls;
using BaiduBatchTransfer.Application.Scheduling;
using BaiduBatchTransfer.Core.Domain;

namespace BaiduBatchTransfer.App.Features.Promotions;

public partial class AdInsertionView : UserControl
{
    private readonly AdInsertionViewModel vm;
    private CancellationTokenSource? active;
    public AdInsertionView(AdInsertionViewModel model)
    {
        InitializeComponent();
        DataContext = vm = model;
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        try { vm.Save(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { vm.Status = "本地保存失败，请检查数据目录。"; }
    }
    private void SelectGroup(object sender, RoutedEventArgs e)
    {
        if (Library.SelectedItem is AssetRow row) vm.ChooseGroup(row);
        else vm.Status = "先选中素材行，再点「只选同组」。留空的分组视为同一组。";
    }
    private void Remove(object sender, RoutedEventArgs e)
    {
        if (Library.SelectedItem is AssetRow row) vm.Remove(row);
        else vm.Status = "请选中要移出素材库的那一行。";
    }
    private void Cancel(object sender, RoutedEventArgs e) => active?.Cancel();
    private async Task RunAsync(Func<WizardSelection,CancellationToken,Task> operation)
    {
        if (active is not null) return;
        if (vm.Account is not { } owner || vm.Service is not { } service)
        {
            vm.Status = "请先在账号管理登录可用的网盘账号。";
            return;
        }
        using var cts = active = new CancellationTokenSource();
        vm.Busy = true;
        try
        {
            await operation(new(owner.AccountId, owner.DisplayName, service), cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            vm.Status = "已停止后续操作。已发出的复制请求请到网盘核对。";
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            vm.Status = e switch
            {
                InvalidDataException or InvalidOperationException or ArgumentException
                    when e.Message.StartsWith("请", StringComparison.Ordinal)
                      || e.Message.StartsWith("选中的素材", StringComparison.Ordinal)
                      || e.Message.StartsWith("目标超过", StringComparison.Ordinal)
                      || e.Message.StartsWith("关键词最多", StringComparison.Ordinal)
                      || e.Message.StartsWith("网盘账号发生变化", StringComparison.Ordinal) => e.Message,
                _ => "无法完成操作，请检查网盘登录、网络及文件状态。"
            };
        }
        finally
        {
            active = null;
            vm.Busy = false;
        }
    }
    private sealed record WizardSelection(Guid Owner, string Name, PromotionServices Service);
    private void VerifyOwner(Guid id)
    {
        if (vm.Account?.AccountId != id) throw new InvalidOperationException("网盘账号发生变化，请重试。");
    }
    private async void PickFiles(object sender, RoutedEventArgs e) => await PickAsync(false);
    private async void PickFolders(object sender, RoutedEventArgs e) => await PickAsync(true);
    private Task PickAsync(bool folders) => RunAsync(async (selection, token) =>
    {
        vm.Status = "正在打开所选账号的网盘…";
        var drive = await selection.Service.OpenAsync(selection.Owner, token);
        token.ThrowIfCancellationRequested();
        VerifyOwner(selection.Owner);
        if (!IsVisible) return;
        var picker = new DrivePicker(drive, folders, selection.Name) { Owner = Window.GetWindow(this) };
        if (picker.ShowDialog() != true) { vm.Status = "已取消选择。"; return; }
        VerifyOwner(selection.Owner);
        if (folders) vm.SetTargets(picker.Items);
        else vm.AddFiles(picker.Items);
        vm.Status = folders ? $"选中 {picker.Items.Length} 个目录，请先预览。" : "已更新素材库，点击保存可在下次启动时恢复。";
    });
    private async void Preview(object sender, RoutedEventArgs e) => await RunAsync(async (selection, token) =>
    {
        vm.ClearPreview();
        var plan = vm.BuildPlans([selection.Owner]).Single();
        if (vm.Targets.Count == 0) throw new InvalidOperationException("请先选择手动插入的目标目录。");
        vm.Status = "正在读取目标目录，不会写入文件…";
        var drive = await selection.Service.OpenAsync(selection.Owner, token);
        var rows = await PromotionEngine.ScanAsync(drive, plan, vm.Targets, token);
        token.ThrowIfCancellationRequested();
        VerifyOwner(selection.Owner);
        vm.ShowPreview(plan, rows);
    });
    private async void Execute(object sender, RoutedEventArgs e)
    {
        if (!vm.CanExecute || vm.Account is null) return;
        var rows = vm.Rows.ToArray();
        var ready = rows.Where(r => r.Ready).ToArray();
        if (MessageBox.Show(Window.GetWindow(this),
            $"网盘账号　{vm.Account.DisplayName}\n将向预览中的 {ready.Select(r => r.Destination).Distinct().Count()} 个目录复制 {ready.Length} 份文件。\n" +
            "操作会写入网盘，已有同名文件将跳过。确认按本次预览执行吗？", "确认手动插入",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await RunAsync(async (selection, token) =>
        {
            var plan = vm.TakePreview();
            VerifyOwner(plan.AccountId);
            vm.Status = "正在核对素材和目标…";
            var drive = await selection.Service.OpenAsync(plan.AccountId, token);
            VerifyOwner(plan.AccountId);
            var summary = await PromotionEngine.ApplyAsync(drive, rows, (i, updated) =>
                Dispatcher.Invoke(() =>
                {
                    if (vm.Account?.AccountId != selection.Owner || vm.Rows.Count != rows.Length)
                    {
                        active?.Cancel();
                        return;
                    }
                    vm.Rows[i] = updated;
                    vm.Status = $"正在处理 {i + 1} / {rows.Length}　{updated.State}";
                }), token, selection.Service.RecordCopies);
            vm.Status = summary.ToString();
            selection.Service.Record("手动插入 · " + summary);
        });
    }

    private sealed class ExampleDrive : IPromotionDrive
    {
        public Task<IReadOnlyList<PromotionItem>> ListAsync(string directory, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<PromotionItem>>(directory == "/示例/摄影课程"
                ? [new("9", directory + "/课程说明.pdf", false)] : []);
        public Task CopyAsync(PromotionItem file, PromotionItem target, CancellationToken token) =>
            throw new NotSupportedException();
    }
    private async void Example(object sender, RoutedEventArgs e)
    {
        var plan = new PromotionPlan(Guid.NewGuid(), PromotionPlan.ByKeyword, 0, false,
            [new(new("5", "/素材/课程说明.pdf", false), "课程", "课程组")], Guid.NewGuid());
        var rows = await PromotionEngine.ScanAsync(new ExampleDrive(), plan,
            [new("1", "/示例/绘画课程", true), new("2", "/示例/摄影课程", true), new("3", "/示例/音乐合集", true)], default);
        vm.ShowPreview(null, rows);
    }
}
