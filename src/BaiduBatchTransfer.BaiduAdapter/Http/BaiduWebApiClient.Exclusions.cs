using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using BaiduBatchTransfer.Core.Domain;

namespace BaiduBatchTransfer.BaiduAdapter.Http;

public sealed partial class BaiduWebApiClient
{
    public async Task<FilePreview> PreviewFilesAsync(AccountSession session, ShareReference share,
        FileExclusionRules rules, CancellationToken token)
    {
        try
        {
            var source = await ResolveShareAsync(session, share, token).ConfigureAwait(false);
            return (await ScanAsync(session, share, source, rules, token).ConfigureAwait(false)).Preview;
        }
        catch (BaiduWebApiException e)
        {
            throw new InvalidDataException(e.ErrorKind switch
            {
                BaiduErrorKind.InvalidLink => "分享链接不可用",
                BaiduErrorKind.InvalidExtractionCode => "提取码错误",
                BaiduErrorKind.VerificationRequired => "需要百度验证",
                BaiduErrorKind.ExpiredLogin => "请重新登录网盘",
                _ => "目录读取不完整，请稍后重试"
            });
        }
    }

    // 提交与事后核对共享同一份用户批准的清单。目录变化时禁止退回整包转存。
    private async Task<ResolvedShare> ApplyApprovalAsync(AccountSession session, ShareReference share,
        ResolvedShare source, CancellationToken token)
    {
        if (share.Filter is not { } approval) return source;
        try
        {
            var plan = await ScanAsync(session, share, source, approval.Rules, token).ConfigureAwait(false);
            if (plan.Items.Length == 0 || plan.Preview.Digest != approval.Digest)
                throw new InvalidDataException();
            return source with { Items = plan.Items };
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or OverflowException or JsonException)
        {
            throw new BaiduWebApiException(BaiduErrorKind.FileSelectionChanged, SubmissionAcceptance.DefinitelyNotAccepted);
        }
    }

    private async Task<(FilePreview Preview, ImmutableArray<ShareSourceItem> Items)> ScanAsync(
        AccountSession session, ShareReference share, ResolvedShare source, FileExclusionRules rules,
        CancellationToken token)
    {
        var matcher = rules.Compile();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<FileDecision>();
        var catalog = new List<string> { JsonSerializer.Serialize(new[] { source.ShareId, source.ShareUk }) };
        var flattened = false;
        const int pageSize = 100;
        var requestCount = 0;

        async Task<(List<ShareSourceItem> Kept, bool Changed)> Visit(string? directory, string prefix, int depth)
        {
            if (depth > 24) throw new InvalidDataException("目录超过 24 层");
            var kept = new List<ShareSourceItem>();
            var changed = false;
            var listed = 0;
            for (int page = 1; ; page++)
            {
                token.ThrowIfCancellationRequested();
                if (++requestCount > 500) throw new InvalidDataException("目录过多，请拆分分享");
                var parameters = new Dictionary<string,string>
                {
                    ["shorturl"] = share.StableShareId[0] == '1' ? share.StableShareId[1..] : share.StableShareId,
                    ["page"] = page.ToString(CultureInfo.InvariantCulture),
                    ["num"] = "100", ["web"] = "1", ["clienttype"] = "0", ["app_id"] = "250528"
                };
                if (directory is null) parameters["root"] = "1";
                else parameters["dir"] = directory;
                using var doc = await SendJsonAsync(session, HttpMethod.Get, ApiUri("/share/list", parameters),
                    null, token, source.ShareCookie).ConfigureAwait(false);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !int.TryParse(ReadString(root,"errno"), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    throw new InvalidDataException("无法读取目录");
                EnsureSuccess(root, SubmissionAcceptance.DefinitelyNotAccepted);
                if (!root.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("未返回文件清单");
                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) throw new InvalidDataException("文件信息不完整");
                    var id = ReadString(item, "fs_id", "fsid");
                    var name = ReadString(item, "server_filename", "filename");
                    var kind = ReadString(item, "isdir");
                    long size = 0;
                    if (string.IsNullOrWhiteSpace(name) || name.Contains('/') || string.IsNullOrEmpty(id) ||
                        !id.All(char.IsAsciiDigit) || !seen.Add(id) || kind is not ("0" or "1") ||
                        (kind == "0" && !long.TryParse(ReadString(item,"size"), NumberStyles.None,
                            CultureInfo.InvariantCulture, out size)))
                        throw new InvalidDataException("文件信息不完整或目录重复");
                    if (seen.Count > 20000) throw new InvalidDataException("单个分享超过 2 万项，请拆分");
                    listed++;
                    var path = prefix + name;
                    var decision = matcher.Match(path, kind == "1" ? null : size);
                    catalog.Add(JsonSerializer.Serialize(new { id, path, size, kind, decision.Skip }));
                    var entry = new ShareSourceItem(id, name, size);
                    if (decision.Skip)
                    {
                        rows.Add(decision);
                        changed = true;
                        continue;
                    }
                    if (kind == "1" && rules.Recursive)
                    {
                        var dirPath = ReadString(item, "path");
                        if (string.IsNullOrWhiteSpace(dirPath) || !dirPath.StartsWith('/') ||
                            !dirPath.EndsWith("/" + name, StringComparison.Ordinal) ||
                            (directory is not null && dirPath != directory.TrimEnd('/') + "/" + name))
                            throw new InvalidDataException("子目录路径不完整");
                        var child = await Visit(dirPath, path + "/", depth + 1).ConfigureAwait(false);
                        if (child.Changed)
                        {
                            changed = true;
                            flattened |= child.Kept.Count != 0;
                            kept.AddRange(child.Kept);
                            continue;
                        }
                        if (child.Kept.Count == 0)
                        {
                            rows.Add(new(path, null, true, "空目录"));
                            changed = true;
                            continue;
                        }
                    }
                    else rows.Add(decision);
                    kept.Add(entry);
                }
                bool? more = null;
                if (root.TryGetProperty("has_more", out var flag) || root.TryGetProperty("hasmore", out flag))
                    more = flag.ToString().ToLowerInvariant() switch
                    {
                        "true" or "1" => true,
                        "false" or "0" => false,
                        _ => throw new InvalidDataException("无法确认目录分页")
                    };
                var total = ReadLong(root, "total");
                if (more == false || (more is null && (list.GetArrayLength() < pageSize || total > 0 && total == listed)))
                {
                    if (total > listed) throw new InvalidDataException("目录未读完");
                    break;
                }
                if (list.GetArrayLength() == 0) throw new InvalidDataException("目录分页异常");
            }
            return (kept, changed);
        }

        var (items, _) = await Visit(null, "", 0).ConfigureAwait(false);
        if (rows.Count == 0) throw new InvalidDataException("没有可读取的文件");
        if (items.Count > 1000) throw new InvalidDataException("保留项目过多，请拆分分享");
        if (flattened && items.Select(i => i.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Count)
            throw new InvalidDataException("不同子目录中保留的文件同名，请拆分分享");
        return (new FilePreview(rows, Fingerprint(catalog), flattened), items.ToImmutableArray());
    }
}
