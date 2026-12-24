using System.Collections.Immutable;
using System.IO;
using BaiduBatchTransfer.BaiduAdapter.Http;
using BaiduBatchTransfer.Core.Abstractions;
using BaiduBatchTransfer.Core.Domain;

namespace BaiduBatchTransfer.App.Features.Exclusions;

public sealed record FileScanRow(int SourceRow, string Path, string Size, string Status, string Reason);
public sealed record FileScanProgress(int Scanned, IReadOnlyList<FileScanRow> Rows);
public sealed record FileScanResult(BatchFilePlan Plan, IReadOnlySet<int> Skipped, int Errors, bool Flattened, long SavedBytes)
{
    public int ExcludedCount { get; init; }
    public int Included => Plan.Hashes.Count - Skipped.Count;
}

public sealed class FileExclusionPreviewService(IUnitOfWorkFactory units, IBaiduSessionStore sessions, BaiduWebApiClient client)
{
    public async Task<FileScanResult> ScanAsync(Guid importId, Guid accountId, FileExclusionRules rules,
        IProgress<FileScanProgress> progress, CancellationToken token)
    {
        rules.Compile();
        var session = await sessions.LoadAsync(accountId.ToString("D"), token).ConfigureAwait(false);
        await using (var unit = await units.BeginAsync(token).ConfigureAwait(false))
        {
            var account = await unit.Accounts.GetByIdAsync(accountId, token).ConfigureAwait(false);
            if (account is null || !account.IsEnabled || account.IsDeleted || session is null ||
                !session.IsBoundTo(account.Id, account.BaiduUserId))
                throw new InvalidOperationException("请先登录所选网盘账号。");
        }

        var hashes = ImmutableSortedDictionary.CreateBuilder<string,string>(StringComparer.Ordinal);
        var skipped = new HashSet<int>();
        int cursor = 0, errors = 0, count = 0, excluded = 0;
        long saved = 0;
        bool flattened = false;
        while (true)
        {
            IReadOnlyList<StagedImportRowRecord> page;
            await using (var unit = await units.BeginAsync(token).ConfigureAwait(false))
                page = await unit.Imports.GetRowsAfterSourceRowAsync(importId, "Ready", cursor, 100, token).ConfigureAwait(false);
            if (page.Count == 0) break;
            foreach (var row in page)
            {
                token.ThrowIfCancellationRequested();
                cursor = row.SourceRowNumber;
                if (row.PrecheckStatus == "Failed") continue;
                var id = row.NormalizedShareId ?? throw new InvalidDataException();
                var key = "";
                IReadOnlyList<FileScanRow> lines;
                try
                {
                    var preview = await client.PreviewFilesAsync(session,
                        new(id, row.ShareUrl, row.ExtractionCode), rules, token).ConfigureAwait(false);
                    lines = preview.Rows.Select(r => new FileScanRow(row.SourceRowNumber, r.Path, r.Size, r.Status, r.Reason)).ToArray();
                    if (preview.Rows.Any(r => !r.Skip)) key = preview.Digest;
                    saved = checked(saved + preview.SkippedBytes);
                    excluded += preview.Rows.Count(r => r.Skip);
                    flattened |= preview.Flattened;
                }
                catch (Exception e) when (!token.IsCancellationRequested && e is not OutOfMemoryException)
                {
                    errors++;
                    var reason = e is InvalidDataException ? e.Message : "文件列表读取失败，请稍后重试";
                    lines = [new(row.SourceRowNumber, "整条链接", "—", "未读取", reason)];
                }
                count += lines.Count;
                if (count > 100_000) throw new InvalidOperationException("预览超过 10 万项，请分批导入。");
                if (key.Length == 0) skipped.Add(row.SourceRowNumber);
                hashes.Add(id, key);
                progress.Report(new(hashes.Count, lines));
            }
        }
        return new(new(rules, hashes.ToImmutable()), skipped, errors, flattened, saved) { ExcludedCount = excluded };
    }
}
