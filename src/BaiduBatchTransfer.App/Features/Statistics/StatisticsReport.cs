using System.Data;
using BaiduBatchTransfer.Core.Domain;

namespace BaiduBatchTransfer.App.Features.Statistics;

public sealed class Measures(string name)
{
    public string Name { get; } = name;
    public long Collected, Valid, Invalid, Password, Unknown, Transfer, TransferOk, TransferFailed,
        Share, ShareOk, ShareFailed, Reused, Cancelled, CancelledShares, Requests, Hits, NoResults;
    public long? Views, Downloads, Saves;
    public string TransferRate => Rate(TransferOk, TransferFailed);
    public string ShareRate => Rate(ShareOk, ShareFailed);
    public static string Rate(long ok, long bad) => ok + bad == 0 ? "—" : $"{ok * 100d / (ok + bad):0.#}%";
    public void Traffic(string metric, long n)
    {
        if (metric == "View") Views = (Views ?? 0) + n;
        if (metric == "Download") Downloads = (Downloads ?? 0) + n;
        if (metric == "Transfer") Saves = (Saves ?? 0) + n;
    }
    public void Operation(bool share, string status, long count)
    {
        if (!share)
        {
            Transfer += count;
            if (status == "Succeeded") TransferOk += count;
            if (status == "Failed") TransferFailed += count;
            if (status == "Cancelled") Cancelled += count;
        }
        else
        {
            Share += count;
            if (status is "Succeeded" or "ReusedExisting") ShareOk += count;
            if (status == "ReusedExisting") Reused += count;
            if (status == "Failed") ShareFailed += count;
            if (status == "Cancelled") CancelledShares += count;
        }
    }
    public void Add(KeywordCounts k)
    {
        Collected += k.Found;
        Valid += k.Valid;
        Invalid += k.Invalid;
        Password += k.Password;
        Unknown += k.Unknown;
    }
}

public sealed record StatisticsSection(DataTable Table, string Caption)
{
    public const string ShareDetails = "分享明细";
    // 行与真实分享的关联单独留在内存，列、筛选副本和 Excel 均不包含标识或链接。
    internal Dictionary<DataRow,(string AccountId,string ShareId)> ShareKeys { get; } = new();
    // 用强类型条件筛选，标题中的通配符、引号和中括号按普通文字匹配。
    internal DataView ForAccount(string search, string? state, string? accountId) =>
        FilterShares(Table, search, state, accountId == null ? null :
            row => ShareKeys.TryGetValue(row, out var key) && key.AccountId == accountId);

    public static DataView FilterShares(DataTable rows, string search, string? state, Func<DataRow,bool>? include = null)
    {
        var query = search.Trim();
        return rows.AsEnumerable()
            .Where(r => (include == null || include(r)) && (state is null || r.Field<string>("当前状态") == state) &&
                        (query.Length == 0 || r.Field<string>("分享标题")?.Contains(query, StringComparison.OrdinalIgnoreCase) == true))
            .AsDataView();
    }
    public string Title => Table.TableName;
    public override string ToString() => Title;
}

