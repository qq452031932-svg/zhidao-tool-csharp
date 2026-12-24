using System.Data;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using BaiduBatchTransfer.App.Services;
using BaiduBatchTransfer.App.Features.ShareAnalytics;
using static BaiduBatchTransfer.App.Features.Statistics.StatisticsReport;

namespace BaiduBatchTransfer.App.Features.Statistics;

public partial class StatisticsView : UserControl
{
    private readonly StatisticsReader? source;
    private readonly IResultSaveDialog dialog;
    private readonly ShareAnalyticsViewModel analytics;
    private readonly ShareAnalyticsView history;
    private StatisticsSync? sync;
    private CancellationToken lifetime;
    private bool refreshing, updatingAccounts;
    private bool accountsChanged;
    private CancellationTokenSource? loading;
    private StatisticsReport? report;
    private IReadOnlyList<StatisticsSection> sections = [];
    private bool initializing, exporting;
    private int tab;
    public string[] Periods { get; } = ["今日","昨日","近 7 天","近 30 天","自定义","历史累计"];
    private static readonly (string Name, Func<Measures,long?> Value)[] Metrics =
    [
        ("转存成功", d => d.TransferOk), ("分享成功", d => d.ShareOk), ("知道采集", d => d.Collected),
        ("浏览量", d => d.Views), ("下载量", d => d.Downloads), ("被转存", d => d.Saves)
    ];
    public StatisticsView(StatisticsReader? source, IResultSaveDialog dialog, ShareAnalyticsViewModel analytics)
    {
        this.source = source;
        this.dialog = dialog;
        this.analytics = analytics;
        InitializeComponent();
        history = new ShareAnalyticsView(analytics);
        history.SingleRefresh.Visibility = Visibility.Collapsed;
        AccountDetails.Content = history;
        filterDelay.Tick += (_, _) => ApplyFilter();
        Period.SelectedIndex = 5;
        Metric.ItemsSource = Metrics.Select(x => x.Name).ToArray();
        Metric.SelectedIndex = 3;
    }
    private bool ShowingShares => SharesPage.IsChecked == true;
    private readonly System.Windows.Threading.DispatcherTimer filterDelay = new()
    {
        Interval = TimeSpan.FromMilliseconds(180)
    };

