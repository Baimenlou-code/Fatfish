using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace FatFish.Core.Net;

/// <summary>
/// 某个已归档月份的时间戳。
/// </summary>
/// <param name="Year">年。</param>
/// <param name="Month">月。</param>
/// <param name="FetchedAt">**抓取时刻**（不是「这个月归过了」）。</param>
/// <param name="RowCount">归档时聚合出多少行（对不上说明文件被动过）。</param>
/// <param name="Source">来源标记，目前固定是 <c>usage/export</c>。</param>
public sealed record ArchiveStamp(int Year, int Month, DateTimeOffset FetchedAt, int RowCount, string Source)
{
    /// <summary>给界面看的一行字，例如「2026-10 · 抓取于 11-27 22:15 · 39 行」。</summary>
    public string Describe()
        => $"{Year}-{Month:00} · 抓取于 {FetchedAt.ToLocalTime():MM-dd HH:mm} · {RowCount} 行";
}

/// <summary>
/// 官方账单的本地归档：把 <c>amount-YYYY-M.csv</c> 原件按月初存到
/// <c>&lt;工作台&gt;/logs/usage/archive/</c>，供离线查看与「已结算月份不再重拉」。
/// </summary>
/// <remarks>
/// ★ 为什么要存**原件**而不是聚合结果：解析规则将来会变（<c>input_cache_miss_token</c>
///   单复数就曾经不一致），存原件可以重算；存结果等于把当时的理解固化进磁盘。
///
/// ★ 为什么不能只记「这个月归过了」（用户 2026-11-27 明确指出的坑）：
///   账单按 **UTC 日**结，某天最后几小时的消费可能**晚于**归档才落库。
///   如果 11-01 就把 10 月标成「已完成」，10-31 尾部的消费就永远漏了。
///   所以判断依据是「该月最后一个 UTC 日之后是否已过沉淀窗口」+「上次抓取时刻是否在那之后」：
///
///     现在还没过沉淀期            → 每次都重拉（本月/上月）
///     现在过了，但上次是在沉淀期内抓的 → 重拉一次（那次抓到的很可能不全）
///     两者都过了                  → 冻结，永远读归档
///
///   沉淀窗口默认 3 天（<see cref="SettleWindow"/>），覆盖「日结 + 出账延迟」的常见量级；
///   真发现还有漏账，把它调大即可，判定逻辑不用动。
/// </remarks>
public sealed class PlatformUsageArchive
{
    /// <summary>月末之后还会补数据的时间窗。调大＝更保守（多拉几次），调小＝更省请求。</summary>
    public static readonly TimeSpan SettleWindow = TimeSpan.FromDays(3);

    private static readonly JsonSerializerOptions MetaOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    public PlatformUsageArchive(string workspaceRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);