public sealed class StatisticsReport
{
    public DateOnly From { get; }
    public DateOnly To { get; }
    public bool Historical { get; }
    public string Scope => Historical ? "历史累计（留存任务及当前分享的最新快照）" : $"{From:yyyy-MM-dd} 至 {To:yyyy-MM-dd}";
    public SortedDictionary<string, Measures> Days { get; } = new(StringComparer.Ordinal);
    internal Measures Day(string key)
    {
        if (!Days.TryGetValue(key,out var row)) Days[key] = row = new(key);
        return row;
    }
    public Dictionary<string, Measures> Accounts { get; } = new();
    public Dictionary<(string,string), Measures> Resources { get; } = new();
    public Dictionary<string, Measures> Keywords { get; } = new();
    public Dictionary<(string Stage,string Code),long> Errors { get; } = new();
    public Dictionary<string,string> ResourceOwners { get; } = new();
    public Measures Total { get; } = new("合计");
    public long Copied, CopySkipped, CopyFailed, Excluded, SavedBytes, Duplicates, Runs, NoLink, MissingPassword, Dead,
        Empty, Interrupted, Unattributed, Monitored, InvalidShares, NoResults;
    public int TrafficDays;
    public bool Missed;
    public DateTimeOffset? Synced;
    internal Dictionary<string, DateTimeOffset> AccountSyncTimes { get; } = new();
    internal AccountChoice[] AccountChoices()
    {
        var numbers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        return [new(null, "全部账号"), .. Accounts.Select(a =>
        {
            var n = numbers[a.Value.Name] = numbers.GetValueOrDefault(a.Value.Name) + 1;
            return new AccountChoice(a.Key, n == 1 ? a.Value.Name : $"{a.Value.Name}（{n}）");
        })];
    }
    internal sealed record AccountChoice(string? Id, string Name)
    {
        public override string ToString() => Name;
    }
    public StatisticsReport(DateOnly from, DateOnly to, bool historical = false)
    {
        Historical = historical;
        if (historical) from = DateOnly.MinValue;
        if (to < from || (!historical && to.DayNumber - from.DayNumber >= 366))
            throw new ArgumentException("起止日期应按先后顺序，最多选择 366 天。");
        From = from;
        To = to;
        if (Historical) return;
        for (var offset = 0; offset <= to.DayNumber - from.DayNumber; offset++)
        {
            var key = from.AddDays(offset).ToString("yyyy-MM-dd");
            Days.Add(key, new(key));
        }
    }
    internal Measures Word(string word)
    {
        if (!Keywords.TryGetValue(word, out var row))
            Keywords[word] = row = new(word.Length > 0 ? word : "来源未标注");
        return row;
    }
    public void AddCollection(CollectionSummary summary)
    {
        var day = Day(summary.Day.ToString("yyyy-MM-dd"));
        Runs++;
        if (summary.State != "完成") Interrupted++;
        Duplicates += summary.Duplicates;
        NoLink += summary.NoLink;
        MissingPassword += summary.NoPassword;
        Dead += summary.Dead;
        Empty += summary.Empty;
        var unknown = summary.Words.Any(k => k.Word.Length == 0 && k.Found > 0);
        foreach (var k in summary.Words)
        {
            var word = Word(k.Word);
            word.Add(k);
            Total.Add(k);
            day.Add(k);
            if (k.Word.Length == 0) continue;
            word.Requests++;
            if (k.Found > 0) word.Hits++;
            if (!unknown && summary.State == "完成")
            {
                Total.Requests++;
                if (k.Found > 0) Total.Hits++;
                else { word.NoResults++; NoResults++; }
            }
        }
    }
    public static string N(long? number) => number?.ToString("N0") ?? "—";
    public static string CountText(long? value) => value switch
    {
        >= 100000000 => $"{value / 100000000d:0.##} 亿",
        >= 100000 => $"{value / 10000d:0.##} 万",
        _ => N(value)
    };
    public IReadOnlyList<(string Label,long? Value,string Tip)> Cards =>
    [
        ("知道采集", Total.Collected, "按任务开始日，暂停、续采按同一任务更新"),
        ("验证可用", Total.Valid, "采集结果中最后一次检测可访问的数量"),
        ("转存成功", Total.TransferOk, $"转存 {Total.Transfer} 次，成功率 {Total.TransferRate}"),
        ("分享成功", Total.ShareOk, $"包含复用 {Total.Reused} 次，成功率 {Total.ShareRate}"),
        (Historical ? "累计浏览" : "浏览量", Total.Views, Historical ? "当前监控分享的最新累计浏览量" : "分享明细中可计算的每日浏览量之和"),
        (Historical ? "累计下载" : "下载量", Total.Downloads, Historical ? "当前监控分享的最新累计下载量" : "分享明细中可计算的每日下载量之和"),
        (Historical ? "累计被转存" : "被转存", Total.Saves, "别人将分享保存到网盘的次数"),
        ("当前失效", Synced is null && Monitored == 0 ? null : InvalidShares, $"最新快照共 {Monitored} 条，不受日期筛选影响")
    ];