    private async void OnLoaded(object sender, RoutedEventArgs e) => await Reload();

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        loading?.Cancel();
        filterDelay.Stop();
        CloseHistory();
    }

    private void SwitchPage(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || AccountDetails is null) return;
        filterDelay.Stop();
        CloseHistory();
        var shares = ShowingShares;
        Cards.Visibility = TrendPanel.Visibility = Tabs.Visibility = shares ? Visibility.Collapsed : Visibility.Visible;
        ShareTools.Visibility = shares ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetRow(TablePanel, shares ? 1 : 3);
        Grid.SetRowSpan(TablePanel, shares ? 3 : 1);
        ReportLayout.MinHeight = shares ? 340 : 559;
        ExportButton.Content = shares ? "导出明细" : "导出报表";
        ExportButton.ToolTip = shares ? "按当前筛选和排序导出分享明细" : "导出当前区间总览及所有明细表";
        Viewport.ScrollToTop();
        ShowTable();
        UpdateLastSync();
    }

    private CancellationTokenSource? dailyRead;
    private string? dailyAccount;

    private void HideDaily()
    {
        dailyRead?.Cancel();
        dailyAccount = null;
        DailyPanel.Visibility = Visibility.Collapsed;
        DailyGrid.ItemsSource = null;
    }

    private void CollapseHistory(object sender, RoutedEventArgs e) => HideDaily();

    private async void OpenHistory(object sender, RoutedEventArgs e)
    {
        if (!ShowingShares || report is null || source is null || sender is not Button { DataContext: DataRowView row }) return;
        var section = sections.Single(s => s.Title == StatisticsSection.ShareDetails);
        if (!section.ShareKeys.TryGetValue(row.Row, out var key)) return;
        HideDaily();
        using var cts = dailyRead = new CancellationTokenSource();
        dailyAccount = key.AccountId;
        var title = $"近 5 天 · {row["网盘账号"]} · {row["分享标题"]}";
        DailyTitle.Text = title;
        DailyPanel.Visibility = Visibility.Visible;
        DailyGrid.Columns.Clear();
        Details.SelectedItem = row;
        Details.ScrollIntoView(row);
        try
        {
            var days = await source.LoadHistoryAsync(key.AccountId, key.ShareId, StatisticsJournal.Today, cts.Token);
            if (cts.IsCancellationRequested) return;
            var headings = new[] { "指标", "今天", "昨天", days[2].Name, days[3].Name, days[4].Name };
            for (int i = 0; i < headings.Length; i++)
                DailyGrid.Columns.Add(new DataGridTextColumn
                {
                    Header = headings[i], Width = new DataGridLength(1, DataGridLengthUnitType.Star),
                    Binding = new Binding($"[{i}]") { Mode = BindingMode.OneWay }
                });
            DailyGrid.ItemsSource = Metrics.Skip(3).Select(m =>
                new[] { m.Name }.Concat(days.Select(d => N(m.Value(d)))).ToArray()).ToArray();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!cts.IsCancellationRequested) DailyTitle.Text = "暂时无法读取近五天数据，请稍后再试。";
        }
        finally { if (dailyRead == cts) dailyRead = null; }
    }

    private async void ShowAccountHistory(object sender, RoutedEventArgs e)
    {
        if (dailyAccount is not { } account || report is null || !Guid.TryParse(account, out var id)) return;
        HistoryTitle.Text = "近 5 天 · 该账号的全部当前分享";
        Viewport.Visibility = Visibility.Collapsed;
        HistoryPanel.Visibility = Visibility.Visible;
        await analytics.OpenHistoryAsync(id, report.Accounts[account].Name);
    }

    private void BackToDetails(object sender, RoutedEventArgs e) => CloseHistory();
    private void CloseHistory()
    {
        HideDaily();
        if (HistoryPanel.Visibility != Visibility.Visible) return;
        analytics.Leave();
        HistoryPanel.Visibility = Visibility.Collapsed;
        Viewport.Visibility = Visibility.Visible;
    }

    private async void OpenShare(object sender, RoutedEventArgs e)
    {
        if (source is null || !ShowingShares || report is not { } snapshot ||
            sender is not Button { DataContext: DataRowView row } button) return;
        var section = sections.Single(s => s.Title == StatisticsSection.ShareDetails);
        if (!section.ShareKeys.TryGetValue(row.Row, out var key)) return;
        button.IsEnabled = false;
        try
        {
            var uri = await source.ResolveCurrentShareAsync(key.AccountId, key.ShareId);
            if (!IsLoaded || !ShowingShares || report != snapshot || button.DataContext != row) return;
            Status.Text = uri is null ? "这条分享已不在当前列表，请点击「刷新数据」。" : analytics.OpenShareLink(uri);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (IsLoaded && ShowingShares && report == snapshot) Status.Text = "无法读取分享链接，请点击「刷新数据」。";
        }
        finally { button.IsEnabled = true; }
    }

    private void ShowInvalid(object sender, RoutedEventArgs e)
    {
        AccountFilter.SelectedIndex = 0;
        ShareSearch.Clear();
        StateFilter.SelectedIndex = 2;
        SharesPage.IsChecked = true;
    }

    private void ResetFilters(object sender, RoutedEventArgs e)
    {
        AccountFilter.SelectedIndex = 0;
        ShareSearch.Clear();
        StateFilter.SelectedIndex = 0;
        ApplyFilter();
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || !ShowingShares || updatingAccounts) return;
        filterDelay.Stop();
        if (sender == ShareSearch) filterDelay.Start();
        else ApplyFilter();
    }

    private void ApplyFilter()
    {
        filterDelay.Stop();
        HideDaily();
        if (!ShowingShares || report is null) return;
        var section = sections.Single(s => s.Title == StatisticsSection.ShareDetails);
        var table = section.Table;
        var state = StateFilter.SelectedIndex > 0 ? (StateFilter.SelectedItem as ComboBoxItem)?.Content as string : null;
        var sort = (Details.ItemsSource as DataView)?.Sort;
        var view = section.ForAccount(ShareSearch.Text, state, (AccountFilter.SelectedItem as AccountChoice)?.Id);
        if (!string.IsNullOrEmpty(sort)) view.Sort = sort;
        Details.ItemsSource = view;
        var range = report.Historical ? "当前分享最新累计值" : "区间增量，缺失显示为 —，状态以最近一次同步为准";
        TableInfo.Text = $"显示 {view.Count:N0} / {table.Rows.Count:N0} 条 · {range} · 点击列名排序";
        EmptyState.Text = view.Count > 0 ? "" : table.Rows.Count == 0 ?
            "暂无分享记录，请点击「刷新数据」" : "没有符合条件的分享";
        UpdateLastSync();
        UpdateExport();
    }

    private void UpdateLastSync()
    {
        if (report is null) { LastSync.Text = ""; return; }
        var id = ShowingShares ? (AccountFilter.SelectedItem as AccountChoice)?.Id : null;
        DateTimeOffset? when = id == null ? report.Synced :
            report.AccountSyncTimes.TryGetValue(id, out var last) ? last : null;
        LastSync.Text = when.HasValue ?
            $"最近同步 {when.Value.ToOffset(TimeSpan.FromHours(8)):MM-dd HH:mm}" : "尚未同步";
        LastSync.ToolTip = id == null ? "各账号最近一次成功同步中最新的时间（北京时间）" : "此账号最近一次成功同步（北京时间）";
    }

    private void UpdateExport() => ExportButton.IsEnabled =
        !exporting && report is not null && (!ShowingShares || Details.ItemsSource is DataView { Count: > 0 });

    private async void Refresh(object sender, RoutedEventArgs e) => await RefreshDataAsync(manual: true);

    internal void AccountsChanged()
    {
        // 登录或移除账号后重新检查，不改变转存任务所选的账号。
        accountsChanged = true;
        if (IsLoaded) CloseHistory();
    }

    // 由主窗口持有生命周期，离开统计页不会中断同步。唤醒或跨日后按北京时间补一次检查。
    internal async Task StartDailyAsync(StatisticsSync coordinator, CancellationToken token)
    {
        if (sync is not null) return;
        sync = coordinator;
        lifetime = token;
        DateOnly? checkedDay = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                if ((accountsChanged || checkedDay != coordinator.Today) && !refreshing)
                {
                    checkedDay = coordinator.Today;
                    await RefreshDataAsync(manual: false);
                }
                await Task.Delay(TimeSpan.FromMinutes(1), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal async Task RefreshDataAsync(bool manual)
    {
        if (refreshing || lifetime.IsCancellationRequested) return;
        if (sync is null) { if (IsLoaded) await Reload(); return; }
        var accountsUpdated = accountsChanged;
        accountsChanged = false;
        refreshing = true;
        RefreshButton.IsEnabled = false;
        RefreshButton.Content = "刷新中…";
        SyncStatus.Foreground = (Brush)FindResource("MutedBrush");
        SyncStatus.Text = manual ? "正在读取账号…" : "正在检查今日同步…";
        SyncStatus.ToolTip = null;
        var progress = new Progress<string>(message =>
        {
            if (refreshing && !lifetime.IsCancellationRequested) SyncStatus.Text = message;
        });
        try
        {
            var outcome = await Task.Run(() => sync.RefreshAsync(manual, progress, lifetime), lifetime);
            if (lifetime.IsCancellationRequested) return;
            SyncStatus.Text = outcome.Message;
            if (outcome.Failed > 0)
            {
                SyncStatus.Foreground = Brushes.Firebrick;
                if (outcome.Detail.Length > 0) SyncStatus.ToolTip = outcome.Detail;
            }
            if (IsLoaded && (manual || accountsUpdated || outcome.HasChanges))
                await Reload(keepVisible: !accountsUpdated);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            SyncStatus.Text = "刷新未完成，已保留原数据。";
            if ((manual || accountsUpdated) && IsLoaded && !lifetime.IsCancellationRequested)
                await Reload(keepVisible: !accountsUpdated);
        }
        finally
        {
            RefreshButton.Content = "刷新数据";
            RefreshButton.IsEnabled = true;
            refreshing = false;
        }
    }
    private async void ChangePeriod(object sender, SelectionChangedEventArgs e)
    {
        if (Period.SelectedIndex < 0 || !IsLoaded) return;
        if (Period.SelectedIndex == 4)
        {
            initializing = true;
            StartDate.SelectedDate = (report is { Historical: false } current ? current.From : StatisticsJournal.Today.AddDays(-6)).ToDateTime(TimeOnly.MinValue);
            EndDate.SelectedDate = (report?.To ?? StatisticsJournal.Today).ToDateTime(TimeOnly.MinValue);
            initializing = false;
        }
        await Reload();
    }
    private async void CustomChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!initializing && IsLoaded && Period.SelectedIndex == 4) await Reload();
    }
    private void ClearDisplay()
    {
        HideDaily();
        report = null;
        sections = [];
        Tabs.ItemsSource = null;
        Cards.ItemsSource = null;
        Details.ItemsSource = null;
        Details.Columns.Clear();
        TableInfo.Text = EmptyState.Text = "";
        LastSync.Text = "";
        ExportButton.IsEnabled = false;
        Draw();
    }
    private async Task Reload(bool keepVisible = false)
    {
        loading?.Cancel();
        using var cts = loading = new CancellationTokenSource();
        var today = StatisticsJournal.Today;
        var mode = Period.SelectedIndex;
        Dates.Visibility = mode == 4 ? Visibility.Collapsed : Visibility.Visible;
        CustomDates.Visibility = mode == 4 ? Visibility.Visible : Visibility.Collapsed;
        var previous = keepVisible ? report : null;
        if (previous is null) ClearDisplay();
        try
        {
            if (source is null) { Status.Text = "当前无法访问本机记录。"; return; }
            if (mode == 4 && (!StartDate.SelectedDate.HasValue || !EndDate.SelectedDate.HasValue))
            { Status.Text = "请选择开始和结束日期。"; return; }
            var first = mode switch
            {
                0 => today, 1 => today.AddDays(-1), 3 => today.AddDays(-29),
                4 => DateOnly.FromDateTime(StartDate.SelectedDate!.Value), _ => today.AddDays(-6)
            };
            var last = mode switch
            {
                1 => first, 4 => DateOnly.FromDateTime(EndDate.SelectedDate!.Value), _ => today
            };
            if (last < first || last.DayNumber - first.DayNumber >= 366 || last > today)
            { Status.Text = "请选择不晚于今天、起止有序的日期范围，最多 366 天。"; return; }
            Dates.Text = mode == 5 ? "本机留存任务  ·  当前分享最新累计值" : first == last ? $"{first:yyyy 年 M 月 d 日}" : $"{first:yyyy-MM-dd}  至  {last:yyyy-MM-dd}";
            Status.Text = "正在汇总本机记录…";
            var data = await source.LoadAsync(first,last,cts.Token,mode == 5);
            var tables = await Task.Run(data.BuildTables, cts.Token);
            if (cts.IsCancellationRequested) return;
            if (previous is not null) ClearDisplay();
            report = data;
            sections = tables;
            var selectedId = (AccountFilter.SelectedItem as AccountChoice)?.Id;
            var choices = data.AccountChoices();
            updatingAccounts = true;
            try
            {
                AccountFilter.ItemsSource = choices;
                AccountFilter.SelectedItem = choices.FirstOrDefault(x => x.Id == selectedId) ?? choices[0];
            }
            finally { updatingAccounts = false; }
            UpdateLastSync();
            Cards.ItemsSource = data.Cards.Select((c,i) => new
            {
                c.Label, Value = CountText(c.Value), Detail = $"{N(c.Value)}　{c.Tip}",
                DrillVisibility = i == 7 ? Visibility.Visible : Visibility.Collapsed,
                Ink = i == 7 && c.Value > 0 ? Brushes.Firebrick : FindResource(c.Value == null ? "MutedBrush" : i is 2 or 3 or 6 ? "BrandBrush" : "TextBrush")
            }).ToArray();
            Tabs.ItemsSource = sections.Where(s => s.Title != StatisticsSection.ShareDetails).ToArray();
            Tabs.SelectedIndex = tab;
            if (ShowingShares) ShowTable();
            UpdateExport();
            Status.Text = (data.Missed ? "部分统计未能保存或读取。 " : "") + "北京时间 · 仅本机保留记录 · " +
                (data.Historical && data.TrafficDays > 0 ? $"当前监控 {data.Monitored:N0} 条分享，累计值按分享去重。" :
                 data.TrafficDays == 0 ? "暂无日增量，需连续两天同步或切换历史累计。"
                  : $"流量有记录 {data.TrafficDays}/{data.Days.Count} 天，缺失值以 — 表示。");
            Draw();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (cts.IsCancellationRequested) return;
            if (previous is not null && report == previous)
                Status.Text = "暂时无法读取最新统计，仍显示上次数据。";
            else
            {
                ClearDisplay();
                Status.Text = $"统计读取失败（{ex.GetType().Name}），请稍后刷新。原始任务不受影响。";
            }
        }
        finally { if (ReferenceEquals(loading,cts)) loading = null; }
    }
    private async void Export(object sender, RoutedEventArgs e)
    {
        if (exporting || report is not { } data) return;
        exporting = true;
        ExportButton.IsEnabled = false;
        var detailsOnly = ShowingShares;
        try
        {
            IReadOnlyList<StatisticsSection> snapshot = sections;
            if (detailsOnly)
            {
                if (filterDelay.IsEnabled) ApplyFilter();
                if (Details.ItemsSource is not DataView { Count: > 0 } view) return;
                snapshot = [new StatisticsSection(view.ToTable(StatisticsSection.ShareDetails),
                    "按导出时的筛选与排序，状态来自最近一次同步。")];
            }
            var dir = await dialog.PickDestinationDirectoryAsync();
            if (string.IsNullOrWhiteSpace(dir)) return;
            var output = await Task.Run(() => StatisticsWorkbook.Write(dir,data,snapshot,detailsOnly));
            if (report == data) Status.Text = (detailsOnly ? "已导出筛选后的明细到 " : "已导出总览和全部明细表到 ") + output;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { Status.Text = "导出未完成，请检查文件夹是否可写，或缩小日期范围。"; }
        finally { exporting = false; UpdateExport(); }
    }
    private void ChangeTable(object sender,SelectionChangedEventArgs e)
    {
        if (Tabs.SelectedItem is not StatisticsSection || ShowingShares) return;
        tab = Tabs.SelectedIndex;
        ShowTable();
    }

    private void ShowTable()
    {
        if (report is null) return;
        var section = ShowingShares ? sections.Single(t => t.Title == StatisticsSection.ShareDetails) :
            Tabs.SelectedItem as StatisticsSection;
        if (section is null) return;
        Details.ItemsSource = null;
        Details.Columns.Clear();
        var data = section.Table;
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        style.Setters.Add(new Setter(ToolTipProperty,new Binding("Text") { RelativeSource = RelativeSource.Self }));
        foreach (DataColumn col in data.Columns)
        {
            bool number = col.DataType == typeof(long);
            var bound = new Binding("[" + col.ColumnName + "]") { Mode = BindingMode.OneWay, TargetNullValue = "—", FallbackValue = "—" };
            if (number) bound.StringFormat = "{0:N0}";
            var width = number ? 1 : col.ColumnName == "说明" ? 3.2 : col.Ordinal == 0 && data.Columns.Count >= 6 ? 2 : 1.45;
            var cellStyle = style;
            if (col.ColumnName == "当前状态")
            {
                cellStyle = new Style(typeof(TextBlock), style);
                var invalid = new DataTrigger { Binding = new Binding("[当前状态]"), Value = "失效" };
                invalid.Setters.Add(new Setter(TextBlock.ForegroundProperty, Brushes.Firebrick));
                cellStyle.Triggers.Add(invalid);
            }
            Details.Columns.Add(new DataGridTextColumn
            {
                Header = col.ColumnName, Binding = bound, ElementStyle = cellStyle, SortMemberPath = col.ColumnName,
                MinWidth = number ? (col.ColumnName.Length >= 4 ? 82 : 68) : col.ColumnName == "当前状态" ? 84 : 100,
                Width = new DataGridLength(width,DataGridLengthUnitType.Star)
            });
        }
        if (ShowingShares)
        {
            Details.Columns.Add(new DataGridTemplateColumn
            {
                Header = "操作", Width = 112, CanUserSort = false,
                CellTemplate = (DataTemplate)FindResource("OpenShareTemplate")
            });
            ApplyFilter();
            return;
        }
        Details.ItemsSource = data.DefaultView;
        UpdateExport();
        TableInfo.Text = section.Caption;
        EmptyState.Text = data.Rows.Count > 0 ? "" : section.Title switch
        {
            "关键词" => "本期暂无可追溯关键词，新采集任务结束后会在这里显示",
            "失败原因" => "本期没有记录到失败操作",
            _ => "暂无可展示的记录"
        };
    }

    private void ChangeMetric(object sender, SelectionChangedEventArgs e) => Draw();
    private void ResizeChart(object sender, SizeChangedEventArgs e) => Draw();
    private void LeaveChart(object sender, MouseEventArgs e) => UpdateInfo();
    private void InspectPoint(object sender, MouseEventArgs e)
    {
        if (report is null || Metric.SelectedIndex < 0 || Chart.ActualWidth < 110 || report.Days.Count == 0) return;
        var ratio = Math.Clamp((e.GetPosition(Chart).X-52)/(Chart.ActualWidth-80),0,1);
        var days = VisibleDays();
        if (days.Length == 0) return;
        var d = days[(int)Math.Round((days.Length-1) * ratio)];
        var m = Metrics[Metric.SelectedIndex];
        PointInfo.Text = $"{d.Name}　{m.Name} {N(m.Value(d))}";
    }
    private Measures[] VisibleDays()
    {
        if (report is null || Metric.SelectedIndex < 0) return [];
        var metric = Metrics[Metric.SelectedIndex];
        return report.Historical && Metric.SelectedIndex >= 3 ?
            report.Days.Values.Where(d => metric.Value(d).HasValue).ToArray() : report.Days.Values.ToArray();
    }
    private void UpdateInfo()
    {
        PointInfo.Text = "";
        if (report is null || Metric.SelectedIndex < 0) return;
        var m = Metrics[Metric.SelectedIndex];
        var values = VisibleDays().Select(m.Value).ToArray();
        ChartTitle.Text = report.Historical ? (Metric.SelectedIndex >= 3 ? "流量快照" : "历史记录") : "每日趋势";
        if (report.Historical && Metric.SelectedIndex >= 3)
        {
            PointInfo.Text = $"共 {values.Length} 个同步日 · 当天所同步分享的累计值，非日增量";
            return;
        }
        PointInfo.Text = $"合计 {N(m.Value(report.Total))}     单日最高 {N(values.Max())}     有记录 {values.Count(n => n.HasValue)} 天";
    }
    private void Draw()
    {
        if (Chart is null) return;
        Chart.Children.Clear();
        ChartMessage.Text = "";
        UpdateInfo();
        double width = Chart.ActualWidth, height = Chart.ActualHeight;
        if (report is null || Metric.SelectedIndex < 0 || width < 120 || height < 56) return;
        var m = Metrics[Metric.SelectedIndex];
        var days = VisibleDays();
        var max = days.Max(m.Value);
        if (!max.HasValue) { ChartMessage.Text = Metric.SelectedIndex >= 3 ? "暂无可计算的流量，请点击「刷新数据」" : "暂无任务记录"; return; }
        double left = 52, right = width-28, top = 10, bottom = height-23;
        double X(int i) => days.Length == 1 ? (left+right)/2 : left+(right-left)*i/(days.Length-1);
        var ink = (Brush)FindResource("BrandBrush");
        void Label(string text, double x, double y, double size, TextAlignment alignment)
        {
            var label = new TextBlock { Text=text, Foreground=(Brush)FindResource("MutedBrush"), FontSize=11,
                TextAlignment=alignment, Width=size, IsHitTestVisible=false };
            Canvas.SetLeft(label,x);
            Canvas.SetTop(label,y);
            Chart.Children.Add(label);
        }
        var ceiling = Math.Max(2d,Math.Ceiling(max.Value/2d)*2);
        for (int i=0; i<=2; i++)
        {
            var y = bottom-(bottom-top)*i/2;
            Label(CountText((long)(ceiling*i/2)),0,y-8,left-9,TextAlignment.Right);
            Chart.Children.Add(new Line { X1=left, X2=right, Y1=y, Y2=y,
                Stroke=(Brush)FindResource("PanelBorderBrush"), StrokeDashArray=i == 0 ? null : new DoubleCollection([4,3]) });
        }
        var labels = Math.Min(days.Length, Math.Max(2, (int)((right-left)/72)));
        for (int i=0; i<labels; i++)
        {
            var index = (int)Math.Round((days.Length-1d)*i/Math.Max(1,labels-1));
            Label(days[index].Name[5..],X(index)-25,bottom+5,50,TextAlignment.Center);
        }
        Point? before = null;
        for (int i=0; i<days.Length; i++)
        {
            if (m.Value(days[i]) is not { } n) { before = null; continue; }
            var p = new Point(X(i), bottom-(bottom-top)*n/ceiling);
            if (before is { } b)
                Chart.Children.Add(new Line { X1=b.X,Y1=b.Y,X2=p.X,Y2=p.Y,Stroke=ink,StrokeThickness=2 });
            double size = days.Length <= 31 ? 7 : 3;
            var dot = new Ellipse { Width=size, Height=size, Fill=ink, ToolTip=$"{days[i].Name}   {m.Name} {N(n)}" };
            Canvas.SetLeft(dot,p.X-size/2);
            Canvas.SetTop(dot,p.Y-size/2);
            Chart.Children.Add(dot);
            before = p;
        }
    }
}
