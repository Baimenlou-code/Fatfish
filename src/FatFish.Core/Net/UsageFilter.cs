namespace FatFish.Core.Net;

/// <summary>
/// 「只看其中几个 key」的选中状态 —— 纯函数，界面与单测共用。
/// </summary>
/// <remarks>
/// ★ 为什么用 <c>null</c> 表示「全选」而不是「空集表示全选」：
///   用户把勾全取消是个**真实且合法**的状态（他就是想清空看个空白图），
///   如果空集等于全选，那这个操作永远做不到，而且「取消最后一个勾」会突然变回全部，
///   看起来像 bug。所以：<c>null</c> = 没筛过（全选），空集 = 一个都不看。
///
/// ★ 为什么每次数据重载都要 <see cref="Narrow"/> 一次：
///   切范围 / 刷新之后 key 集合会变（某个月某个 key 没花钱就不在数据里）。
///   不收敛的话，旧选择里已经消失的 key 会让「已筛选 3/10」这种文案说谎，
///   更糟的是交集为空时屏幕上什么都没有、还标着「已筛选」。
/// </remarks>
public static class UsageFilter
{
    /// <summary>
    /// key 的展示顺序：按总花费降序（同额按名字，保证稳定）。
    /// </summary>
    /// <remarks>
    /// ★ 这个顺序**始终基于全量数据**，不受当前筛选影响。
    ///   否则取消勾选一个 key 会让其余 key 的颜色整体换位 —— 同一个调用方一会儿蓝一会儿绿，
    ///   看图的人会以为「换了个东西」。
    /// </remarks>
    public static List<string> OrderByCost(IEnumerable<PlatformUsageRow> rows)
        => rows.GroupBy(r => r.KeyName)
               .OrderByDescending(g => g.Sum(r => r.Cost))
               .ThenBy(g => g.Key, StringComparer.Ordinal)
               .Select(g => g.Key)
               .ToList();

    /// <summary>这个 key 现在该不该显示。</summary>
    public static bool IsShown(IReadOnlySet<string>? chosen, string key)
        => chosen is null || chosen.Contains(key);

    /// <summary>按当前选择过滤行。</summary>
    public static List<PlatformUsageRow> Apply(
        IEnumerable<PlatformUsageRow> rows, IReadOnlySet<string>? chosen)
        => chosen is null ? rows.ToList() : rows.Where(r => chosen.Contains(r.KeyName)).ToList();

    /// <summary>
    /// 用户点了一下某个 key（汇总胶囊就是选择器），返回新的选择。
    /// </summary>
    /// <remarks>
    /// ★ 语义按「人的第一动作」定，不按「勾选框」定：
    ///   - 还没筛过（<c>null</c>）时点一下就**只看它** —— 想看「审核到底花了多少」时，
    ///     点一下 verifier 就该只剩 verifier，而不是「把 verifier 去掉、留下另外九个」。
    ///   - 已经在筛的状态下再点别的 key = **加进来**（多选），再点已选中的 = 去掉。
    ///   - 加回到全部 = 归一成 <c>null</c>（= 不筛选），免得状态栏一直挂着「已筛选」。
    /// ★ 去掉最后一个之后是**空集**而不是 null：那正是「一个都不看」，图上会给提示。
    /// </remarks>
    public static HashSet<string>? Click(
        IReadOnlySet<string>? chosen, IEnumerable<string> available, string key)
    {
        var all = available.ToList();

        // 名单里没有它（数据刚换过、还没收敛）：什么都不做
        if (!all.Contains(key))
            return chosen is null ? null : new HashSet<string>(chosen);

        if (chosen is null)
            return new HashSet<string> { key };

        var set = new HashSet<string>(chosen);

        if (!set.Remove(key))
            set.Add(key);

        return set.Count == all.Count && all.All(set.Contains) ? null : set;
    }

    /// <summary>
    /// 数据重载之后，把上一次的选择收敛到新的 key 集合上。
    /// </summary>
    /// <returns>
    /// 交集；交集为空、或交集又等于全部，都回退成 <c>null</c>（= 不筛选）。
    /// </returns>
    public static HashSet<string>? Narrow(IEnumerable<string> available, IReadOnlySet<string>? previous)
    {
        if (previous is null)
            return null;

        var all = available.ToList();
        var keep = all.Where(previous.Contains).ToHashSet();

        if (keep.Count == 0 || keep.Count == all.Count)
            return null;

        return keep;
    }

    /// <summary>给状态栏用的一句话；没筛选时返回空串（不占地方）。</summary>
    public static string Describe(IReadOnlySet<string>? chosen, int totalKeys)
    {
        if (chosen is null)
            return string.Empty;

        return chosen.Count == 0
            ? "没有选中的 key（点「全选」恢复）"
            : $"已筛选 {chosen.Count}/{totalKeys} 个 key";
    }
}