    public IReadOnlyList<StatisticsSection> BuildTables()
    {
        var tabs = new List<StatisticsSection>();
        DataTable Tab(string name, string caption, string[] headers, int text = 1)
        {
            var table = new DataTable(name);
            for (int i = 0; i < headers.Length; i++)
                table.Columns.Add(headers[i], i < text ? typeof(string) : typeof(long));
            tabs.Add(new(table, caption));
            return table;
        }
        var accounts = Tab("账号排行", Historical ? "按当前分享累计被转存量排序。转存和分享只统计本机保留的操作记录。" : "按被转存量排序。转存、分享按任务创建日计，同一资源分发给两个账号计两次。",
            ["网盘账号","转存成功","分享成功","浏览","下载","被转存"]);
        foreach (var a in Accounts.Values.OrderByDescending(x => x.Saves).ThenByDescending(x => x.ShareOk).ThenBy(x => x.Name))
            accounts.Rows.Add(a.Name,a.TransferOk,a.ShareOk,a.Views,a.Downloads,a.Saves);
        var hot = Tab(StatisticsSection.ShareDetails, "按被转存量、下载量、浏览量降序排列，同一账号的同一分享只计算一次。",
            ["分享标题","网盘账号","当前状态","浏览","下载","被转存"],3);
        var shareKeys = tabs[^1].ShareKeys;
        foreach (var pair in Resources.OrderByDescending(x => x.Value.Saves).ThenByDescending(x => x.Value.Downloads)
                     .ThenByDescending(x => x.Value.Views).ThenBy(x => x.Value.Name))
        {
            var r = pair.Value;
            var row = hot.Rows.Add(r.Name,Accounts[pair.Key.Item1].Name,ResourceOwners[pair.Key.Item1 + "/" + pair.Key.Item2],r.Views,r.Downloads,r.Saves);
            shareKeys.Add(row, pair.Key);
        }
        var words = Tab("关键词", "仅统计由知道采集直接送入转存且来源明确的分享。未命中只统计正常完成、来源完整的任务。",
            ["采集关键词","采集","有效","分享成功","浏览","下载","被转存","使用次数","未命中"]);
        foreach (var w in Keywords.Values.OrderByDescending(x => x.Saves).ThenByDescending(x => x.ShareOk)
                     .ThenByDescending(x => x.Collected).ThenBy(x => x.Name))
            words.Rows.Add(w.Name,w.Collected,w.Valid,w.ShareOk,w.Views,w.Downloads,w.Saves,w.Requests,w.NoResults);
        var collection = Tab("知道采集", "从本版开始记录。检测状态以采集列表最近一次检查为准，未检查不算失效。",
            ["采集指标","统计结果","说明"],3);
        void Row(DataTable t,string title,object value,string note) => t.Rows.Add(title,value.ToString(),note);
        Row(collection,"采集任务",Runs,$"其中暂停、停止或中断 {Interrupted} 次");
        Row(collection,"采集资源",Total.Collected,"同一任务的断点数据不重复累计");
        Row(collection,"不同关键词",Keywords.Values.Count(w => w.Requests > 0),"仅统计区间内提交的词");
        Row(collection,"关键词命中率",Measures.Rate(Total.Hits,NoResults),$"完成任务命中 {Total.Hits} 次，未命中 {NoResults} 次");
        Row(collection,"重复跳过",Duplicates,"重复链接或启用名称去重时的重复名称");
        Row(collection,"可访问",Total.Valid,$"已失效 {Total.Invalid} 条，提取码问题 {Total.Password} 条");
        Row(collection,"未检测",Total.Collected-Total.Valid-Total.Invalid-Total.Password-Total.Unknown,$"另有 {Total.Unknown} 条暂无法判断");
        Row(collection,"未找到链接",NoLink,$"另外缺提取码 {MissingPassword} 次");
        Row(collection,"详情页异常",Dead+Empty,$"已失效 {Dead}，空详情 {Empty}");
        var transfer = Tab("转存分享", "以创建日归属，显示当前结果。成功率仅计算已成功和已失败的操作，取消及等待不计入分母。",
            ["业务指标","统计结果","说明"],3);
        Row(transfer,"转存操作",Total.Transfer,$"成功 {Total.TransferOk}，失败 {Total.TransferFailed}，取消 {Total.Cancelled}");
        Row(transfer,"转存成功率",Total.TransferRate,$"待处理或暂停 {Total.Transfer-Total.TransferOk-Total.TransferFailed-Total.Cancelled}");
        Row(transfer,"分享操作",Total.Share,$"成功 {Total.ShareOk}，失败 {Total.ShareFailed}，取消 {Total.CancelledShares}");
        Row(transfer,"分享成功率",Total.ShareRate,$"含复用 {Total.Reused}，独立分享也计入");
        Row(transfer,"广告插入",Copied,$"实际复制完成，跳过 {CopySkipped}，未确认 {CopyFailed}");
        Row(transfer,"排除项目",Excluded,"已确认任务的预览排除数，含文件夹");
        Row(transfer,"预计节省",FileDecision.FormatSize(SavedBytes),"已知文件大小之和，不含目录估算，不乘账号数");
        Row(transfer,"当前失效分享",Cards[7].Value is long n ? N(n) : "—",$"最新监控快照共 {Monitored} 条");
        var errors = Tab("失败原因", "按失败次数排序。仅显示状态代码，不读取原始报错、链接或账号凭据。",
            ["环节","原因","错误代码","次数"],3);
        foreach (var x in Errors.OrderByDescending(x => x.Value))
            errors.Rows.Add(x.Key.Stage, Explain(x.Key.Code), x.Key.Code, x.Value);
        var days = Tab(Historical ? "历史明细" : "每日明细", Historical
            ? "只列留有记录的日期。流量为当天同步的分享累计值，快照范围会变化，不能相加。"
            : "按北京时间统计。流量只累计有数据的日期，缺失显示为 —。",
            ["日期","采集","转存成功","分享成功","浏览","下载","被转存"]);
        foreach (var d in Days.Values.Reverse())
            days.Rows.Add(d.Name,d.Collected,d.TransferOk,d.ShareOk,d.Views,d.Downloads,d.Saves);
        return tabs;
    }
    private static string Explain(string code) => code switch
    {
        "AdInsertionFailed" => "广告插入未确认",
        "InvalidLink" or "InvalidShareLink" or "ExpiredShare" or "ShareExpired" => "分享无效或过期",
        "ExpiredLogin" or "LoginRequired" => "登录状态失效",
        "InsufficientCapacity" or "InsufficientSpace" or "QuotaExceeded" => "网盘空间不足",
        "RetryExhausted" => "重试次数已用完",
        "InvalidExtractionCode" or "WrongExtractionCode" => "提取码有误",
        "InvalidTargetPath" => "保存路径无效",
        "VerificationRequired" => "需要验证",
        "FileSelectionChanged" => "文件清单发生变化",
        "DuplicateSkipped" => "已有同名文件，跳过转存",
        "DuplicateEvidenceUnavailable" => "存在重复文件，无法确认分享对象",
        "FileCountLimitExceeded" => "文件数量超过当前账号限制",
        "TransientService" => "服务暂时不可用",
        _ => "请参考错误代码"
    };
}
