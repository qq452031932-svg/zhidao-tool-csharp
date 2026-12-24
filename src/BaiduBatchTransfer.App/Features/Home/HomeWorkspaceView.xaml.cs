using System.Windows;
using System.Windows.Controls;

namespace BaiduBatchTransfer.App.Features.Home;

public partial class HomeWorkspaceView : UserControl
{
    public HomeWorkspaceView() => InitializeComponent();

    public HomeWorkspaceView(HomeWorkspaceViewModel viewModel) : this() =>
        DataContext = viewModel ?? throw new ArgumentNullException(nameof(viewModel));

    private HomeWorkspaceViewModel Model => (HomeWorkspaceViewModel)DataContext;
    private void OnLoaded(object sender, RoutedEventArgs e) => (DataContext as HomeWorkspaceViewModel)?.Attach();
    private void OnUnloaded(object sender, RoutedEventArgs e) => (DataContext as HomeWorkspaceViewModel)?.Detach();

    private void Navigate(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string name } && Enum.TryParse<HomeTarget>(name, out var target))
            Model.Navigate(target);
    }

    private async void OpenTransfer(object sender, RoutedEventArgs e)
    {
        var model = Model;
        if (!model.CanOpenTransfer || model.CurrentTransfer is not { } batch) return;
        // 只在用户明确选择这项任务后切换，避免把操作发给正在查看的历史批次。
        await model.Panel.ActivateBatchAsync(batch.BatchJobId);
        if (IsLoaded && model.Panel.SelectedBatch?.BatchJobId == batch.BatchJobId)
            model.Navigate(HomeTarget.Transfer);
    }

    private void Issue(object sender, RoutedEventArgs e)
    {
        switch (((Button)sender).Tag)
        {
            case "Failed":
                if (Model.FailureBatch is { } failure) Details(failure, true);
                break;
            case "Missed":
                if (Model.LastCollection is { } record) Details(record, true);
                break;
            default: Navigate(sender, e); break;
        }
    }

    private void ShowRecord(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: WorkbenchRecord record }) return;
        if (record.HasLiveResults(Model.Collect.CurrentTask?.StatisticsId, Model.Collect.Resources.Count))
            Model.Navigate(HomeTarget.Collect);
        else Details(record, false);
    }

    // 在单独的只读窗口中查看历史，避免切换当前转存批次而中断其进度刷新。
    private void Details(WorkbenchRecord record, bool issuesOnly)
    {
        var window = new WorkbenchDetails(record, Model.Workflow, issuesOnly) { Owner = Window.GetWindow(this) };
        window.ShowDialog();
    }
}