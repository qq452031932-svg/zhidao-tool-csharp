using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BaiduBatchTransfer.App.Features.Imports;
using BaiduBatchTransfer.App.Features.Jobs;

namespace BaiduBatchTransfer.App.Features.Transfers;

public partial class TransferWorkspaceView : UserControl
{
    public TransferWorkspaceView(TransferWorkspaceViewModel viewModel)
    {
        InitializeComponent();
        _ = new TransferPasteInputAutoHeight(this, BulkPasteInput);
        DataContext = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        ResultsHost.Content = new JobResultsView(viewModel.RunPanel.Results);
        var scroll = new WorkspaceLogAutoScroll(this, TransferLogsList, viewModel.Logs);
        AutoScrollLogs.Checked += (_, _) => scroll.SetEnabled(true);
        AutoScrollLogs.Unchecked += (_, _) => scroll.SetEnabled(false);
        ShowResultsButton.Click += (_, _) => viewModel.SelectedDataTabIndex = TransferWorkspaceViewModel.ResultsTabIndex;
        ShowPendingButton.Click += (_, _) => viewModel.SelectedDataTabIndex = TransferWorkspaceViewModel.PendingLinksTabIndex;
        PasteLinksButton.Click += (_, _) =>
        {
            if (viewModel.IsPasteEditorOpen)
            {
                BulkPasteInput.Focus();
                return;
            }
            viewModel.IsPasteEditorOpen = true;
            BulkPasteInput.Focus();
            // 仅在用户点「粘贴链接」后读取剪贴板。编辑内容未提交时，收起再打开也不会被覆盖。
            if (!string.IsNullOrWhiteSpace(BulkPasteInput.Text)) return;
            try { BulkPasteInput.Paste(); }
            catch (System.Runtime.InteropServices.ExternalException) { /* 可继续手动输入 */ }
        };
        CancelPasteButton.Click += (_, _) => viewModel.IsPasteEditorOpen = false;
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key != System.Windows.Input.Key.Escape) return;
            if (ExpandLogs.IsChecked == true) ExpandLogs.IsChecked = false;
            else if (viewModel.IsPasteEditorOpen) viewModel.IsPasteEditorOpen = false;
            else return;
            args.Handled = true;
        };
        PendingRowContextMenu.Attach(PendingLinksGrid, viewModel.Import);
    }
}

/// <summary>
/// 待处理列表的右键菜单针对鼠标指着的行：指着已选中的行时保留整组选择（批量删除），
/// 指着未选中的行时改为只选它，指在空白处则不弹菜单，免得删除落到之前选中的别的行上。
/// </summary>
internal static class PendingRowContextMenu
{
    public static void Attach(DataGrid grid, ImportViewModel model)
    {
        Attach(grid, model.SetSelectedRows);
        model.RestoreIssueSelection += () =>
        {
            grid.UnselectAll();
            if (model.Rows.Count == 0 || model.SelectedIssueCount == 0) return;
            if (model.Rows.All(row => model.IsIssueSelected(row.RowId)))
                grid.SelectAll();
            else
                foreach (var row in model.Rows)
                    if (model.IsIssueSelected(row.RowId)) grid.SelectedItems.Add(row);
        };
    }

    public static void Attach(DataGrid grid, Action<IEnumerable<ImportPreviewRow>>? selectionChanged = null)
    {
        if (selectionChanged is not null)
            grid.SelectionChanged += (_, _) => selectionChanged(grid.SelectedItems.OfType<ImportPreviewRow>().ToArray());
        grid.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (RowUnder(e.OriginalSource) is { } row && !row.IsSelected) grid.SelectedItem = row.Item;
        };
        grid.ContextMenuOpening += (_, e) =>
        {
            if (RowUnder(e.OriginalSource) is null) e.Handled = true;
        };
    }

    internal static DataGridRow? RowUnder(object? source)
    {
        for (var current = source as DependencyObject; current is not null; current = Parent(current))
            if (current is DataGridRow row) return row;
        return null;
    }

    private static DependencyObject? Parent(DependencyObject element) =>
        element is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
            ? System.Windows.Media.VisualTreeHelper.GetParent(element)
            : LogicalTreeHelper.GetParent(element);
}

internal sealed class TransferPasteInputAutoHeight
{
    private readonly TextBox input;
    private bool subscribed;
    private DispatcherOperation? pendingMeasure;

