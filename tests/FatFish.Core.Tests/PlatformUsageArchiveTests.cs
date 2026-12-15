using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FatFish.Core.Net;
using Xunit;

namespace FatFish.Core.Tests;

/// <summary>
/// 账单归档的测试 —— 重点锁「什么时候必须重拉」。
/// </summary>
/// <remarks>
/// 这里防的是用户明确点出的那个漏账场景：
///   账单按 UTC 日结，某天最后几小时的消费可能**晚于**归档才落库。
///   如果月末一到就把上月标成「已完成」，那段尾巴就永远丢了。
/// 所以判定不是「这个月归过了没有」，而是：
///   ① 现在还在沉淀期 → 每次都拉；② 上次是在沉淀期内抓的 → 补拉一次；③ 两者都过了 → 冻结。
/// 另外锁住「归档存的是原件」：写进去的 CSV 能被重新聚合成同样的行。
/// </remarks>
public sealed class PlatformUsageArchiveTests : IDisposable
{
    private readonly string _root;

    private const string Header = "user_id,utc_date,model,name,api_key_name,api_key,type,price,amount\n";

    public PlatformUsageArchiveTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "fatfish_usage_" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>本机时区（+08:00）的某个时刻 —— 不用 Parse，避免区域设置差异。</summary>
    private static DateTimeOffset At(int year, int month, int day, int hour = 0, int minute = 0)
        => new(year, month, day, hour, minute, 0, TimeSpan.FromHours(8));

    private static MonthlyUsage Sample(int year, int month, DateTimeOffset fetchedAt)
    {
        var csv = Header
                  + "u,20261029,deepseek-flash,deepseek-flash,verifier,sk-a,output_tokens,0.000004,1000\n"
                  + "u,20261029,deepseek-flash,deepseek-flash,verifier,sk-a,request_count,,12\n"
                  + "u,20261030,deepseek-flash,deepseek-flash,operator3,sk-b,input_cache_miss_tokens,0.000001,5000\n";

        using var reader = new StringReader(csv);
        var rows = PlatformUsageService.AggregateCsv(reader);

        return new MonthlyUsage(year, month, rows, csv, fetchedAt);
    }

    // ---------------------------------------------------------------- 是否重拉

    [Fact]
    public void NeedsRefresh_NoArchive_IsTrue()
        => Assert.True(PlatformUsageArchive.NeedsRefresh(2026, 10, At(2026, 11, 27, 22), fetchedAt: null));

    [Fact]
    public void NeedsRefresh_StillInsideSettleWindow_IsTrue_EvenIfArchivedRightNow()
    {
        // 本月：月末在 12-01，沉淀到 12-04。现在 11-27，还在沉淀期 → 每次都要拉
        Assert.True(PlatformUsageArchive.NeedsRefresh(
            2026, 11, At(2026, 11, 27, 22), At(2026, 11, 27, 21)));
    }

    [Fact]
    public void NeedsRefresh_ArchivedDuringSettleWindow_IsTrue()
    {
        // 10 月末 11-01 + 3 天 = 11-04 才齐；上次是 10-31 抓的 → 那次必然不全，必须补拉
        Assert.True(PlatformUsageArchive.NeedsRefresh(
            2026, 10, At(2026, 11, 27, 22), At(2026, 10, 31, 23)));
    }

    [Fact]
    public void NeedsRefresh_ArchivedAfterSettleWindow_IsFalse()
    {
        // 11-10 抓的（晚于 11-04 的齐备点）→ 冻结，永远读归档
        Assert.False(PlatformUsageArchive.NeedsRefresh(
            2026, 10, At(2026, 11, 27, 22), At(2026, 11, 10, 9)));
    }

    [Fact]
    public void NeedsRefresh_UsesUtcMonthBoundary()
    {
        // 月末边界按 UTC：北京时间 11-01 08:00 == UTC 11-01 00:00，
        // 此时 10 月刚结束、沉淀期还没过 → 仍要拉（这正是「漏掉某日后半段」的高发窗口）
        var now = At(2026, 11, 1, 8);

        Assert.True(PlatformUsageArchive.NeedsRefresh(2026, 10, now, fetchedAt: null));
        Assert.True(PlatformUsageArchive.NeedsRefresh(2026, 10, now, At(2026, 10, 31, 20)));
    }

