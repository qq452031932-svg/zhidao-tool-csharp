using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using BaiduBatchTransfer.Core.Domain;

namespace BaiduBatchTransfer.Application.Scheduling;

public sealed record InsertionRow(PromotionItem Folder, PromotionItem? Source, string State)
{
    public bool Ready => Source is not null && State == "待插入";
    public string Name => Source?.Name ?? "—";
    public string Destination => Folder.Path;
    public override string ToString() => State;
}

public sealed record InsertionSummary(int Copied, int Skipped, int Failed)
{
    public override string ToString() => $"已插入 {Copied} 项，跳过 {Skipped} 项，未完成 {Failed} 项";
}

public interface ITransferPromotionService
{
    Task<bool> BeforeShareAsync(AccountSession session, PromotionPlan plan, string destination,
        RemoteItemIdentitySet exact, CancellationToken cancellationToken);
}

public static class PromotionEngine
{
    public static IEnumerable<PromotionAsset> Choose(PromotionPlan plan, PromotionItem folder)
    {
        if (plan.Mode == PromotionPlan.All) return plan.Assets;
        if (plan.Mode == PromotionPlan.ByKeyword)
            return plan.Assets.Where(a => PromotionPlan.Terms(a.Keywords)
                .Any(term => folder.Name.Contains(term, StringComparison.OrdinalIgnoreCase)));
        if (plan.Mode == PromotionPlan.Fixed) return [plan.Assets[0]];
        // 同一批次同一文件夹重试时仍选同一份文件。
        var key = SHA256.HashData(Encoding.UTF8.GetBytes($"{plan.Seed:N}/{folder.Id}"));
        return [plan.Assets[(int)(BinaryPrimitives.ReadUInt32LittleEndian(key) % plan.Assets.Length)]];
    }

    public static async Task<IReadOnlyList<InsertionRow>> ScanAsync(IPromotionDrive drive, PromotionPlan plan,
        IReadOnlyList<PromotionItem> folders, CancellationToken token)
    {
        plan.Validate();
        var queue = new Queue<(PromotionItem Item, int Level)>();
        foreach (var folder in folders) queue.Enqueue((folder, 0));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<InsertionRow>();
        while (queue.TryDequeue(out var next))
        {
            token.ThrowIfCancellationRequested();
            var (folder, level) = next;
            folder.Validate();
            if (!folder.Folder) throw new InvalidDataException("请选择目标文件夹。");
            if (!seen.Add(folder.Id)) continue;
            if (seen.Count > 500) throw new InvalidDataException("目标超过 500 个目录，请缩小范围。");
            var current = await drive.ListAsync(folder.Path, token).ConfigureAwait(false);
            if (!plan.ChildrenOnly || level > 0)
            {
                var assets = Choose(plan, folder).ToArray();
                if (assets.Length == 0) output.Add(new(folder, null, "跳过 · 关键词未命中"));
                var planned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var asset in assets)
                {
                    var state = Duplicate(current, asset.File) ?? "待插入";
                    if (state == "待插入" && asset.File.ContentTag.Length > 0 && !planned.Add(asset.File.ContentTag))
                        state = "跳过 · 素材内容重复";
                    output.Add(new(folder, asset.File, state));
                }
            }
            if (level >= plan.Depth) continue;
            foreach (var child in current.Where(item => item.Folder))
            {
                if (child.Parent != folder.Path) throw new InvalidDataException("目录结构变化，请重新预览。");
                queue.Enqueue((child, level + 1));
            }
        }
        return output;
    }

    private static string? Duplicate(IEnumerable<PromotionItem> items, PromotionItem file)
    {
        if (items.Any(x => x.Name.Equals(file.Name, StringComparison.OrdinalIgnoreCase))) return "跳过 · 已有同名项";
        if (file.ContentTag.Length > 0 && items.Any(x => !x.Folder && x.ContentTag.Equals(file.ContentTag, StringComparison.OrdinalIgnoreCase)))
            return "跳过 · 内容已存在";
        return null;
    }

    public static async Task<InsertionSummary> ApplyAsync(IPromotionDrive drive, IReadOnlyList<InsertionRow> rows,
        Action<int,InsertionRow>? progress, CancellationToken token, Action<InsertionSummary>? record = null)
    {
        int copied = 0, skipped = 0, failed = 0;
        try
        {
            for (var i = 0; i < rows.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var row = rows[i];
                if (!row.Ready) { skipped++; continue; }
                var source = row.Source!;
                var folder = row.Folder;
                string status;
                try
                {
                    source.Validate();
                    folder.Validate();
                    if (source.Folder || !folder.Folder ||
                        !(await drive.ListAsync(source.Parent, token).ConfigureAwait(false)).Contains(source))
                        throw new InvalidDataException("素材已变更");
                    var parents = await drive.ListAsync(folder.Parent, token).ConfigureAwait(false);
                    if (!parents.Any(p => p.Folder && p.Path == folder.Path && p.Id == folder.Id))
                        throw new InvalidDataException("目标已变更");
                    var contents = await drive.ListAsync(folder.Path, token).ConfigureAwait(false);
                    if (Duplicate(contents, source) is { } duplicate)
                    {
                        status = duplicate;
                        skipped++;
                    }
                    else
                    {
                        token.ThrowIfCancellationRequested();
                        await drive.CopyAsync(source, folder, token).ConfigureAwait(false);
                        copied++;
                        status = "已插入";
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    status = e is InvalidDataException && e.Message is "素材已变更" or "目标已变更"
                        ? "未完成 · " + e.Message : "未确认 · 请到网盘核对";
                    failed++;
                }
                progress?.Invoke(i, row with { State = status });
            }
            return new(copied, skipped, failed);
        }
        finally
        {
            // 即使中途取消，也只记录已经处理完的项目，未收到回执的复制不计成功。
            if (copied != 0 || skipped != 0 || failed != 0)
                record?.Invoke(new(copied, skipped, failed));
        }
    }
}
