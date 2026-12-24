using BaiduBatchTransfer.App.Features.Collect;
using BaiduBatchTransfer.App.Features.Common;
using BaiduBatchTransfer.App.Features.Jobs;
using BaiduBatchTransfer.App.Features.Statistics;

namespace BaiduBatchTransfer.App.Features.Home;

internal sealed record WorkbenchRecord(Guid Id, string Name, DateTimeOffset When, string TimeText,
    string Result, CollectionSummary? Summary = null, long Failed = 0)
{
    public bool IsCollection => Summary is not null;
    public string Kind => IsCollection ? "知道采集" : "批量转存";
    public bool Live { get; init; }
    public string ActionText => IsCollection && !Live ? "查看汇总" : "查看结果";
    public bool HasLiveResults(Guid? current, int count) => IsCollection && current == Id && count > 0;
}

internal static class Workbench
{
    internal static int Percent(long done, long total) =>
        total <= 0 ? 0 : (int)Math.Clamp(100d * done / total, 0, 100);

    internal static int ExpiredCount(IEnumerable<ZhidaoAccountState> states) =>
        states.Count(x => x == ZhidaoAccountState.Expired);
    internal static int InvalidCount(IEnumerable<CollectLinkStatus> states) =>
        states.Count(x => x == CollectLinkStatus.Invalid);

    internal static KeywordCounts[] Missed(CollectionSummary? summary) =>
        summary is not { State: "完成" } || summary.Words.Any(x => x.Found > 0 && string.IsNullOrWhiteSpace(x.Word))
            ? [] : summary.Words.Where(x => x.Found == 0 && !string.IsNullOrWhiteSpace(x.Word)).ToArray();

    internal static WorkspaceBatchItem? CurrentTransfer(WorkspaceBatchItem? selected, IEnumerable<WorkspaceBatchItem> batches)
    {
        if (selected is { BatchStatus: "Active" }) return selected;
        var active = batches.FirstOrDefault(b => b.BatchStatus == "Active");
        if (active is not null) return active;
        if (selected is not null && !Terminal(selected.BatchStatus)) return selected;
        return batches.FirstOrDefault(b => b.BatchStatus is "Paused" or "PausedReady" or "AwaitingCandidates")
            ?? batches.FirstOrDefault(b => !Terminal(b.BatchStatus));
    }

    internal static bool Terminal(string? value) => value is "Completed" or "CompletedWithShortfall" or "Cancelled";

    internal static WorkbenchRecord Collection(Guid id, CollectionSummary s)
    {
        var title = s.Words.FirstOrDefault(k => !string.IsNullOrWhiteSpace(k.Word))?.Word ?? "知道采集";
        var count = s.Words.Count(k => !string.IsNullOrWhiteSpace(k.Word));
        if (count > 1) title += $" 等 {count} 个词";
        var result = $"采集到 {s.Words.Sum(k => (long)k.Found):N0} 条资源";
        var date = s.FinishedAt ?? new DateTimeOffset(s.Day.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(8));
        return new(id, title, date, s.FinishedAt?.LocalDateTime.ToString("MM-dd HH:mm") ?? s.Day.ToString("yyyy-MM-dd"),
            s.State == "完成" ? result : s.State + " · " + result, s);
    }

    internal static WorkbenchRecord Transfer(WorkspaceBatchItem item, JobResultsSummary? s)
    {
        var date = item.CompletedAt ?? item.CreatedAt;
        var result = s is null ? "结果暂不可用" : $"成功 {s.CompleteSuccessCount:N0} 条";
        if (s?.FailedCount > 0) result += $"，失败 {s.FailedCount:N0} 条";
        if (item.BatchStatus == "Cancelled" || s?.CancelledCount > 0)
            result += s?.CancelledCount > 0 ? $"，取消 {s.CancelledCount:N0} 条" : "，已取消";
        else if (item.BatchStatus == "CompletedWithShortfall") result += "，未达目标";
        return new(item.BatchJobId, item.DisplayText, date ?? DateTimeOffset.MinValue,
            date?.LocalDateTime.ToString("MM-dd HH:mm") ?? "—", result, Failed: s?.FailedCount ?? 0);
    }

    internal static IReadOnlyList<WorkbenchRecord> Latest(IEnumerable<WorkbenchRecord> rows, Guid? activeCollection) =>
        rows.Where(x => !x.IsCollection || x.Id != activeCollection).OrderByDescending(x => x.When).Take(5).ToArray();
}