        Directory = Path.Combine(workspaceRoot, "logs", "usage", "archive");
    }

    /// <summary>归档目录（可能还不存在）。</summary>
    public string Directory { get; }

    private string CsvPath(int year, int month) => Path.Combine(Directory, $"amount-{year}-{month:00}.csv");

    private string MetaPath(int year, int month) => Path.Combine(Directory, $"meta-{year}-{month:00}.json");

    /// <summary>读时间戳；没有归档、或 meta 坏了都返回 null。</summary>
    public ArchiveStamp? GetStamp(int year, int month)
    {
        try
        {
            var path = MetaPath(year, month);

            if (!File.Exists(path))
                return null;

            return JsonSerializer.Deserialize<ArchiveStamp>(File.ReadAllText(path), MetaOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 坏 meta 不该让整个窗口打不开：当作「没有归档」，重拉一次即可自愈。
            return null;
        }
    }

    /// <summary>
    /// 读某月的归档（CSV 原件重新聚合）。
    /// </summary>
    /// <returns>
    /// 有归档文件就返回 true —— **包括「该月本来就没有消费」的空归档**（只有表头、0 行）。
    /// </returns>
    /// <remarks>
    /// ★ 2026-11-27 修正：原先是 <c>return rows.Count &gt; 0</c>，于是空月份永远读不回来，
    ///   被当成「没归档」，每次打开都重拉一遍（平台对空月份也照样返回 367B 的 ZIP）。
    ///   而「查过了，确实没消费」和「还没查过」是两件事，必须能分辨：
    ///   前者应该冻结，后者才需要请求。
    /// </remarks>
    public bool TryRead(int year, int month, out IReadOnlyList<PlatformUsageRow> rows, out ArchiveStamp? stamp)
    {
        rows = [];
        stamp = GetStamp(year, month);

        try
        {
            var path = CsvPath(year, month);

            if (!File.Exists(path))
                return false;

            using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            rows = PlatformUsageService.AggregateCsv(reader);

            // 解析成功即算「有归档」：空表头也是有效结果（0 行 = 该月没有消费）
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformUsageException)
        {
            return false;
        }
    }

    /// <summary>把一个月的取数结果落盘（先写临时文件再原子替换，中途断电不会留半截）。</summary>
    public void Write(MonthlyUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);

        System.IO.Directory.CreateDirectory(Directory);

        var csv = CsvPath(usage.Year, usage.Month);
        var csvTmp = csv + ".tmp";
        File.WriteAllText(csvTmp, usage.RawCsv, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        File.Move(csvTmp, csv, overwrite: true);

        var meta = new ArchiveStamp(usage.Year, usage.Month, usage.FetchedAt, usage.Rows.Count, "usage/export");
        var metaPath = MetaPath(usage.Year, usage.Month);
        var metaTmp = metaPath + ".tmp";
        File.WriteAllText(metaTmp, JsonSerializer.Serialize(meta, MetaOptions));
        File.Move(metaTmp, metaPath, overwrite: true);
    }

    /// <summary>
    /// 这个月需不需要重新拉？—— 「印戳」判定的唯一入口。
    /// </summary>
    /// <param name="year">年。</param>
    /// <param name="month">月。</param>
    /// <param name="now">当前时刻（测试可注入）。</param>
    /// <param name="fetchedAt">归档里的抓取时刻；null = 没有归档。</param>
    public static bool NeedsRefresh(int year, int month, DateTimeOffset now, DateTimeOffset? fetchedAt)
    {
        if (month is < 1 or > 12)
            throw new ArgumentOutOfRangeException(nameof(month), month, "月份必须 1~12");

        // 账单日边界按 UTC 算：月末这一刻之后才算「这个月结束」
        var monthEndUtc = new DateTimeOffset(year, month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(1);
        var settledAtUtc = monthEndUtc + SettleWindow;

        var nowUtc = now.ToUniversalTime();

        // ① 现在还在沉淀期：这个月的数据还在长，每次都拉
        if (nowUtc < settledAtUtc)
            return true;

        // ② 没归档：当然要拉
        if (fetchedAt is null)
            return true;

        // ③ 上次是在沉淀期内抓的 —— 那一次很可能没抓到月末尾部，补拉一次
        if (fetchedAt.Value.ToUniversalTime() < settledAtUtc)
            return true;

        // ④ 归档发生在沉淀期之后：这份数据已经齐了，冻结
        return false;
    }

    /// <summary>给界面用：这个月的「沉淀期」还剩多久（过了就不再重拉）。</summary>
    public static DateTimeOffset SettledAtUtc(int year, int month)
        => new DateTimeOffset(year, month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(1) + SettleWindow;

    /// <summary>列出现有归档（按年月升序）。</summary>
    public IReadOnlyList<ArchiveStamp> List()
    {
        if (!System.IO.Directory.Exists(Directory))
            return [];

        var list = new List<ArchiveStamp>();

        foreach (var path in System.IO.Directory.EnumerateFiles(Directory, "meta-*.json"))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            var parts = name.Split('-');

            if (parts.Length != 3
                || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var year)
                || !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var month))
                continue;

            if (GetStamp(year, month) is { } stamp)
                list.Add(stamp);
        }

        return list.OrderBy(s => s.Year).ThenBy(s => s.Month).ToList();
    }
}
