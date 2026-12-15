using System.Globalization;
using System.IO;
using FatFish.Core.Net;
using Xunit;

namespace FatFish.Core.Tests;

/// <summary>
/// 官方导出账单的解析测试。
/// </summary>
/// <remarks>
/// 这些用例锁的都是**踩过一次就会静默算错钱**的地方：
///   * <c>request_count</c> 行没有单价 —— 顺着 price 算会把请求数乘进花费里；
///   * 同一个计费类型在不同月份拼写不一致（<c>…_token</c> / <c>…_tokens</c>）——
///     按全等匹配会让某些月份少算一大截，而且不报错；
///   * 峰谷两档单价并存 —— 必须逐行相加，不能「均价 × 总量」。
/// 全部不联网：只喂字符串。
/// </remarks>
public sealed class PlatformUsageTests
{
    private const string Header =
        "user_id,utc_date,model,name,api_key_name,api_key,type,price,amount\n";

    private static string Csv(params string[] lines) => Header + string.Join("\n", lines);

    private static IReadOnlyList<PlatformUsageRow> Parse(string csv)
    {
        using var reader = new StringReader(csv);
        return PlatformUsageService.AggregateCsv(reader);
    }

    [Fact]
    public void AggregateCsv_SumsCostPerDayAndKey()
    {
        var rows = Parse(Csv(
            "u,20261029,deepseek-flash,deepseek-flash,verifier,sk-a,output_tokens,0.000004,1000",
            "u,20261029,deepseek-flash,deepseek-flash,verifier,sk-a,request_count,,12",
            "u,20261029,deepseek-flash,deepseek-flash,operator2,sk-b,output_tokens,0.000004,500",
            "u,20261030,deepseek-flash,deepseek-flash,verifier,sk-a,output_tokens,0.000004,250"));

        Assert.Equal(3, rows.Count);

        var v29 = rows.Single(r => r.Date == new DateOnly(2026, 10, 29) && r.KeyName == "verifier");
        Assert.Equal(0.004m, v29.Cost);
        Assert.Equal(12, v29.Requests);
        Assert.Equal(1000, v29.OutputTokens);

        var m29 = rows.Single(r => r.Date == new DateOnly(2026, 10, 29) && r.KeyName == "operator2");
        Assert.Equal(0.002m, m29.Cost);
        Assert.Equal(0, m29.Requests);
    }

    [Fact]
    public void AggregateCsv_RequestCountRowHasNoPrice_DoesNotAddCost()
    {
        var rows = Parse(Csv("u,20261029,m,n,verifier,sk-a,request_count,,1262"));

        var row = rows.Single();
        Assert.Equal(0m, row.Cost);      // 请求数不能乘出钱来
        Assert.Equal(1262, row.Requests);
        Assert.Equal(0, row.CacheMissTokens);
    }

    [Theory]
    [InlineData("input_cache_miss_token")]
    [InlineData("input_cache_miss_tokens")]
    public void AggregateCsv_TokenTypeSpellingDiffersByMonth_IsStillCounted(string type)
    {
        var rows = Parse(Csv("u,20261029,m,n,verifier,sk-a," + type + ",0.000001,1000000"));

        var row = rows.Single();
        Assert.Equal(1_000_000, row.CacheMissTokens);
        Assert.Equal(1m, row.Cost);
    }

    [Fact]
    public void AggregateCsv_PeakAndOffPeakPrices_BothCounted()
    {
        // 同一类型出现两档单价：逐行相加 = 3.67 + 10.06（10-29 的真实形状）
        var rows = Parse(Csv(
            "u,20261029,m,n,verifier,sk-a,input_cache_miss_tokens,0.000002,1836180",
            "u,20261029,m,n,verifier,sk-a,input_cache_miss_tokens,0.000001,10060207"));

        var row = rows.Single();
        Assert.Equal(11_896_387, row.CacheMissTokens);
        Assert.Equal(13.7326m, Math.Round(row.Cost, 4));
    }

    [Fact]
    public void AggregateCsv_CountsFunctionCallCost()
    {
        var rows = Parse(Csv("u,20261029,m,n,search,sk-c,function_call,0.005,3"));

        var row = rows.Single();
        Assert.Equal(0.015m, row.Cost);
        Assert.Equal("search", row.KeyName);
    }

    [Fact]
    public void AggregateCsv_SkipsMalformedRowsInsteadOfThrowing()
    {
        var rows = Parse(Csv(
            "",
            "u,不是日期,m,n,verifier,sk-a,output_tokens,0.000004,10",
            "u,20261029",
            "u,20261029,m,n,verifier,sk-a,output_tokens,0.000004,10"));

        Assert.Single(rows);
        Assert.Equal(0.00004m, rows[0].Cost);
    }

    [Fact]
    public void AggregateCsv_OrdersByDateAscending()
    {
        var rows = Parse(Csv(
            "u,20261030,m,n,b,sk-b,output_tokens,0.000004,10",
            "u,20261029,m,n,a,sk-a,output_tokens,0.000004,10"));

        Assert.Equal(new DateOnly(2026, 10, 29), rows[0].Date);
        Assert.Equal(new DateOnly(2026, 10, 30), rows[1].Date);
    }

    [Theory]
    [InlineData('a')]
    public void SplitCsv_HandlesQuotedFieldsAndEscapedQuotes(char _)
    {
        var cells = PlatformUsageService.SplitCsv("a,\"b,with,commas\",\"say \"\"hi\"\"\",d");

        Assert.Equal(4, cells.Count);
        Assert.Equal("a", cells[0]);
        Assert.Equal("b,with,commas", cells[1]);
        Assert.Equal("say \"hi\"", cells[2]);
        Assert.Equal("d", cells[3]);
    }