    [Fact]
    public void SettledAtUtc_IsMonthEndPlusSettleWindow()
    {
        var settled = PlatformUsageArchive.SettledAtUtc(2026, 10);

        Assert.Equal(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero) + PlatformUsageArchive.SettleWindow, settled);
    }

    // ---------------------------------------------------------------- 读写

    [Fact]
    public void WriteThenRead_RoundTripsRowsAndStamp()
    {
        var archive = new PlatformUsageArchive(_root);
        var fetchedAt = At(2026, 11, 27, 22, 15);

        archive.Write(Sample(2026, 10, fetchedAt));

        Assert.True(archive.TryRead(2026, 10, out var rows, out var stamp));

        // 示例 CSV 有 3 行，但聚合口径是「天 × key」：
        // 10-29 的 verifier 有 output_tokens + request_count 两行 → 合成 1 行；10-30 的 operator3 另 1 行。
        Assert.Equal(2, rows.Count);
        Assert.Equal(new DateOnly(2026, 10, 29), rows[0].Date);
        Assert.Equal(0.004m, rows.Single(r => r.Date == new DateOnly(2026, 10, 29)).Cost);

        Assert.NotNull(stamp);
        Assert.Equal(fetchedAt, stamp!.FetchedAt);
        Assert.Equal(2, stamp.RowCount);
    }

    [Fact]
    public void Write_LeavesNoTemporaryFiles()
    {
        var archive = new PlatformUsageArchive(_root);

        archive.Write(Sample(2026, 10, At(2026, 11, 27, 22)));

        Assert.Empty(Directory.GetFiles(archive.Directory, "*.tmp"));
        Assert.True(File.Exists(Path.Combine(archive.Directory, "amount-2026-10.csv")));
        Assert.True(File.Exists(Path.Combine(archive.Directory, "meta-2026-10.json")));
    }

    [Fact]
    public void TryRead_MissingMonth_IsFalse()
    {
        var archive = new PlatformUsageArchive(_root);

        Assert.False(archive.TryRead(2026, 9, out var rows, out var stamp));
        Assert.Empty(rows);
        Assert.Null(stamp);
    }

    [Fact]
    public void GetStamp_CorruptMeta_IsNullInsteadOfThrowing()
    {
        var archive = new PlatformUsageArchive(_root);
        archive.Write(Sample(2026, 10, At(2026, 11, 27, 22)));

        File.WriteAllText(Path.Combine(archive.Directory, "meta-2026-10.json"), "{ 这不是 json ");

        Assert.Null(archive.GetStamp(2026, 10));
    }

    [Fact]
    public void List_ReturnsAllArchivedMonthsInOrder()
    {
        var archive = new PlatformUsageArchive(_root);

        archive.Write(Sample(2026, 11, At(2026, 11, 27, 22)));
        archive.Write(Sample(2026, 9, At(2026, 11, 27, 22)));

        var months = archive.List()
            .Select(s => s.Year + "-" + s.Month.ToString("00", CultureInfo.InvariantCulture))
            .ToList();

        Assert.Equal(new List<string> { "2026-09", "2026-11" }, months);
    }

    [Fact]
    public void Stamp_DescribeMentionsFetchTimeAndRows()
    {
        var stamp = new ArchiveStamp(2026, 10, At(2026, 11, 27, 22, 15), 39, "usage/export");

        var text = stamp.Describe();

        Assert.Contains("2026-10", text);
        Assert.Contains("39", text);
    }

    [Fact]
    public void EmptyMonth_IsArchivedAndReadBackAsEmpty_InsteadOfBeingTreatedAsMissing()
    {
        // 平台对「没有消费的月份」照样返回一个只有表头的 ZIP。
        // 这种月份必须能被记住 —— 否则每次打开都会重拉一遍，永远不收敛。
        var archive = new PlatformUsageArchive(_root);

        archive.Write(new MonthlyUsage(2026, 8, [], Header, At(2026, 11, 27, 22)));

        Assert.True(archive.TryRead(2026, 8, out var rows, out var stamp));
        Assert.Empty(rows);
        Assert.NotNull(stamp);
        Assert.Equal(0, stamp!.RowCount);

        // 空归档 + 已过沉淀期 → 不再重拉
        Assert.False(PlatformUsageArchive.NeedsRefresh(2026, 8, At(2026, 11, 27, 22), stamp.FetchedAt));
    }

    [Fact]
    public void MonthWithNoArchiveFile_IsStillReportedMissing()
    {
        // 「查过了、确实是空」与「还没查过」必须能分辨
        var archive = new PlatformUsageArchive(_root);

        Assert.False(archive.TryRead(2026, 7, out _, out _));
        Assert.True(PlatformUsageArchive.NeedsRefresh(2026, 7, At(2026, 11, 27, 22), fetchedAt: null));
    }
}
