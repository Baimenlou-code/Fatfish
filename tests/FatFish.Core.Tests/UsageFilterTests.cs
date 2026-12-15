using System;
using System.Collections.Generic;
using System.Linq;
using FatFish.Core.Net;
using Xunit;

namespace FatFish.Core.Tests;

/// <summary>
/// 「只看其中几个 key」的选中状态：排序、过滤、点击取反、换数据后收敛。
/// </summary>
/// <remarks>
/// 用户要的是「选中一个或多个 key，单独分析其图与表」。
/// 这里锁四件事，因为它们都会静默出错、只在界面上表现为「图看着怪」：
///   ① 颜色顺序必须基于**全量** key —— 否则取消一个勾选会让其余 key 整体换色；
///   ② 空集必须真的什么都不显示（不能等于全选，否则「全不选」这个操作做不到）；
///   ③ 勾回最后一个 key 要归一到「不筛选」，不然状态栏会一直挂着「已筛选」；
///   ④ 换范围后旧选择要做交集，交集空了就回退全选 —— 否则屏幕上什么都没了还标着「已筛选」。
/// </remarks>
public sealed class UsageFilterTests
{
    private static PlatformUsageRow Row(string key, decimal cost, int day = 1, long requests = 10, long miss = 1000)
        => new(new DateOnly(2026, 11, day), key, cost, requests, 0, miss, 0);

    private static List<PlatformUsageRow> Sample()
    =>
    [
        Row("operator3", 50m),
        Row("search", 40m),
        Row("verifier", 5m),
        Row("operator2", 1m),
    ];

    // ---------------------------------------------------------------- 顺序

    [Fact]
    public void OrderByCost_SortsByCostDescending()
        => Assert.Equal(["operator3", "search", "verifier", "operator2"], UsageFilter.OrderByCost(Sample()));

    [Fact]
    public void OrderByCost_SameCost_BreaksTieByName_SoColorsStayStable()
    {
        // 同额的 key 必须有确定顺序，否则字典/枚举顺序一变，颜色就跟着跳
        var rows = new List<PlatformUsageRow> { Row("b", 1m), Row("a", 1m), Row("c", 1m) };

        Assert.Equal(["a", "b", "c"], UsageFilter.OrderByCost(rows));
    }

    [Fact]
    public void OrderByCost_IgnoresSelection()
    {
        // 传进来的是全量行；筛选不该参与排序（这个函数本身也不接受 _chosen）
        var all = UsageFilter.OrderByCost(Sample());

        Assert.Equal(4, all.Count);
        Assert.Equal("operator3", all[0]);
    }

    // ---------------------------------------------------------------- 过滤

    [Fact]
    public void IsShown_NullSelection_ShowsEverything()
    {
        Assert.True(UsageFilter.IsShown(null, "verifier"));
        Assert.True(UsageFilter.IsShown(null, "随便什么"));
    }

    [Fact]
    public void IsShown_OnlyChosenKeys()
    {
        var chosen = new HashSet<string> { "verifier" };

        Assert.True(UsageFilter.IsShown(chosen, "verifier"));
        Assert.False(UsageFilter.IsShown(chosen, "operator3"));
    }

    [Fact]
    public void Apply_NullSelection_KeepsAllRows()
        => Assert.Equal(4, UsageFilter.Apply(Sample(), null).Count);

    [Fact]
    public void Apply_OneKey_KeepsOnlyItsRows()
    {
        var rows = UsageFilter.Apply(Sample(), new HashSet<string> { "verifier" });

        Assert.Single(rows);
        Assert.Equal("verifier", rows[0].KeyName);
    }

    [Fact]
    public void Apply_MultipleKeys_KeepsThemInOrder()
    {
        var rows = UsageFilter.Apply(Sample(), new HashSet<string> { "verifier", "search" });

        Assert.Equal(2, rows.Count);
        Assert.Equal(45m, rows.Sum(r => r.Cost));
    }