    [Theory]
    [InlineData("sk-0000000000000000000000000000dead", true)]
    [InlineData("Bearer sk-0000000000000000000000000000dead", true)]
    [InlineData("\"sk-0000000000000000000000000000dead\"", true)]
    [InlineData("", false)]
    [InlineData("sk-too-short", false)]
    [InlineData("https://platform.deepseek.com/some/long/path/here", false)]
    [InlineData("sk-0000000000000000 0000000000000000", false)]
    public void LooksLikeToken_RejectsObviousMistakes(string value, bool expected)
        => Assert.Equal(expected, PlatformUsageService.LooksLikeToken(value));

    [Fact]
    public void MissPerRequest_IsZeroWhenNoRequests()
    {
        var row = new PlatformUsageRow(new DateOnly(2026, 10, 29), "verifier", 1m, 0, 0, 1000, 0);

        Assert.Equal(0, row.MissPerRequest);
    }

    // ---------------------------------------------------------------- 峰谷拆分

    [Theory]
    [InlineData("0.000002", "0.000001", true)]      // 峰/谷正好 2 倍（实测 deepseek-flash）
    [InlineData("0.0000002", "0.0000001", true)]
    [InlineData("0.0000002", "0.00000002", false)]  // 10 倍：跨期调价，不是峰谷
    [InlineData("0.000003", "0.000002", false)]     // 1.5 倍：不在容差内
    public void DetectTiers_OnlyAcceptsTwoToOneRatio(string high, string low, bool expected)
    {
        var got = PlatformUsageService.DetectTiers([D(high), D(low)]);

        Assert.Equal(expected, got is not null);

        if (expected)
        {
            Assert.Equal(D(high), got!.Value.Peak);
            Assert.Equal(D(low), got.Value.OffPeak);
        }
    }

    [Fact]
    public void DetectTiers_SinglePriceMeansNoSplit()
        => Assert.Null(PlatformUsageService.DetectTiers([D("0.000002")]));

    [Fact]
    public void DetectTiers_ThreePricesMeansNoSplit()
        => Assert.Null(PlatformUsageService.DetectTiers([D("0.000001"), D("0.000002"), D("0.000004")]));

    [Fact]
    public void DetectTiers_EmptyIsNull()
        => Assert.Null(PlatformUsageService.DetectTiers([]));

    [Fact]
    public void AggregateCsv_SplitsPeakAndOffPeakCost_WhenSameTypeHasTwoPrices()
    {
        var row = Parse(Csv(
            "u,20261029,deepseek-flash,deepseek-flash,verifier,sk-a,input_cache_miss_tokens,0.000002,1000000",
            "u,20261029,deepseek-flash,deepseek-flash,verifier,sk-a,input_cache_miss_tokens,0.000001,3000000")).Single();

        Assert.Equal(5m, row.Cost);         // 高价 100 万 × 2 元/M + 低价 300 万 × 1 元/M
        Assert.Equal(2m, row.PeakCost);     // 高价那行
        Assert.Equal(3m, row.OffPeakCost);  // 低价那行
        Assert.Equal(0m, row.UntieredCost);
        Assert.True(row.HasTierSplit);
    }

    [Fact]
    public void AggregateCsv_PriceChangeAcrossPeriods_IsNotMistakenForPeakSplit()
    {
        // 10 倍差（实测 2026-04 的 deepseek-v4-flash / input_cache_hit）：那是调价。
        // 把它当峰谷，会让 4 月整月的账拆错 —— 这是这个判定最容易踩的坑。
        var row = Parse(Csv(
            "u,20260425,deepseek-v4-flash,m,verifier,sk-a,input_cache_hit_tokens,0.0000002,1000000",
            "u,20260425,deepseek-v4-flash,m,verifier,sk-a,input_cache_hit_tokens,0.00000002,1000000")).Single();

        Assert.Equal(0.22m, row.Cost);
        Assert.Equal(0m, row.PeakCost);
        Assert.Equal(0m, row.OffPeakCost);
        Assert.Equal(0.22m, row.UntieredCost);
        Assert.False(row.HasTierSplit);
    }

    [Fact]
    public void AggregateCsv_TierDecisionIsPerModel_NotPerType()
    {
        // 同一个 type、同一天、同一个 key，但两个模型：
        //   deepseek-flash 出现峰谷两档（2 / 1 元每 M），deepseek-v4-pro 只有一个单价（3 元每 M）。
        // ★ 若按 type 而不是 (model, type) 判定，这三行会被当成「三个单价」而整体放弃分档，
        //   或者更糟：把 3 元那行错归进峰/谷。
        var row = Parse(Csv(
            "u,20261029,deepseek-flash,m,verifier,sk-a,input_cache_miss_tokens,0.000002,1000000",
            "u,20261029,deepseek-flash,m,verifier,sk-a,input_cache_miss_tokens,0.000001,1000000",
            "u,20261029,deepseek-v4-pro,m,verifier,sk-a,input_cache_miss_tokens,0.000003,1000000")).Single();

        Assert.Equal(6m, row.Cost);          // 2 + 1 + 3
        Assert.Equal(2m, row.PeakCost);
        Assert.Equal(1m, row.OffPeakCost);
        Assert.Equal(3m, row.UntieredCost);  // v4-pro 那 3 元：分不出峰谷，如实留在未分档
    }

    private static decimal D(string value) => decimal.Parse(value, CultureInfo.InvariantCulture);
}
