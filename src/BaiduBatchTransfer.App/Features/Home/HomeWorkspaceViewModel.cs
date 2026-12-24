using System.Collections.Specialized;
using System.ComponentModel;
using BaiduBatchTransfer.App.Features.Collect;
using BaiduBatchTransfer.App.Features.Common;
using BaiduBatchTransfer.App.Features.Jobs;
using BaiduBatchTransfer.App.Features.Statistics;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BaiduBatchTransfer.App.Features.Home;

internal enum HomeTarget { Collect, Transfer, Accounts, Links, CollectLog, TransferLog }

public sealed class HomeWorkspaceViewModel : ObservableObject
{
    private readonly StatisticsJournal? journal;
    internal readonly IJobResultsWorkflow Workflow;
    internal readonly Action<HomeTarget> Navigate;
    public CollectViewModel Collect { get; }
    public WorkspaceRunPanelViewModel Panel { get; }
    private CancellationTokenSource? load;
    private bool attached, loaded, incomplete;
    private IReadOnlyList<WorkbenchRecord> records = [];

    internal HomeWorkspaceViewModel(CollectViewModel collect, WorkspaceRunPanelViewModel panel,
        StatisticsJournal? journal, IJobResultsWorkflow workflow, Action<HomeTarget> navigate)
    {
        Collect = collect;
        Panel = panel;
        this.journal = journal;
        Workflow = workflow;
        Navigate = navigate;
    }

    public bool CollectActive => Collect.IsCollecting || Collect.IsPaused;
    public WorkspaceBatchItem? CurrentTransfer => Workbench.CurrentTransfer(Panel.SelectedBatch, Panel.Batches);
    public bool TransferActive => CurrentTransfer is not null;
    public bool TransferSelected => CurrentTransfer is { } batch && batch.BatchJobId == Panel.SelectedBatch?.BatchJobId;
    public bool ShowTransferLink => TransferActive && !TransferSelected;
    public bool CanOpenTransfer => !Panel.IsBusy && !Panel.IsHistoryCleanupBusy && !Panel.IsClosed && !Panel.Results.IsBusy;
    public bool HasTasks => CollectActive || TransferActive;
    public string Activity
    {
        get
        {
            var total = (CollectActive ? 1 : 0) + (TransferActive ? 1 : 0);
            var running = (Collect.IsCollecting && !Collect.IsRiskPromptVisible ? 1 : 0)
                + (CurrentTransfer?.BatchStatus == "Active" ? 1 : 0);
            return total == 0 ? "" : running == total ? $"{total} 项运行中" : $"{total} 项任务";
        }
    }
    public string CollectionName => Collect.CurrentTask?.Keywords.FirstOrDefault() ?? "采集任务";
    public int CollectionPercent => Workbench.Percent(Collect.FoundCount, Collect.TargetTotal);
    public string CollectionProgress => $"已采集 {Collect.FoundCount:N0} / 目标 {Collect.TargetTotal:N0} 条";
    public string CollectionStatus => Collect.IsRiskPromptVisible ? "等待处理" :
        (Collect.IsPaused ? "已暂停 · " : "") + $"{CollectionPercent}%";
    private bool Matching => Panel.SelectedBatch is { } batch && batch.BatchJobId == Panel.Results.BatchJobId;
    private bool ShowingProgress => TransferSelected && Matching;
    public int TransferPercent => ShowingProgress ? Panel.Results.ProgressPercent : 0;
    public string TransferProgress => ShowingProgress ? Panel.Results.ProgressText + " 条" :
        TransferSelected ? "正在读取进度…" : "打开任务查看进度";
    public string TransferStatus => CurrentTransfer?.BatchStatus switch
    {
        "Paused" => ShowingProgress ? $"已暂停 · {TransferPercent}%" : "已暂停",
        "Queued" => "排队中",
        "AwaitingCandidates" => "等待补充链接",
        "PausedReady" => "等待继续",
        _ => ShowingProgress ? $"{TransferPercent}%" : "进行中"
    };

    public int Expired => Collect.AccountList is { } list
        ? Workbench.ExpiredCount(list.Accounts.Select(a => a.State)) : 0;
    public int Invalid { get; private set; }
    private WorkbenchRecord[] recent = [];
    public System.Collections.IEnumerable History => recent;
    internal WorkbenchRecord? LastCollection { get; private set; }
    public int MissedCount { get; private set; }
    internal WorkbenchRecord? FailureBatch => Matching && Panel.Results.FailedCount > 0 && Panel.SelectedBatch is { } b
        ? Workbench.Transfer(b, null) with { Failed = Panel.Results.FailedCount }
        : records.FirstOrDefault(r => !r.IsCollection && r.Failed > 0 && (!Matching || r.Id != Panel.Results.BatchJobId));
    public long Failed => FailureBatch?.Failed ?? 0;
    public string FailureName => FailureBatch?.Name ?? "";
    public string FailureHint => FailureBatch is { } b ? $"查看「{b.Name}」的失败明细" : "";
    public bool NoIssues => Expired == 0 && Invalid == 0 && MissedCount == 0 && Failed == 0;
    public bool HasIssues => !NoIssues;
    public bool ShowExpired => Expired > 0;
    public bool ShowInvalid => Invalid > 0;
    public bool ShowFailed => Failed > 0;
    public bool ShowMissedCount => MissedCount > 0;
    public bool FirstUse => loaded && !incomplete && !Panel.IsBusy && !HasTasks && NoIssues && recent.Length == 0 && Collect.Resources.Count == 0;
    public string IdleText => FirstUse ? "想从哪里开始？" : "当前没有运行中的任务";
    public bool EmptyHistory => loaded && !incomplete && recent.Length == 0;
    public string EmptyIssueText => incomplete ? "部分数据暂时无法读取" : loaded ? "暂无待处理事项" : "正在读取任务…";
    public string HistoryHint => incomplete ? "部分记录暂时无法读取" :
        !loaded ? "正在读取记录…" : recent.Length == 0 ? "还没有已结束的任务" : $"最近 {recent.Length} 次";

