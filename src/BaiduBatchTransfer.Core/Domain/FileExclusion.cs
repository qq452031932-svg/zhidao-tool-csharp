using System.Collections.Immutable;
using System.Text;

namespace BaiduBatchTransfer.Core.Domain;

/// <summary>同一套匹配器供规则试算、实际预览和转存复核使用。只判断是否跳过，不删除任何文件。</summary>
public sealed record FileExclusionRules(
    string Names = "", string Extensions = "", string Folders = "", string Only = "",
    string Protected = "", long MinimumBytes = 0, bool Recursive = true)
{
    public FileMatcher Compile() => new(this);
    public override string ToString() => "文件排除规则";
}

public sealed record FileApproval(FileExclusionRules Rules, string Digest);
public sealed record BatchFilePlan(FileExclusionRules Rules, ImmutableSortedDictionary<string,string> Hashes);
public sealed record FileDecision(string Path, long? Bytes, bool Skip, string Reason)
{
    public string Status => Skip ? "排除" : "保留";
    public string Size => Bytes is not { } size ? "文件夹" : FormatSize(size);
    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1073741824 => $"{bytes / 1073741824d:0.##} GB",
        >= 1048576 => $"{bytes / 1048576d:0.##} MB",
        >= 1024 => $"{bytes / 1024d:0.##} KB",
        _ => $"{bytes} B"
    };
}
public sealed record FilePreview(IReadOnlyList<FileDecision> Rows, string Digest, bool Flattened)
{
    public long SkippedBytes => Rows.Where(x => x.Skip).Sum(x => x.Bytes ?? 0);
}

public sealed class FileMatcher
{
    private readonly string[] names, folders, protect, exclude, include;
    private readonly long minimum;
    public FileMatcher(FileExclusionRules rules)
    {
        if (rules.MinimumBytes < 0) throw new ArgumentException("文件大小不能为负数。");
        minimum = rules.MinimumBytes;
        names = Parse(rules.Names);
        folders = Parse(rules.Folders);
        protect = Parse(rules.Protected);
        exclude = Parse(rules.Extensions, true);
        include = Parse(rules.Only, true);
        if (include.Intersect(exclude, StringComparer.OrdinalIgnoreCase).Any())
            throw new ArgumentException("同一后缀不能同时填入排除和仅保留。");
        if (names.Length + folders.Length + exclude.Length + include.Length == 0 && minimum == 0)
            throw new ArgumentException("请至少设置一条排除条件，或选择一个模板。");
    }

    private static string[] Parse(string value, bool extension = false)
    {
        if (value is null || value.Length > 8000) throw new ArgumentException("每项规则最多 8000 个字符。");
        var tokens = value.Normalize(NormalizationForm.FormKC).Split(
            [',',';','、','\r','\n','\t'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var unique = tokens.Select(t => extension ? t.TrimStart('*','.').ToLowerInvariant() : t)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (unique.Length > 500 || unique.Any(t => t.Length is 0 or > 150 ||
            (extension && t.Any(c => !char.IsLetterOrDigit(c) && c is not ('-' or '_' or '.')))))
            throw new ArgumentException("请检查后缀和关键词。每组最多 500 条，每条 1 至 150 个字符。");
        return unique;
    }

    public FileDecision Match(string path, long? size)
    {
        var name = path.Replace('\\','/').TrimEnd('/').Split('/')[^1].Normalize(NormalizationForm.FormKC);
        bool Has(string t) => name.Contains(t, StringComparison.OrdinalIgnoreCase);
        bool Ends(string t) => name.EndsWith("." + t, StringComparison.OrdinalIgnoreCase);
        if (protect.FirstOrDefault(Has) is { } keep)
            return new(path, size, false, $"白名单 · {keep}");
        if (size is null)
            return folders.FirstOrDefault(Has) is { } dir
                ? new(path, null, true, $"目录关键词 · {dir}")
                : new(path, null, false, "保留目录");
        if (names.FirstOrDefault(Has) is { } word) return new(path, size, true, $"名称含 {word}");
        if (exclude.FirstOrDefault(Ends) is { } ext) return new(path, size, true, $"排除 .{ext}");
        if (include.Length != 0 && !include.Any(Ends)) return new(path, size, true, "不在保留类型内");
        if (size.Value < minimum) return new(path, size, true, $"小于 {FileDecision.FormatSize(minimum)}");
        return new(path, size, false, "未命中排除条件");
    }
}
