using System.Globalization;
using System.Text.Json;
using BaiduBatchTransfer.Core.Domain;

namespace BaiduBatchTransfer.BaiduAdapter.Http;

public sealed partial class BaiduWebApiClient
{
    public async Task<IPromotionDrive> OpenPromotionDriveAsync(AccountSession session, CancellationToken token)
    {
        var key = await GetTokenAsync(session, token).ConfigureAwait(false);
        return new PromotionDrive(this, session, key);
    }

    private sealed class PromotionDrive(BaiduWebApiClient api, AccountSession session, string key) : IPromotionDrive
    {
        public async Task<IReadOnlyList<PromotionItem>> ListAsync(string directory, CancellationToken token)
        {
            if (new RemotePath(directory).Value != directory) throw new InvalidDataException("无效的网盘目录。");
            var items = new List<PromotionItem>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int page = 1; page <= 200; page++)
            {
                token.ThrowIfCancellationRequested();
                var uri = ApiUri("/api/list", new()
                {
                    ["dir"] = directory, ["order"] = "name", ["desc"] = "0", ["showempty"] = "1",
                    ["web"] = "1", ["page"] = page.ToString(CultureInfo.InvariantCulture), ["num"] = "100",
                    ["bdstoken"] = key, ["clienttype"] = "0"
                });
                using var result = await api.GetJsonAsync(session, uri, token).ConfigureAwait(false);
                var root = result.RootElement;
                if (ReadString(root, "errno") != "0" || !root.TryGetProperty("list", out var array) ||
                    array.ValueKind != JsonValueKind.Array) throw new InvalidDataException("目录读取失败。");
                foreach (var item in array.EnumerateArray())
                {
                    var id = ReadString(item, "fs_id", "fsid");
                    var path = ReadString(item, "path");
                    var folder = ReadString(item, "isdir");
                    if (string.IsNullOrEmpty(id) || !seen.Add(id) || string.IsNullOrEmpty(path) ||
                        folder is not ("0" or "1")) throw new InvalidDataException("网盘清单不完整。");
                    var entry = new PromotionItem(id, path, folder == "1", ReadString(item, "md5") ?? "",
                        ReadLong(item, "server_mtime", "local_mtime"));
                    entry.Validate();
                    if (entry.Parent != directory) throw new InvalidDataException("目录已经变化。");
                    items.Add(entry);
                }
                var flag = root.TryGetProperty("has_more", out var more) || root.TryGetProperty("hasmore", out more)
                    ? more.ToString().ToLowerInvariant() : null;
                var total = ReadLong(root, "total");
                if (flag is "0" or "false" || (flag is null && (array.GetArrayLength() < 100 || total == items.Count && total > 0)))
                {
                    if (total > items.Count) throw new InvalidDataException("目录未读取完整。");
                    return items;
                }
                if (array.GetArrayLength() == 0) throw new InvalidDataException("目录分页异常。");
            }
            throw new InvalidDataException("目录过大，请选择子目录。");
        }

        public async Task CopyAsync(PromotionItem file, PromotionItem target, CancellationToken token)
        {
            file.Validate();
            target.Validate();
            if (file.Folder || !target.Folder || file.Parent == target.Path)
                throw new InvalidDataException("源文件或目标不正确。");
            // 固定为复制，冲突时失败。任何不确定响应都只核对，不盲目重发。
            var uri = ApiUri("/api/filemanager", new()
            {
                ["opera"] = "copy", ["async"] = "0", ["onnest"] = "fail", ["ondup"] = "fail",
                ["bdstoken"] = key, ["web"] = "1", ["clienttype"] = "0", ["channel"] = "chunlei"
            });
            var files = new[] { new { path = file.Path, dest = target.Path, newname = file.Name, ondup = "fail" } };
            using var doc = await api.PostFormJsonAsync(session, uri, new()
            {
                ["filelist"] = JsonSerializer.Serialize(files), ["async"] = "0", ["ondup"] = "fail"
            }, token).ConfigureAwait(false);
            var root = doc.RootElement;
            if (ReadString(root, "errno") != "0" || (root.TryGetProperty("info", out var info) &&
                info.ValueKind == JsonValueKind.Array && info.EnumerateArray().Any(i => ReadString(i,"errno") is not (null or "0"))))
                throw new InvalidDataException("网盘未确认复制。");
            for (int i = 0; i < 3; i++)
            {
                if (i != 0) await Task.Delay(TimeSpan.FromSeconds(i), token).ConfigureAwait(false);
                var after = await ListAsync(target.Path, token).ConfigureAwait(false);
                if (after.Any(x => !x.Folder && x.Name == file.Name && x.Id != file.Id &&
                    (file.ContentTag.Length == 0 || x.ContentTag.Equals(file.ContentTag, StringComparison.OrdinalIgnoreCase))))
                    return;
            }
            throw new InvalidDataException("复制结果待核对。");
        }
    }
}