    private void ProjectHistory()
    {
        var current = Collect.CurrentTask?.StatisticsId;
        Guid? active = CollectActive ? current : null;
        recent = Workbench.Latest(records, active).Select(r => r with
            { Live = r.HasLiveResults(current, Collect.Resources.Count) }).ToArray();
        LastCollection = records.FirstOrDefault(r => r.IsCollection && r.Id != active);
        MissedCount = Workbench.Missed(LastCollection?.Summary).Length;
    }

    internal void Attach()
    {
        if (attached) return;
        attached = true;
        Collect.PropertyChanged += Changed;
        Collect.SummarySaved += Refresh;
        Panel.PropertyChanged += Changed;
        Panel.Results.PropertyChanged += Changed;
        Panel.Batches.CollectionChanged += BatchesChanged;
        if (Collect.AccountList is { } list) list.PropertyChanged += Changed;
        CountInvalid();
        ProjectHistory();
        OnPropertyChanged(string.Empty);
        Refresh();
    }

    internal void Detach()
    {
        attached = false;
        load?.Cancel();
        Collect.PropertyChanged -= Changed;
        Collect.SummarySaved -= Refresh;
        Panel.PropertyChanged -= Changed;
        Panel.Results.PropertyChanged -= Changed;
        Panel.Batches.CollectionChanged -= BatchesChanged;
        if (Collect.AccountList is { } list) list.PropertyChanged -= Changed;
    }

    private void CountInvalid() => Invalid = Workbench.InvalidCount(Collect.Resources.Select(r => r.LinkStatus));

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (sender == Collect)
        {
            if (e.PropertyName is nameof(Collect.IsCheckingLinks) or nameof(Collect.IsCollecting)) CountInvalid();
            if (e.PropertyName is nameof(Collect.FoundCount) or nameof(Collect.TargetTotal))
            {
                OnPropertyChanged(nameof(CollectionProgress));
                OnPropertyChanged(nameof(CollectionPercent));
                OnPropertyChanged(nameof(CollectionStatus));
                return;
            }
            if (e.PropertyName is not (nameof(Collect.IsCheckingLinks) or nameof(Collect.IsCollecting)
                or nameof(Collect.IsPaused) or nameof(Collect.IsRiskPromptVisible))) return;
            if (e.PropertyName is nameof(Collect.IsCollecting) or nameof(Collect.IsPaused)) ProjectHistory();
        }
        if (sender == Panel && e.PropertyName is not (nameof(Panel.SelectedBatch) or nameof(Panel.IsBusy)
            or nameof(Panel.IsHistoryCleanupBusy) or nameof(Panel.CanLoadSelectedBatch))) return;
        if (sender == Panel.Results && e.PropertyName is not (nameof(Panel.Results.ProgressPercent)
            or nameof(Panel.Results.BatchJobId) or nameof(Panel.Results.FailedCount) or nameof(Panel.Results.IsBusy) or "")) return;
        OnPropertyChanged(string.Empty);
    }

    private void BatchesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Replace &&
            e.NewItems?[0] is WorkspaceBatchItem a && e.OldItems?[0] is WorkspaceBatchItem b &&
            a.BatchStatus == b.BatchStatus && a.BatchJobId == b.BatchJobId) return;
        OnPropertyChanged(string.Empty);
        Refresh();
    }

    // 只在首页可见时读最近几项，合并批次列表初始化的连续变更。
    private void Refresh()
    {
        load?.Cancel();
        load = new CancellationTokenSource();
        _ = ReadAsync(load);
    }

    private async Task ReadAsync(CancellationTokenSource operation)
    {
        var token = operation.Token;
        var rows = new List<WorkbenchRecord>();
        var missed = false;
        try
        {
            await Task.Delay(90,token);
            var batches = Panel.Batches.Where(b => Workbench.Terminal(b.BatchStatus))
                .OrderByDescending(b => b.CompletedAt ?? b.CreatedAt).Take(5).ToArray();
            await Task.Run(async () =>
            {
                if (journal is not null)
                {
                    try
                    {
                        var saved = await journal.RecentCollectionsAsync(token);
                        rows.AddRange(saved.Select(x => Workbench.Collection(x.Id, x.Summary)).OrderByDescending(x => x.When));
                        missed = journal.Missed;
                    }
                    catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException)) { missed = true; }
                }
                foreach (var batch in batches)
                {
                    token.ThrowIfCancellationRequested();
                    JobResultsSummary? summary = null;
                    try { summary = await Workflow.LoadSummaryAsync(batch.BatchJobId, token); }
                    catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException)) { missed = true; }
                    rows.Add(Workbench.Transfer(batch, summary));
                }
            },token);
            token.ThrowIfCancellationRequested();
            records = rows;
            ProjectHistory();
            loaded = true;
            incomplete = missed;
            OnPropertyChanged(string.Empty);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!token.IsCancellationRequested)
            {
                incomplete = true;
                OnPropertyChanged(string.Empty);
            }
        }
        finally
        {
            if (ReferenceEquals(load,operation)) load = null;
            operation.Dispose();
        }
    }
}
