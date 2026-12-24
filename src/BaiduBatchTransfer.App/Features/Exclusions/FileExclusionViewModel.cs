using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using BaiduBatchTransfer.Core.Domain;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BaiduBatchTransfer.App.Features.Exclusions;

public sealed class FileExclusionViewModel : ObservableObject
{
    private static readonly Dictionary<string, FileExclusionRules> Defaults = new()
    {
        ["通用去广告"] = new("扫码关注, 加群领取, 推广链接, 关注公众号", "url, lnk", "广告推广, 扫码进群", "", "解压密码, 使用说明, 目录索引"),
        ["小说资源"] = new("关注公众号, 扫码领取", "url, lnk", "广告推广", "txt, epub, mobi, azw3, pdf, zip, rar, 7z", "解压密码, 阅读说明"),
        ["学习资料"] = new("扫码领取, 推广链接", "url, lnk", "广告推广", "pdf, doc, docx, ppt, pptx, xls, xlsx, mp4, mp3, zip, rar, 7z", "解压密码, 使用说明, 课程目录"),
        ["影视资源"] = new("试看广告, 扫码关注", "url, lnk", "广告推广", "mkv, mp4, avi, mov, ts, m4v, srt, ass, vtt, sup", "解压密码, 使用说明"),
        ["软件资源"] = new("扫码关注, 加群领取", "url, lnk", "广告推广", "", "解压密码, 安装说明, 使用说明")
    };
    private readonly string store;
    private Dictionary<string, FileExclusionRules> custom = new();
    private sealed record Settings(bool Enabled, FileExclusionRules Rules, Dictionary<string,FileExclusionRules> Custom);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, MaxDepth = 8 };
    public ObservableCollection<string> Templates { get; } = new(Defaults.Keys);
    public string[] Units { get; } = ["B", "KB", "MB", "GB"];
    public string[] Views { get; } = ["全部", "只看排除", "只看保留"];
    public FileExclusionViewModel(string store)
    {
        this.store = store;
        Load();
    }

    private string names = "", extensions = "", folders = "", only = "", protect = "", minimum = "0", unit = "KB";
    private bool recursive, enabled, loading;
    private string sample = "第一章 视频.mp4 | 160 MB\n扫码关注.jpg | 85 KB\n课程讲义.pdf | 3 MB\n解压密码.txt | 80 B\n推广链接.url | 1 KB\n广告推广/\n阅读笔记.epub | 550 KB";
    private string message = "", summary = "", error = "", view = "全部", template = Defaults.Keys.First();
    private IReadOnlyList<FileDecision> rows = [];
    public string Template { get => template; set { if (value is not null) SetProperty(ref template, value); } }
    public string Names { get => names; set { if (SetProperty(ref names, value)) Changed(); } }
    public string Extensions { get => extensions; set { if (SetProperty(ref extensions, value)) Changed(); } }
    public string Folders { get => folders; set { if (SetProperty(ref folders, value)) Changed(); } }
    public string Only { get => only; set { if (SetProperty(ref only, value)) Changed(); } }
    public string Protected { get => protect; set { if (SetProperty(ref protect, value)) Changed(); } }
    public string Minimum { get => minimum; set { if (SetProperty(ref minimum, value)) Changed(); } }
    public string Unit { get => unit; set { if (value is not null && SetProperty(ref unit, value)) Changed(); } }
    public bool Recursive { get => recursive; set { if (SetProperty(ref recursive, value)) Changed(); } }
    public bool Enabled { get => enabled; set { if (SetProperty(ref enabled, value)) Changed(); } }
    public string Sample { get => sample; set { if (SetProperty(ref sample, value)) Preview(); } }
    public string Message { get => message; private set => SetProperty(ref message, value); }
    public string Summary { get => summary; private set => SetProperty(ref summary, value); }
    public string Error { get => error; private set => SetProperty(ref error, value); }
    public string View { get => view; set { if (SetProperty(ref view, value)) OnPropertyChanged(nameof(VisibleRows)); } }
    public IEnumerable<FileDecision> VisibleRows => rows.Where(r => View == "全部" || r.Skip == (View == "只看排除"));

    public FileExclusionRules Snapshot()
    {
        var rules = new FileExclusionRules(Names, Extensions, Folders, Only, Protected, ToBytes(Minimum, Unit), Recursive);
        rules.Compile();
        return rules;
    }

    private static long ToBytes(string text, string unit)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var scale = unit.ToUpperInvariant() switch { "B" => 1L, "KB" => 1024L, "MB" => 1048576L, "GB" => 1073741824L, _ => 0L };
        if (scale == 0 || !decimal.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount)
            || amount < 0 || amount > long.MaxValue / scale)
            throw new ArgumentException("请输入非负的文件大小，例如 0.5 MB。");
        return (long)decimal.Ceiling(amount * scale);
    }

    private void Changed()
    {
        if (loading) return;
        Message = "当前修改用于下一批次，保存后重启仍有效。";
        Preview();
    }

    private void Preview()
    {
        try
        {
            var matcher = Snapshot().Compile();
            var list = new List<FileDecision>();
            foreach (var line in Sample.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (list.Count >= 500) throw new ArgumentException("示例试算最多支持 500 行。");
                var fields = line.Split('|', 2, StringSplitOptions.TrimEntries);
                var file = fields[0].Replace('\\','/');
                if (file.Length == 0) throw new ArgumentException("示例缺少文件名。");
                var dir = file.EndsWith('/');
                if (!dir && fields.Length < 2)
                    throw new ArgumentException("请给示例文件补填大小，例如 讲义.pdf | 3 MB。");
                long? length = null;
                if (!dir)
                {
                    var raw = fields[1].Trim();
                    var number = raw.TrimEnd('b','B','k','K','m','M','g','G');
                    if (string.IsNullOrWhiteSpace(number)) throw new ArgumentException("示例大小需要数字。");
                    length = ToBytes(number, number == raw ? "B" : raw[number.Length..]);
                }
                var parts = file.TrimEnd('/').Split('/');
                var skippedFolder = parts.Take(parts.Length - 1).Select(p => matcher.Match(p, null)).FirstOrDefault(x => x.Skip);
                if (!Recursive && parts.Length > 1) list.Add(matcher.Match(parts[0], null) with { Path = file });
                else if (skippedFolder is not null) list.Add(new(file, length, true, skippedFolder.Reason));
                else list.Add(matcher.Match(file, length));
            }
            rows = list;
            var count = rows.Count(r => r.Skip);
            Summary = $"保留 {rows.Count - count} 项    排除 {count} 项    约省 {FileDecision.FormatSize(rows.Where(r => r.Skip).Sum(r => r.Bytes ?? 0))}";
            Error = "";
        }
        catch (Exception e) when (e is ArgumentException or OverflowException)
        {
            rows = [];
            Summary = "";
            Error = e is ArgumentException ? e.Message : "文件大小超出支持范围。";
        }
        OnPropertyChanged(nameof(VisibleRows));
    }

    public void Load()
    {
        try
        {
            var saved = File.Exists(store) ? Read<Settings>(store) : new Settings(false, Defaults.First().Value, new());
            saved.Rules.Compile();
            if (saved.Custom is null || saved.Custom.Count > 100) throw new InvalidDataException();
            foreach (var item in saved.Custom) item.Value.Compile();
            custom = saved.Custom;
            Templates.Clear();
            foreach (var key in Defaults.Keys.Concat(custom.Keys)) Templates.Add(key);
            loading = true;
            Enabled = saved.Enabled;
            Template = Templates.FirstOrDefault(key => Get(key) == saved.Rules) ?? Templates[0];
            SetRules(saved.Rules);
            Message = File.Exists(store) ? "已载入本机规则。" : "默认关闭。启用后，在开始转存时预览真实清单。";
        }
        catch
        {
            loading = true;
            Enabled = false;
            SetRules(Defaults.First().Value);
            Message = "规则文件无法读取，已关闭排除。请检查后重新保存。";
        }
    }

    private FileExclusionRules Get(string name) => Defaults.TryGetValue(name, out var rule) ? rule : custom[name];
    private void SetRules(FileExclusionRules r)
    {
        r.Compile();
        loading = true;
        Names = r.Names; Extensions = r.Extensions; Folders = r.Folders; Only = r.Only; Protected = r.Protected;
        Recursive = r.Recursive;
        var size = r.MinimumBytes;
        var index = 0;
        while (size > 0 && index < 3 && size % 1024 == 0) { size /= 1024; index++; }
        Unit = Units[size == 0 ? 1 : index];
        Minimum = size.ToString(CultureInfo.InvariantCulture);
        loading = false;
        Changed();
    }

    public void ApplyTemplate() => SetRules(Get(Template));
    public void SaveAs(string name)
    {
        name = name.Trim();
        if (name.Length is 0 or > 32 || Defaults.ContainsKey(name) || custom.ContainsKey(name) || custom.Count >= 100)
            throw new ArgumentException("请使用 1 至 32 个字符的新名称，最多 100 个自定义模板。");
        custom.Add(name, Snapshot());
        try { Save(); }
        catch { custom.Remove(name); throw; }
        Templates.Add(name);
        Template = name;
    }
    public void DeleteTemplate()
    {
        if (!custom.Remove(Template, out var removed)) throw new ArgumentException("内置模板不能删除。");
        var key = Template;
        try { Save(); }
        catch { custom.Add(key, removed); throw; }
        Template = Defaults.First().Key;
        Templates.Remove(key);
        Message = "已删除自定义模板，当前规则仍保留。";
    }
    public void Save()
    {
        var settings = new Settings(Enabled, Snapshot(), custom);
        Directory.CreateDirectory(Path.GetDirectoryName(store)!);
        var temp = store + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temp, JsonSerializer.Serialize(settings, Json)); File.Move(temp, store, true); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        Message = Enabled ? "已保存。下次开始转存时先预览文件。" : "已保存，文件排除当前关闭。";
    }

    private static T Read<T>(string path) where T : class
    {
        if (new FileInfo(path).Length > 2_000_000) throw new InvalidDataException();
        return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) ?? throw new InvalidDataException();
    }
    public void Import(string path)
    {
        if (Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase))
        {
            if (new FileInfo(path).Length > 64000) throw new InvalidDataException();
            var words = File.ReadAllText(path, new UTF8Encoding(false, true));
            var next = string.Join(", ", new[] { Names, words.Trim() }.Where(s => !string.IsNullOrWhiteSpace(s)));
            new FileExclusionRules(Names: next).Compile();
            Names = next;
        }
        else SetRules(Read<FileExclusionRules>(path));
        Message = "已导入，请检查试算结果后保存。";
    }
    public void Export(string path) => File.WriteAllText(path, JsonSerializer.Serialize(Snapshot(), Json));
}
