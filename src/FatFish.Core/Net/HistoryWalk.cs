namespace FatFish.Core.Net;

/// <summary>
/// 「回溯到哪个月为止」的判定 —— 纯函数，好测，也能被界面/命令行共用。
/// </summary>
/// <remarks>
/// ★ 为什么不用「连续 3 个空月」当唯一条件（那是第一版）：
///   空月只是**间接证据**。更好的锚是平台自己给的**累计消费总额**（<c>users/get_user_summary</c>
///   的 <c>total_costs</c>）：从当月往回走，把每个月的花费累加，**追平总额**就说明已经覆盖到
///   账号第一笔消费 —— 这既是停止条件，也顺手完成了一次对账。
///
/// ★ 但只靠「相等」会翻车（2026-11-27 实测）：
///   同一时刻平台总额 ¥712.0886、按 amount 导出累加 ¥712.2992，差 0.21 元。
///   差额可能来自 `function_call` 计费口径，也可能只是两份快照相差几分钟（当月还在长）。
///   这种系统性小差额会让「等相等」永远不成立 —— 于是要一路翻到 2018 年，白打几十个请求（还会撞 429）。
///
/// ★ 所以停止条件是**三条任一满足**：
///   ① 累计已经追平总额（含容差、也允许略超）；
///   ② 连续空月达到上限（够证明「早于账号起点」了）；
///   ③ 走满 <see cref="MaxMonths"/> 个月（兜底，防跑飞）。
///   三者的优先级不重要 —— 任意一条成立就不该再往前翻。
/// </remarks>
public static class HistoryWalk
{
    /// <summary>累计与总额差在这个范围内就算「追平」。1 分钱：不掩盖真正的漏账，也能吸收四舍五入。</summary>
    public const decimal Tolerance = 0.01m;

    /// <summary>最多往前翻多少个月（5 年）。纯兜底，正常账号远达不到。</summary>
    public const int MaxMonths = 60;

    /// <summary>连续多少个空月就认为早于账号起点。</summary>
    public const int MaxEmptyMonths = 3;

    /// <summary>
    /// 还该不该继续往前翻一个月？
    /// </summary>
    /// <param name="accumulated">已经累计到的花费（amount 口径）。</param>
    /// <param name="totalCost">平台给的累计消费；拿不到时传 null（退化成只靠空月判定）。</param>
    /// <param name="consecutiveEmptyMonths">末尾连续空月数。</param>
    /// <param name="monthsVisited">已经查过多少个月。</param>
    public static bool ShouldStop(
        decimal accumulated,
        decimal? totalCost,
        int consecutiveEmptyMonths,
        int monthsVisited)
    {
        if (monthsVisited >= MaxMonths)
            return true;

        if (consecutiveEmptyMonths >= MaxEmptyMonths)
            return true;

        if (totalCost is { } total && accumulated >= total - Tolerance)
            return true;

        return false;
    }

    /// <summary>给界面用的一句话对账结论。</summary>
    public static string Describe(decimal accumulated, decimal? totalCost, int monthsVisited)
    {
        if (totalCost is not { } total)
            return $"累计 ¥{accumulated:F2}（平台总额拿不到，按空月判定停在第 {monthsVisited} 个月）";

        var diff = accumulated - total;

        return Math.Abs(diff) <= Tolerance
            ? $"累计 ¥{accumulated:F2} = 平台总额，已覆盖全部历史（{monthsVisited} 个月）"
            : $"累计 ¥{accumulated:F2}，平台总额 ¥{total:F2}，差 {diff:+0.00;-0.00} 元"
              + (diff > 0
                  ? "（我这边多出来：多为 function_call 计费口径或快照时间差）"
                  : "（我这边少了：可能有月份没抓到，可点「刷新」重试）");
    }
}