    public TransferPasteInputAutoHeight(FrameworkElement owner, TextBox input)
    {
        this.input = input;
        owner.Loaded += OnLoaded;
        owner.Unloaded += OnUnloaded;
        if (owner.IsLoaded) OnLoaded(owner, new RoutedEventArgs());
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (subscribed || input.Dispatcher.HasShutdownStarted || input.Dispatcher.HasShutdownFinished) return;
        subscribed = true;
        input.TextChanged += OnTextChanged;
        input.SizeChanged += OnSizeChanged;
        input.Dispatcher.ShutdownStarted += OnDispatcherShutdownStarted;
        ScheduleMeasure();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => StopMeasuring();

    private void OnDispatcherShutdownStarted(object? sender, EventArgs e) => StopMeasuring();

    private void StopMeasuring()
    {
        if (!subscribed) return;
        subscribed = false;
        input.TextChanged -= OnTextChanged;
        input.SizeChanged -= OnSizeChanged;
        input.Dispatcher.ShutdownStarted -= OnDispatcherShutdownStarted;
        pendingMeasure?.Abort();
        pendingMeasure = null;
    }

    private void OnTextChanged(object sender, TextChangedEventArgs e) => ScheduleMeasure();

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 高度改变可能使滚动条出现或消失，进而改变可用换行宽度。
        ScheduleMeasure();
    }

    private void ScheduleMeasure()
    {
        if (!subscribed || input.Dispatcher.HasShutdownStarted || input.Dispatcher.HasShutdownFinished ||
            pendingMeasure?.Status == DispatcherOperationStatus.Pending) return;
        try
        {
            pendingMeasure = input.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                pendingMeasure = null;
                if (!subscribed || input.Dispatcher.HasShutdownStarted || input.Dispatcher.HasShutdownFinished) return;

                // TextBox 的布局行数包含实际宽度引起的自动换行。
                input.UpdateLayout();
                var minLines = input.MinLines > 0 ? input.MinLines : 2;
                var maxLines = input.MaxLines >= minLines ? input.MaxLines : Math.Max(minLines, 8);
                var lines = Math.Clamp(input.LineCount, minLines, maxLines);
                var lineHeight = input.FontFamily.LineSpacing * input.FontSize;
                var height = Math.Ceiling(lines * lineHeight + input.Padding.Top + input.Padding.Bottom +
                    input.BorderThickness.Top + input.BorderThickness.Bottom);
                if (double.IsNaN(input.Height) || Math.Abs(input.Height - height) > 0.5)
                    input.SetCurrentValue(FrameworkElement.HeightProperty, height);
            }));
        }
        catch (InvalidOperationException)
        {
            // 关闭窗口时调度器可能已停止接收测量工作。
        }
    }
}

internal sealed class WorkspaceLogAutoScroll
{
    private readonly ListBox list;
    private readonly INotifyCollectionChanged logs;
    private bool subscribed;
    private DispatcherOperation? pendingScroll;
    private bool enabled = true;

    public void SetEnabled(bool value)
    {
        enabled = value;
        if (enabled) ScheduleScrollToLatest();
    }

    public WorkspaceLogAutoScroll(UserControl owner, ListBox list, INotifyCollectionChanged logs)
    {
        this.list = list;
        this.logs = logs;
        owner.Loaded += OnLoaded;
        owner.Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (subscribed) return;
        subscribed = true;
        logs.CollectionChanged += OnLogsChanged;
        list.IsVisibleChanged += OnListIsVisibleChanged;
        if (list.IsVisible) ScheduleScrollToLatest();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!subscribed) return;
        logs.CollectionChanged -= OnLogsChanged;
        list.IsVisibleChanged -= OnListIsVisibleChanged;
        subscribed = false;
        pendingScroll?.Abort();
        pendingScroll = null;
    }

    private void OnLogsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add) ScheduleScrollToLatest();
    }

    private void OnListIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (list.IsVisible && list.Items.Count > 0) ScheduleScrollToLatest();
    }

    private void ScheduleScrollToLatest()
    {
        if (!enabled || !subscribed || list.Items.Count == 0 ||
            list.Dispatcher.HasShutdownStarted || list.Dispatcher.HasShutdownFinished ||
            (!list.IsVisible && PresentationSource.FromVisual(list) is not null)) return;
        if (pendingScroll?.Status == DispatcherOperationStatus.Pending) return;
        try
        {
            pendingScroll = list.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                pendingScroll = null;
                if (!enabled || !subscribed || list.Items.Count == 0 ||
                    list.Dispatcher.HasShutdownStarted || list.Dispatcher.HasShutdownFinished ||
                    (!list.IsVisible && PresentationSource.FromVisual(list) is not null)) return;
                try
                {
                    list.ScrollIntoView(list.Items[list.Items.Count - 1]);
                }
                catch (Exception)
                {
                    // 日志展示不应因布局或滚动失败而中断任务。
                }
            }));
        }
        catch (InvalidOperationException)
        {
            // 窗口关闭期间，调度器可能已停止接收工作。
        }
    }
}