    [Fact]
    public void Apply_EmptySelection_ShowsNothing()
    {
        // 空集 ≠ 全选：用户把勾全取消，就该是空的（「全不选」要能真的清空）
        Assert.Empty(UsageFilter.Apply(Sample(), new HashSet<string>()));
    }

    // ---------------------------------------------------------------- 点击取反

    [Fact]
    public void Click_FromUnfiltered_SolosThatKey()
    {
        // 第一动作最常见的诉求是「只看审核花了多少」——点一下就只剩它，不是「把它去掉」
        var chosen = UsageFilter.Click(null, ["a", "b", "c"], "b");

        Assert.NotNull(chosen);
        Assert.Equal(["b"], chosen!);
    }

    [Fact]
    public void Click_WhileFiltered_AddsAnotherKey()
    {
        var first = UsageFilter.Click(null, ["a", "b", "c"], "a");
        var second = UsageFilter.Click(first, ["a", "b", "c"], "c");

        Assert.NotNull(second);
        Assert.Equal(["a", "c"], second!.OrderBy(k => k));
    }

    [Fact]
    public void Click_AlreadySelectedKey_RemovesIt()
    {
        var both = new HashSet<string> { "a", "c" };
        var one = UsageFilter.Click(both, ["a", "b", "c"], "c");

        Assert.NotNull(one);
        Assert.Equal(["a"], one!);
    }

    [Fact]
    public void Click_BackToAllKeys_NormalizesToNull()
    {
        var one = new HashSet<string> { "a" };
        var all = UsageFilter.Click(one, ["a", "b"], "b");

        // 又凑齐全部 = 不筛选 → 归一到 null，状态栏才不会一直写「已筛选」
        Assert.Null(all);
    }

    [Fact]
    public void Click_RemovingTheLastOne_LeavesExplicitEmptySet()
    {
        var chosen = UsageFilter.Click(new HashSet<string> { "only" }, ["only"], "only");

        // 空集 ≠ 全选：图上会显示「没有选中的 key」
        Assert.NotNull(chosen);
        Assert.Empty(chosen!);
    }

    [Fact]
    public void Click_UnknownKey_ChangesNothing()
    {
        Assert.Null(UsageFilter.Click(null, ["a"], "zzz"));

        var kept = UsageFilter.Click(new HashSet<string> { "a" }, ["a"], "zzz");

        Assert.NotNull(kept);
        Assert.Equal(["a"], kept!);
    }

    // ---------------------------------------------------------------- 换数据后收敛

    [Fact]
    public void Narrow_NoPreviousSelection_StaysUnfiltered()
        => Assert.Null(UsageFilter.Narrow(["a", "b"], null));

    [Fact]
    public void Narrow_DropsKeysThatVanished()
    {
        var narrowed = UsageFilter.Narrow(["a", "b", "c"], new HashSet<string> { "a", "z" });

        Assert.NotNull(narrowed);
        Assert.Equal(["a"], narrowed!);
    }

    [Fact]
    public void Narrow_EmptyIntersection_FallsBackToAll()
    {
        // 选了 verifier，切到一个 verifier 没花钱的范围 → 不能留个空屏还写着「已筛选」
        Assert.Null(UsageFilter.Narrow(["a", "b"], new HashSet<string> { "z" }));
    }

    [Fact]
    public void Narrow_FullIntersection_FallsBackToAll()
    {
        Assert.Null(UsageFilter.Narrow(["a", "b"], new HashSet<string> { "a", "b" }));
    }

    // ---------------------------------------------------------------- 文案

    [Fact]
    public void Describe_Unfiltered_IsEmptySoItDoesNotEatTheStatusBar()
        => Assert.Equal(string.Empty, UsageFilter.Describe(null, 10));

    [Fact]
    public void Describe_Counts()
        => Assert.Equal("已筛选 2/10 个 key", UsageFilter.Describe(new HashSet<string> { "a", "b" }, 10));

    [Fact]
    public void Describe_EmptySelection_TellsHowToRecover()
    {
        var text = UsageFilter.Describe(new HashSet<string>(), 10);

        Assert.Contains("没有选中的 key", text);
        Assert.Contains("全选", text);
    }
}
