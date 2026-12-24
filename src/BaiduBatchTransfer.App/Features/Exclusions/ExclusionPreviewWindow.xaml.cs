using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using BaiduBatchTransfer.Core.Domain;

namespace BaiduBatchTransfer.App.Features.Exclusions;

public partial class ExclusionPreviewWindow : Window
{
    private readonly ObservableCollection<FileScanRow> rows = [];
    private readonly CancellationTokenSource stop = new();
    private FileScanResult? result;
    private int excluded, kept;
    private bool closed;

    public ExclusionPreviewWindow(FileExclusionPreviewService service, Guid importId,
        Guid accountId, FileExclusionRules rules, CancellationToken lifetime)
    {
        InitializeComponent();
        List.ItemsSource = rows;
        Loaded += async (_, _) =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, lifetime);
            try
            {
                var progress = new Progress<FileScanProgress>(update =>
                {
                    if (closed) return;
                    foreach (var row in update.Rows)
                    {
                        rows.Add(row);
                        if (row.Status == "排除") excluded++;
                        if (row.Status == "保留") kept++;
                    }
                    if (result is null) Summary.Text = $"已扫描 {update.Scanned} 条链接    保留 {kept} 项    排除 {excluded} 项";
                });
                var scan = await service.ScanAsync(importId, accountId, rules, progress, linked.Token);
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                if (closed || linked.IsCancellationRequested) return;
                result = scan;
                Busy.Visibility = Visibility.Collapsed;
                Summary.Text = $"可转存 {scan.Included} 条链接    跳过 {scan.Skipped.Count} 条    保留 {kept} 项    排除 {excluded} 项    约省 {FileDecision.FormatSize(scan.SavedBytes)}";
                Hint.Text = (scan.Errors > 0 ? $"有 {scan.Errors} 条链接未读全，本批将跳过。 " : "") +
                    (scan.Flattened ? "部分目录内有排除项，保留项将直接转存到目标目录，不保留这些目录的外层结构。 " : "") +
                    (scan.Included == 0 ? "没有可转存内容，请取消并检查规则或链接。" :
                        "整目录跳过不计入节省容量。之后还会进行批次确认。");
                if (scan.Flattened || scan.Errors > 0) AcceptChanges.Visibility = Visibility.Visible;
                Refresh();
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { if (!closed) Close(); }
            catch (Exception ex)
            {
                if (closed) return;
                Summary.Text = "预览中止，未创建转存任务。";
                Busy.Visibility = Visibility.Collapsed;
                Hint.Text = ex is InvalidOperationException &&
                    (ex.Message.StartsWith("请先登录", StringComparison.Ordinal) || ex.Message.StartsWith("预览超过", StringComparison.Ordinal))
                    ? ex.Message : "无法读取完整清单，请检查账号和导入记录后再试。";
            }
        };
        Closed += (_, _) => { closed = true; stop.Cancel(); stop.Dispose(); };
    }
    public FileScanResult? Confirmed => DialogResult == true ? result : null;
    private void Refresh() => ContinueButton.IsEnabled = result is { Included: > 0 } &&
        (AcceptChanges.Visibility != Visibility.Visible || AcceptChanges.IsChecked == true);
    private void CheckChanged(object sender, RoutedEventArgs e) => Refresh();
    private void Continue(object sender, RoutedEventArgs e) { if (ContinueButton.IsEnabled) DialogResult = true; }
    private void FilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (List is null) return;
        var status = FilterBox.SelectedIndex switch { 1 => "排除", 2 => "保留", 3 => "未读取", _ => "" };
        List.Items.Filter = item => status.Length == 0 || ((FileScanRow)item).Status == status;
    }
}
