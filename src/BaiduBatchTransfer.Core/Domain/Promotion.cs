using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace BaiduBatchTransfer.Core.Domain;

// 云端素材只持久化同一网盘账号内的文件标识及版本。禁止把一个账号的路径套用给其他账号。
public sealed record PromotionItem(string Id, string Path, bool Folder, string ContentTag = "", long Modified = 0)
{
    [JsonIgnore] public string Name => Path[(Path.LastIndexOf('/') + 1)..];
    [JsonIgnore] public string Parent => Path.LastIndexOf('/') <= 0 ? "/" : Path[..Path.LastIndexOf('/')];
    [JsonIgnore] public string Kind => Folder ? "文件夹" : "文件";
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id) || string.IsNullOrWhiteSpace(Path) || Path == "/" ||
            Path.Length > 4096 || new RemotePath(Path).Value != Path || Path.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(Name))
            throw new InvalidDataException("请重新选择网盘文件或目录。");
    }
    public override string ToString() => "网盘项目";
}

public sealed record PromotionAsset(PromotionItem File, string Keywords, string Group)
{
    public override string ToString() => "推广素材";
}

public sealed record PromotionPlan(Guid AccountId, int Mode, int Depth, bool ChildrenOnly,
    ImmutableArray<PromotionAsset> Assets, Guid Seed)
{
    public const int Fixed = 0, All = 1, RandomOne = 2, ByKeyword = 3;
    public static IReadOnlyList<string> Modes { get; } = ["固定一份", "全部插入", "随机一份", "按目录关键词"];
    public static string[] Terms(string input) => input.Split(
        [',','，',';','；','、','\r','\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    public void Validate()
    {
        if (AccountId == Guid.Empty || Mode is < Fixed or > ByKeyword || Depth is < 0 or > 3 ||
            (ChildrenOnly && Depth == 0) || Seed == Guid.Empty)
            throw new ArgumentException("请检查账号、插入方式和目录范围。");
        if (Assets.IsDefaultOrEmpty || Assets.Length > 100) throw new ArgumentException("请勾选 1 至 100 个推广文件。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Assets)
        {
            item.File.Validate();
            if (item.File.Folder || !names.Add(item.File.Name))
                throw new ArgumentException("选中的素材有同名文件，请分别配置。");
            if (item.Keywords is null || item.Group is null || item.Keywords.Length > 256 || item.Group.Length > 40)
                throw new ArgumentException("关键词最多 256 字，分组最多 40 字。");
            if (Mode == ByKeyword && Terms(item.Keywords).Length == 0)
                throw new ArgumentException("请为每份已勾选的素材填写目录关键词。");
        }
    }
    public override string ToString() => "广告插入方案";
}

public interface IPromotionDrive
{
    Task<IReadOnlyList<PromotionItem>> ListAsync(string directory, CancellationToken token);
    Task CopyAsync(PromotionItem file, PromotionItem target, CancellationToken token);
}
