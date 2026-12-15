using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FatFish.Core.Net;
using Xunit;

namespace FatFish.Core.Tests;

/// <summary>
/// 「回溯停止条件」与「累计消费总额」的测试。
/// </summary>
/// <remarks>
/// 用户定的口径是「先查消费总额，再逐步倒查，直到累加总值等于总额」。
/// 这里锁三件事：
///   ① 追平就停（含 1 分钱容差、也允许略超）；
///   ② 追不平也不能无限翻 —— 靠「连续空月」和「月份上限」兜底；
///   ③ 总额拿不到时退化成「只靠空月」，不能直接把整个流程搞挂。
/// </remarks>
public sealed class HistoryWalkTests
{
    [Fact]
    public void ShouldStop_NotYetReachedTotal_KeepsGoing()
        => Assert.False(HistoryWalk.ShouldStop(650m, 712.09m, 0, 6));

    [Fact]
    public void ShouldStop_ReachedTotal_Stops()
        => Assert.True(HistoryWalk.ShouldStop(712.09m, 712.09m, 0, 12));

    [Fact]
    public void ShouldStop_WithinTolerance_Stops()
    {
        // 容差 1 分钱：差半分也算追平（四舍五入不该让人多翻几个月）
        Assert.True(HistoryWalk.ShouldStop(712.085m, 712.09m, 0, 12));
    }

    [Fact]
    public void ShouldStop_OvershotTotal_Stops()
    {
        // 这份账号实测就是「按 amount 累加比 total_costs 多 0.21」，
        // 略超也必须算追平，否则会一路翻到 2018 年（还会撞 429）
        Assert.True(HistoryWalk.ShouldStop(712.30m, 712.09m, 0, 12));
    }

    [Fact]
    public void ShouldStop_ThreeEmptyMonths_Stops()
        => Assert.True(HistoryWalk.ShouldStop(10m, 712.09m, 3, 12));

    [Fact]
    public void ShouldStop_ReachesMonthCap_Stops()
        => Assert.True(HistoryWalk.ShouldStop(1m, 9999m, 0, HistoryWalk.MaxMonths));

    [Fact]
    public void ShouldStop_NoTotalInfo_NeverStopsOnAmountAlone()
        => Assert.False(HistoryWalk.ShouldStop(99999m, null, 0, 5));

    [Fact]
    public void Describe_CoveredEverything_SaysSo()
    {
        var text = HistoryWalk.Describe(712.09m, 712.09m, 12);

        Assert.Contains("覆盖全部历史", text);
        Assert.Contains("712.09", text);
    }

    [Fact]
    public void Describe_MoreThanTotal_BlamesFunctionCallOrDefault()
    {
        var text = HistoryWalk.Describe(712.30m, 712.09m, 12);

        Assert.Contains("+0.21", text);
        Assert.Contains("多出来", text);
    }

    [Fact]
    public void Describe_LessThanTotal_SuggestsRefresh()
    {
        var text = HistoryWalk.Describe(700m, 712.09m, 12);

        Assert.Contains("-12.09", text);
        Assert.Contains("少了", text);
    }

    // ---------------------------------------------------------------- total_costs

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly string _json;

        public FakeHandler(string json) => _json = json;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_json, Encoding.UTF8, "application/json"),
            });
    }

    private static PlatformUsageService Service(string json)
        => new("sk-test-token-000000000000000000", new FakeHandler(json));

    [Fact]
    public async Task GetTotalCostAsync_ReadsCnyAmount()
    {
        using var svc = Service("""
            {"code":0,"msg":"","data":{"biz_code":0,"biz_msg":"","biz_data":{
              "normal_wallets":[{"currency":"CNY","balance":"84.46"}],
              "total_costs":[{"currency":"CNY","amount":"712.0885766400000000"}]}}}
            """);

        Assert.Equal(712.08857664m, await svc.GetTotalCostAsync());
    }

    [Fact]
    public async Task GetTotalCostAsync_PicksRequestedCurrency()
    {
        using var svc = Service("""
            {"code":0,"msg":"","data":{"biz_data":{
              "total_costs":[{"currency":"CNY","amount":"712.09"},{"currency":"USD","amount":"99.50"}]}}}
            """);

        Assert.Equal(99.50m, await svc.GetTotalCostAsync("USD"));
    }

    [Fact]
    public async Task GetTotalCostAsync_MissingCurrency_Throws()
    {
        using var svc = Service("""
            {"code":0,"msg":"","data":{"biz_data":{"total_costs":[{"currency":"USD","amount":"1"}]}}}
            """);

        await Assert.ThrowsAsync<PlatformUsageException>(() => svc.GetTotalCostAsync("CNY"));
    }

    [Fact]
    public async Task GetTotalCostAsync_PlatformChangedShape_ThrowsWithClearMessage()
    {
        using var svc = Service("""{"code":0,"msg":"","data":{"biz_data":{}}}""");

        var ex = await Assert.ThrowsAsync<PlatformUsageException>(() => svc.GetTotalCostAsync());

        Assert.Contains("total_costs", ex.Message);
    }
}
