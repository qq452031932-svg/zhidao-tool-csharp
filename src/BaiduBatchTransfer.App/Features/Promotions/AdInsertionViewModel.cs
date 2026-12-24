using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using BaiduBatchTransfer.App.Features.Jobs;
using BaiduBatchTransfer.Application.Scheduling;
using BaiduBatchTransfer.Core.Domain;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BaiduBatchTransfer.App.Features.Promotions;

public sealed class AssetRow(PromotionItem file) : ObservableObject
{
    private bool selected = true;
    private string keywords = "", group = "";
    public PromotionItem File { get; } = file;
    public bool Selected { get => selected; set => SetProperty(ref selected, value); }
    public string Keywords { get => keywords; set => SetProperty(ref keywords, value); }
    public string Group { get => group; set => SetProperty(ref group, value); }
    public PromotionAsset Snapshot() => new(File, Keywords.Trim(), Group.Trim());
    public override string ToString() => "网盘素材";
}

public sealed class AdInsertionViewModel : ObservableObject
{
    private sealed record Settings(int Mode, int Depth, bool ChildrenOnly, Dictionary<Guid,ObservableCollection<AssetRow>> Library);
    private readonly Dictionary<Guid,ObservableCollection<AssetRow>> library = new();
    private readonly string? path;
    private bool enabled, childrenOnly, busy;
    private int mode, depth;
    private WizardAccountOption? account;
    private string status = "手动插入前请先预览。已有同名项或内容相同的文件会跳过。";
    private PromotionItem[] targets = [];
    private PromotionPlan? previewPlan;
    internal PromotionServices? Service { get; }
    public AdInsertionViewModel(string? path, PromotionServices? service)
    {
        this.path = path;
        Service = service;
        if (!File.Exists(path)) return;
        try
        {
            var saved = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)) ?? throw new InvalidDataException();
            if (saved.Mode is < 0 or > 3 || saved.Depth is < 0 or > 3) throw new InvalidDataException();
            foreach (var pair in saved.Library)
            {
                foreach (var row in pair.Value)
                {
                    row.File.Validate();
                    if (row.File.Folder || row.Keywords is null || row.Group is null) throw new InvalidDataException();
                    Observe(row);
                }
                library.Add(pair.Key, pair.Value);
            }
            mode = saved.Mode;
            depth = saved.Depth;
            childrenOnly = depth > 0 && saved.ChildrenOnly;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            library.Clear();
            status = "上次保存的素材库无法读取，请重新添加。";
        }
    }

    public bool Enabled { get => enabled; set => SetProperty(ref enabled, value); }
    public bool Busy
    {
        get => busy;
        set
        {
            if (!SetProperty(ref busy, value)) return;
            OnPropertyChanged(nameof(Idle));
            OnPropertyChanged(nameof(CanExecute));
        }
    }
    public bool Idle => !Busy;
    public string Status { get => status; set => SetProperty(ref status, value); }
    public IReadOnlyList<string> Modes => PromotionPlan.Modes;
    public IReadOnlyList<string> Depths { get; } = ["仅目标目录", "向下 1 层", "向下 2 层", "向下 3 层"];
    public int Mode
    {
        get => mode;
        set
        {
            if (value < 0 || !SetProperty(ref mode, value)) return;
            ClearPreview();
            OnPropertyChanged(nameof(ModeHelp));
        }
    }
    public string ModeHelp => Mode switch
    {
        0 => "使用第一份勾选的素材，每个目录插入一份。",
        1 => "每个目录插入全部勾选的素材。",
        2 => "每个目录随机选一份，同批重试保持不变。",
        _ => "目录名包含任一关键词即匹配，多词用逗号分隔。"
    };
    public int Depth
    {
        get => depth;
        set
        {
            if (value < 0 || !SetProperty(ref depth, value)) return;
            if (depth == 0) ChildrenOnly = false;
            OnPropertyChanged(nameof(CanExcludeTop));
            ClearPreview();
        }
    }
    public bool CanExcludeTop => Depth > 0;
    public bool ChildrenOnly { get => childrenOnly; set { if (SetProperty(ref childrenOnly, value)) ClearPreview(); } }
    public IReadOnlyList<WizardAccountOption> Accounts { get; private set; } = [];
    public WizardAccountOption? Account
    {
        get => account;
        set
        {
            if (!SetProperty(ref account, value)) return;
            if (value is not null) library.TryAdd(value.AccountId, []);
            SetTargets([]);
            OnPropertyChanged(nameof(Assets));
            OnPropertyChanged(nameof(CountText));
        }
    }
    public void ReplaceAccounts(IEnumerable<WizardAccountOption> options)
    {
        var next = options.Where(a => a.IsEnabled && !a.IsDeleted && a.Status == "Active").ToArray();
        if (next.SequenceEqual(Accounts)) return;
        var current = Account?.AccountId;
        Accounts = next;
        OnPropertyChanged(nameof(Accounts));
        Account = next.FirstOrDefault(a => a.AccountId == current) ?? next.FirstOrDefault();
        if (Account is null) Status = "暂无可用网盘账号。请先在账号管理登录，或查看离线示例。";
    }
    public IReadOnlyList<AssetRow> Assets => Account is null ? [] : library[Account.AccountId];
    public string CountText => $"已选 {Assets.Count(x => x.Selected)} / {Assets.Count}";
    public ObservableCollection<InsertionRow> Rows { get; } = new();
    public bool CanExecute => Idle && previewPlan != null && Rows.Any(r => r.Ready);
    public string TargetText => targets.Length switch
    {
        0 => "请选择存放资源的网盘文件夹",
        1 => targets[0].Path,
        _ => $"共 {targets.Length} 个目录 · {targets[0].Path} 等"
    };
    public string TargetPaths => string.Join(Environment.NewLine, targets.Select(x => x.Path));
    public IReadOnlyList<PromotionItem> Targets => targets;
    public void SetTargets(PromotionItem[] folders)
    {
        ClearPreview();
        targets = folders;
        OnPropertyChanged(nameof(TargetText));
        OnPropertyChanged(nameof(TargetPaths));
    }
    private void Observe(AssetRow row) => row.PropertyChanged += (_, _) =>
    {
        OnPropertyChanged(nameof(CountText));
        ClearPreview();
    };
    public void AddFiles(IEnumerable<PromotionItem> files)
    {
        if (Account is null) throw new InvalidOperationException("请先选择网盘账号。");
        var list = library[Account.AccountId];
        foreach (var file in files)
        {
            file.Validate();
            if (file.Folder) throw new ArgumentException("请添加文件。");
            var old = list.FirstOrDefault(x => x.File.Id == file.Id || x.File.Path == file.Path);
            if (old?.File == file) continue;
            var row = new AssetRow(file) { Keywords = old?.Keywords ?? "", Group = old?.Group ?? "" };
            Observe(row);
            if (old is not null) list[list.IndexOf(old)] = row;
            else list.Add(row);
        }
        RefreshAssets();
    }
    public void Remove(AssetRow row)
    {
        if (Account is null) return;
        library[Account.AccountId].Remove(row);
        RefreshAssets();
        Status = "已移出素材库，网盘原文件不受影响。";
    }
    public void ChooseGroup(AssetRow row)
    {
        foreach (var entry in Assets)
            entry.Selected = string.Equals(entry.Group.Trim(), row.Group.Trim(), StringComparison.OrdinalIgnoreCase);
    }
    private void RefreshAssets()
    {
        ClearPreview();
        OnPropertyChanged(nameof(Assets));
        OnPropertyChanged(nameof(CountText));
    }
    public void Save()
    {
        if (path is null) throw new IOException();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new Settings(Mode, Depth, ChildrenOnly, library)));
        File.Move(temp, path, true);
        Status = "已保存素材和规则。自动插入开关仅在本次运行有效。";
    }
    public PromotionPlan[] BuildPlans(IEnumerable<Guid> owners)
    {
        var seed = Guid.NewGuid();
        return owners.Distinct().Select(owner =>
        {
            var selected = Accounts.FirstOrDefault(x => x.AccountId == owner)
                ?? throw new InvalidOperationException("账号状态有变化，请重新选择。");
            if (!library.TryGetValue(owner, out var items) || !items.Any(x => x.Selected))
                throw new InvalidOperationException($"请先为「{selected.DisplayName}」勾选推广素材。");
            var checkedItems = items.Where(x => x.Selected);
            if (Mode == PromotionPlan.Fixed) checkedItems = checkedItems.Take(1);
            var plan = new PromotionPlan(owner, Mode, Depth, ChildrenOnly, [..checkedItems.Select(x => x.Snapshot())], seed);
            plan.Validate();
            return plan;
        }).ToArray();
    }
    public void ClearPreview()
    {
        if (Rows.Count > 0) Status = "设置已变动，请重新预览。";
        Rows.Clear();
        previewPlan = null;
        OnPropertyChanged(nameof(CanExecute));
    }
    public void ShowPreview(PromotionPlan? plan, IReadOnlyList<InsertionRow> rows)
    {
        ClearPreview();
        foreach (var row in rows) Rows.Add(row);
        previewPlan = plan;
        OnPropertyChanged(nameof(CanExecute));
        var ready = Rows.Count(r => r.Ready);
        Status = plan is null ? "离线示例 · 模拟按目录关键词匹配，仅展示效果，不能执行。" :
            $"预览完成 · 待插入 {ready} 项，跳过 {Rows.Count - ready} 项，未写入网盘。";
    }
    public PromotionPlan TakePreview()
    {
        var plan = previewPlan ?? throw new InvalidOperationException("请先重新预览。");
        previewPlan = null;
        OnPropertyChanged(nameof(CanExecute));
        if (Account?.AccountId != plan.AccountId) throw new InvalidOperationException("请重新选择账号。");
        return plan;
    }
}
