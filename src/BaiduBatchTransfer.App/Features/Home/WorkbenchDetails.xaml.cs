using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using BaiduBatchTransfer.App.Features.Jobs;

namespace BaiduBatchTransfer.App.Features.Home;

public partial class WorkbenchDetails : Window
{
    private readonly IJobResultsWorkflow workflow;
    private readonly WorkbenchRecord record;
    private readonly bool issuesOnly;
    private readonly CancellationTokenSource lifetime = new();
    private readonly ObservableCollection<JobResultRow> results = [];
    private long? cursor;

    internal WorkbenchDetails(WorkbenchRecord record, IJobResultsWorkflow workflow, bool issuesOnly)
    {
        InitializeComponent();
        this.workflow = workflow;
        this.record = record;
        this.issuesOnly = issuesOnly;
        Closed += (_, _) => { lifetime.Cancel(); lifetime.Dispose(); };
        Title = record.IsCollection ? issuesOnly ? "未找到资源的关键词" : "采集汇总" :
            issuesOnly ? "转存或分享失败" : "转存结果";
        Heading.Text = Title + "  ·  " + record.Name;
        if (record.Summary is { } summary)
        {
            Description.Text = $"{record.TimeText}   {record.Result}。历史记录仅保留关键词和数量，未保存资源链接。";
            Column("关键词","Word",3);
            Column("采集数量","Found");
            Column("可访问","Valid");
            Column("已失效","Invalid");
            Column("提取码问题","Password");
            Column("暂无法判断","Unknown");
            var words = issuesOnly ? Workbench.Missed(summary) : summary.Words;
            Rows.ItemsSource = words;
            Status.Text = $"共 {words.Length:N0} 项";
        }
        else
        {
            Description.Text = "只读查看本批次的" + (issuesOnly ? "失败明细" : "转存与分享结果") + "，当前任务不受影响。";
            Column("序号","CandidateSequence",0.6);
            Column("名称","ResolvedTitle",2.2);
            Column("账号","AccountDisplayName",1.2);
            Column("转存","TransferLabel");
            Column("分享","ShareLabel");
            Column("失败原因","FailureReason",2.4);
            Rows.ItemsSource = results;
            Loaded += LoadMore;
        }
    }

    private void Column(string header, string binding, double size = 1) =>
        Rows.Columns.Add(new DataGridTextColumn
        {
            Header = header, Binding = new Binding(binding),
            Width = new DataGridLength(size, DataGridLengthUnitType.Star), MinWidth = 58
        });

    private async void LoadMore(object sender, RoutedEventArgs e)
    {
        Loaded -= LoadMore;
        var token = lifetime.Token;
        More.IsEnabled = false;
        Status.Text = "正在加载…";
        try
        {
            var after = cursor;
            var page = await Task.Run(() => issuesOnly
                ? workflow.LoadFailedPageAsync(record.Id, after, 100, token)
                : workflow.LoadPageAsync(record.Id, after, 100, token), token);
            if (token.IsCancellationRequested) return;
            foreach (var item in page.Items) results.Add(item);
            cursor = page.NextCursor;
            More.Visibility = cursor.HasValue ? Visibility.Visible : Visibility.Collapsed;
            Status.Text = results.Count == 0 ? "暂无明细" : $"已显示 {results.Count:N0} / {page.TotalCount:N0} 条";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Status.Text = "未能加载这批记录，请稍后重试。";
            More.Content = "重试";
            More.Visibility = Visibility.Visible;
        }
        finally { More.IsEnabled = true; }
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();
}
