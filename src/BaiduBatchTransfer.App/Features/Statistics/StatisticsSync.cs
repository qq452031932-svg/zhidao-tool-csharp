using BaiduBatchTransfer.App.Services;
using BaiduBatchTransfer.Application.ShareAnalytics;
using SuperPan.Licensing.Client;

namespace BaiduBatchTransfer.App.Features.Statistics;

internal sealed record SyncAccount(Guid Id, string Name, DateTimeOffset? LastSuccessful);
internal sealed record SyncOutcome(int Succeeded, int Failed, string Message, string Detail = "")
{
    public bool HasChanges => Succeeded > 0;
}

// 每轮只同步一个账号直到它的全部分页都已提交。失败继续下一个账号，旧快照由同步服务保留。
internal sealed class StatisticsSync(StatisticsReader source, IShareAnalyticsWorkspaceService service,
    ILicenseAuthorizationGate gate, TimeProvider clock, IRunLog? log = null)
{
    private static DateOnly BeijingDate(DateTimeOffset time) =>
        DateOnly.FromDateTime(time.ToOffset(TimeSpan.FromHours(8)).DateTime);
    internal DateOnly Today => BeijingDate(clock.GetUtcNow());
    private readonly SemaphoreSlim serial = new(1, 1);

    internal async Task<SyncOutcome> RefreshAsync(bool manual, IProgress<string>? progress, CancellationToken token)
    {
        await serial.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var accounts = await source.SyncAccountsAsync(token).ConfigureAwait(false);
            if (accounts.Count == 0)
                return new(0, 0, manual ? "已读取本机记录，暂无可同步的网盘账号。" : "");

            var today = Today;
            if (!manual) accounts.RemoveAll(a => a.LastSuccessful is { } last && BeijingDate(last) >= today);
            var successful = 0;
            List<string> failures = [];
            for (var i = 0; i < accounts.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var account = accounts[i];
                try
                {
                    var authorization = await gate.AuthorizeAsync(LicenseOperationKind.ShareAnalyticsRefresh, token)
                        .ConfigureAwait(false);
                    if (!authorization.IsAuthorized)
                    {
                        var message = "未能通过软件授权检查，已保留已有数据。";
                        log?.Write("数据统计", message);
                        return new(successful, failures.Count + accounts.Count - i, message, string.Join("\n", failures));
                    }
                    if (!manual && !await source.ClaimDailySyncAsync(account.Id, Today).ConfigureAwait(false)) continue;
                    token.ThrowIfCancellationRequested();
                    progress?.Report($"正在刷新 {i + 1}/{accounts.Count} 个账号");
                    var result = await service.SyncAsync(account.Id, token).ConfigureAwait(false);
                    if (result.Disposition is AccountShareSyncDisposition.Updated or AccountShareSyncDisposition.StaleResultIgnored)
                        successful++;
                    else
                        failures.Add($"{account.Name}　{result.SafeMessage}");
                    if (result.Detail is not null)
                        log?.Write("数据统计", $"第 {i + 1} 个账号，{result.Detail}");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    failures.Add($"{account.Name}　刷新未完成，请稍后重试。");
                    log?.Write("数据统计", $"第 {i + 1} 个账号刷新未完成（{error.GetType().Name}）。");
                }
            }

            var messageText = failures.Count > 0
                ? $"已更新 {successful} 个账号，{failures.Count} 个失败，保留原数据"
                : successful > 0 ? $"已更新 {successful} 个账号" : "";
            if (messageText.Length > 0) log?.Write("数据统计", messageText);
            return new(successful, failures.Count, messageText, string.Join("\n", failures));
        }
        finally { serial.Release(); }
    }
}
