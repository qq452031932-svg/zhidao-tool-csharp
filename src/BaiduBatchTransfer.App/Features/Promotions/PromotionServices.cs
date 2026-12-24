using System.IO;
using BaiduBatchTransfer.App.Services;
using BaiduBatchTransfer.Application.Scheduling;
using BaiduBatchTransfer.BaiduAdapter.Http;
using BaiduBatchTransfer.Core.Abstractions;
using BaiduBatchTransfer.Core.Domain;
using SuperPan.Licensing.Client;

namespace BaiduBatchTransfer.App.Features.Promotions;

public sealed class PromotionServices(IUnitOfWorkFactory units, IBaiduSessionStore sessions, BaiduWebApiClient client,
    ILicenseAuthorizationGate licenseGate, IRunLog? log = null, Statistics.StatisticsJournal? statistics = null) : ITransferPromotionService
{
    public async Task<IPromotionDrive> OpenAsync(Guid owner, CancellationToken token)
    {
        var session = await sessions.LoadAsync(owner.ToString("D"), token).ConfigureAwait(false);
        if (session is null) throw new InvalidOperationException("请先登录对应的网盘账号。");
        return await OpenBoundAsync(owner, session, token).ConfigureAwait(false);
    }

    private async Task<IPromotionDrive> OpenBoundAsync(Guid owner, AccountSession session, CancellationToken token)
    {
        if (!(await licenseGate.AuthorizeAsync(LicenseOperationKind.Share, token).ConfigureAwait(false)).IsAuthorized)
            throw new InvalidOperationException("请先检查软件授权。");
        await using (var unit = await units.BeginAsync(token).ConfigureAwait(false))
        {
            var account = await unit.Accounts.GetByIdAsync(owner, token).ConfigureAwait(false);
            if (account is null || !account.IsEnabled || account.IsDeleted ||
                !session.IsBoundTo(account.Id, account.BaiduUserId))
                throw new InvalidOperationException("请重新登录对应的网盘账号。");
        }
        return await client.OpenPromotionDriveAsync(session, token).ConfigureAwait(false);
    }

    public void RecordCopies(InsertionSummary summary) => statistics?.RecordCopies(summary);
    public void Record(string message) => log?.Write("广告插入", message);

    public async Task<bool> BeforeShareAsync(AccountSession session, PromotionPlan plan, string destination,
        RemoteItemIdentitySet exact, CancellationToken cancellationToken)
    {
        try
        {
            plan.Validate();
            if (session.LocalAccountId != plan.AccountId) throw new InvalidDataException();
            var drive = await OpenBoundAsync(plan.AccountId, session, cancellationToken).ConfigureAwait(false);
            var folders = await ResolveTransferredFoldersAsync(drive, destination, exact, cancellationToken)
                .ConfigureAwait(false);
            if (folders.Length == 0)
            {
                Record("已跳过，本次转存只有文件。");
                return true;
            }
            var rows = await PromotionEngine.ScanAsync(drive, plan, folders, cancellationToken).ConfigureAwait(false);
            var states = rows.Select(row => row.State).ToArray();
            var result = await PromotionEngine.ApplyAsync(drive, rows, (i, row) => states[i] = row.State,
                cancellationToken, RecordCopies).ConfigureAwait(false);
            var reasons = string.Join("，", states.Where(s => s != "已插入").GroupBy(s => s)
                .Select(group => $"{group.Key} {group.Count()} 项"));
            Record("分享前自动插入 · " + (rows.Count == 0 ? "没有符合层级的目录" : result.ToString()) +
                (reasons.Length == 0 ? "" : "（" + reasons + "）"));
            return result.Failed == 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Record("自动插入未完成，账号、素材或本批目录无法核实，已停止该项分享。");
            return false;
        }
    }

    public static async Task<PromotionItem[]> ResolveTransferredFoldersAsync(IPromotionDrive drive, string destination,
        RemoteItemIdentitySet exact, CancellationToken token)
    {
        var listing = await drive.ListAsync(destination, token).ConfigureAwait(false);
        var ids = exact.Items.Select(x => x.ExactId).ToHashSet(StringComparer.Ordinal);
        var current = listing.Where(item => ids.Contains(item.Id)).ToArray();
        if (current.Length != ids.Count || !ids.SetEquals(current.Select(x => x.Id)) ||
            current.Any(item => item.Parent != destination))
            throw new InvalidDataException("未能确认本次转存的全部文件。");
        return current.Where(item => item.Folder).ToArray();
    }
}
