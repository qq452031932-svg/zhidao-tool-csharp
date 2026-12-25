using BaiduBatchTransfer.Core.Abstractions;

namespace BaiduBatchTransfer.Application.Imports;

public sealed record ImportPageRequest(
    Guid ImportSessionId,
    string? Disposition,
    string? PrecheckStatus,
    int PageSize,
    long? AfterSourceRowNumber = null,
    bool IssuesOnly = false,
    bool Preview = false);

public sealed record ImportPageResult(
    IReadOnlyList<StagedImportRowRecord> Items,
    long TotalCount,
    long? NextSourceRowNumber,
    long? IssueCount = null,
    IReadOnlyDictionary<Guid, string>? IssueReasons = null);

public sealed class ImportPageQuery(IUnitOfWorkFactory unitOfWorkFactory)
{
    private readonly IUnitOfWorkFactory unitOfWorkFactory =
        unitOfWorkFactory ?? throw new ArgumentNullException(nameof(unitOfWorkFactory));

    public async Task<ImportPageResult> ExecuteAsync(
        ImportPageRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var persistenceQuery = new StagedImportKeysetQuery(
            request.ImportSessionId,
            request.Disposition,
            request.PrecheckStatus,
            request.PageSize,
            request.AfterSourceRowNumber ?? 0,
            IssuesOnly: request.IssuesOnly);
        persistenceQuery.Validate();
        await using var unit = await unitOfWorkFactory.BeginAsync(cancellationToken).ConfigureAwait(false);
        var page = await unit.Imports.GetRowsKeysetPageAsync(persistenceQuery, cancellationToken).ConfigureAwait(false);
        long? issues = request.IssuesOnly ? page.TotalCount : null;
        if (request.Preview && !request.IssuesOnly && persistenceQuery.AfterSourceRowNumber == 0)
        {
            // 与首屏共用一个快照，避免漏掉后续页面的问题，或把账号分组数量当作行数。
            var sample = await unit.Imports.GetRowsKeysetPageAsync(
                new(request.ImportSessionId, null, null, 1, IssuesOnly: true), cancellationToken).ConfigureAwait(false);
            issues = sample.TotalCount;
        }
        return new(
            page.Items,
            page.TotalCount ?? throw new InvalidOperationException("The import query did not return its total count."),
            page.NextCursor, issues,
            request.Preview ? await DescribeIssuesAsync(unit.Imports, page.Items, cancellationToken).ConfigureAwait(false) : null);
    }

    public async Task<HashSet<Guid>> LoadIssueIdsAsync(Guid sessionId, CancellationToken token)
    {
        await using var unit = await unitOfWorkFactory.BeginAsync(token).ConfigureAwait(false);
        var ids = new HashSet<Guid>();
        long cursor = 0;
        while (true)
        {
            var page = await unit.Imports.GetRowsKeysetPageAsync(
                new(sessionId, null, null, 1000, cursor, IncludeTotalCount: false, IssuesOnly: true), token).ConfigureAwait(false);
            foreach (var row in page.Items) ids.Add(row.Id);
            if (page.NextCursor is not { } next) return ids;
            cursor = next;
        }
    }

    private static async Task<IReadOnlyDictionary<Guid, string>> DescribeIssuesAsync(
        IImportRepository repository, IReadOnlyList<StagedImportRowRecord> rows, CancellationToken token)
    {
        var reasons = new Dictionary<Guid, string>();
        int? column = null;
        foreach (var row in rows)
        {
            if (row.Disposition == "Invalid")
            {
                if (row.ValidationMessage == "The target path is invalid.")
                {
                    reasons[row.Id] = "保存目录格式错误";
                    continue;
                }
                // 旧 Excel 草稿对不支持的链接只存空 ShareUrl。只查看映射的那一列，不展示原始备注。
                var cell = row.ShareUrl;
                if (string.IsNullOrWhiteSpace(cell))
                {
                    column ??= (await repository.GetColumnDefinitionsAsync(row.ImportSessionId, token).ConfigureAwait(false))
                        .FirstOrDefault(c => c.MappedRole == "ShareUrl")?.ColumnOrdinal ?? -1;
                    if (column >= 0)
                    {
                        var payload = await repository.GetRowPayloadAsync(row.Id, token).ConfigureAwait(false);
                        cell = ReadCell(payload?.RawValuesJson, column.Value);
                    }
                    else cell = row.Note ?? string.Empty;
                }
                reasons[row.Id] = InvalidReason(cell);
            }
            else if (row.Disposition == "Conflict")
            {
                var first = row.NormalizedShareId is null ? null : await repository.GetFirstByNormalizedShareIdAsync(
                    row.ImportSessionId, row.NormalizedShareId, token).ConfigureAwait(false);
                reasons[row.Id] = row.ValidationMessage == "DRAFT_REPLICATION_ACCOUNT_COLUMN" ? "复制模式不能指定账号"
                    : first is null || first.Id == row.Id ? "链接设置冲突"
                    : first.ExtractionCode != row.ExtractionCode ? "提取码冲突"
                    : first.RequestedAccountName != row.RequestedAccountName || first.MappedAccountId != row.MappedAccountId ? "指定账号冲突"
                    : first.CreateFolderName != row.CreateFolderName ? "文件夹名称冲突"
                    : "保存目录冲突";
            }
            else if (row.Disposition == "Ready")
            {
                if (row.PrecheckStatus == "Failed") reasons[row.Id] = "链接预检失败";
                else if (row.RequestedAccountName is not null && row.MappedAccountId is null)
                    reasons[row.Id] = "账号未匹配";
            }
        }
        return reasons;
    }

    private static string ReadCell(string? json, int column)
    {
        if (json is null) return string.Empty;
        try
        {
            var values = System.Text.Json.JsonSerializer.Deserialize<string?[]>(json);
            return values?.ElementAtOrDefault(column) ?? string.Empty;
        }
        catch (System.Text.Json.JsonException) { return string.Empty; }
    }

    private static string InvalidReason(string cell)
    {
        if (string.IsNullOrWhiteSpace(cell)) return "缺少分享链接";
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(
                     cell, @"https?://[^\s<>""']+", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            if (!Uri.TryCreate(match.Value, UriKind.Absolute, out var url)) continue;
            if (url.Host == "pan.quark.cn") return "不支持夸克网盘";
            if (url.Host is not ("pan.baidu.com" or "yun.baidu.com")) return "不支持此链接";
        }
        return "链接格式错误";
    }
}
