using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using FatFish.Core.Net;
using IOPath = System.IO.Path;

namespace FatFish.App;

/// <summary>
/// 「用量账单」窗口：拉官方导出账单，画成柱状图 + 明细表。
/// </summary>
/// <remarks>
/// ★ 数据从哪来：<see cref="PlatformUsageService"/> 走 <c>usage/export</c> 拿官方 ZIP。
///   不是估算、不是本地台账 —— 是和平台账单逐分对得上的那份 CSV。
///
/// ★ 为什么按「天 × key」而不是只按天：
///   这个功能存在的第一个问题就是「审核怎么突然不花钱了」。
///   只按天看只知道那天便宜了，按 key 拆开才看得出「是审查员便宜了，还是主循环贵了」。
///
/// ★ 为什么能只挑几个 key 看（**点汇总胶囊**）：
///   十个 key 堆在一张图上，最贵的那条会把其余全压扁；表和图还都会横向溢出。
///   筛选是同一份数据的另一个投影 —— 汇总、柱状图、指标行、明细表一起跟着筛，
///   不然「图上只剩两条柱，表里还有十列」会让人以为数据对不上。
///   ★ 刻意**不**再单开一行勾选框：胶囊本来就带颜色和名字，再放一排勾选框等于把同一份名单写两遍。
///
/// ★ 为什么图是自己画的：
///   整个程序零第三方依赖，为一张柱状图引图表库不划算；Canvas + Rectangle 还能直接吃主题画刷。
/// </remarks>
public partial class UsageWindow : Window
{
    /// <summary>堆叠柱的配色（按 key 花费降序分配；超过就循环）。CE 风：不刺眼、彼此区分度高。</summary>
    private static readonly Color[] Palette =
    [
        Color.FromRgb(0x2F, 0x7B, 0xBF), // 蓝
        Color.FromRgb(0x7C, 0x8A, 0x3F), // 橄榄绿
        Color.FromRgb(0xE0, 0xA4, 0x22), // 琥珀
        Color.FromRgb(0x7B, 0x5E, 0xA7), // 紫
        Color.FromRgb(0x3E, 0x8E, 0x41), // 绿
        Color.FromRgb(0xC0, 0x39, 0x2B), // 红
        Color.FromRgb(0x4F, 0x9E, 0xA8), // 青
        Color.FromRgb(0x9E, 0x6B, 0x4A), // 棕
        Color.FromRgb(0x6D, 0x6D, 0x6D), // 灰
        Color.FromRgb(0xB5, 0x73, 0x00), // 暗金
    ];

    private readonly string _root;
    private readonly Dictionary<(int Year, int Month), IReadOnlyList<PlatformUsageRow>> _cache = [];
    private readonly List<PlatformUsageRow> _rows = [];

    /// <summary>
    /// 用户选中要看哪几个 key；<c>null</c> = 全选（没筛选）。
    /// 空集是合法状态（把胶囊一个个点掉），此时图与表都是空的。
    /// </summary>
    private HashSet<string>? _chosen;

    /// <summary>
    /// 数据侧的附注（「数据截至 …」「累计 = 平台总额」「（离线）」）。
    /// </summary>
    /// <remarks>
    /// ★ 单独存起来是因为状态栏有两个来源：取数（ReloadAsync）和筛选（点胶囊）。
    ///   筛选只改「看哪几个 key」，不能让那句数据截至时间凭空消失；
    ///   而它又没法从 <c>_rows</c> 反推 —— 离线标记与对账结论只在取数当时算得出来。
    /// </remarks>
    private string _dataNote = string.Empty;

    private string? _token;
    private bool _busy;
    private bool _loaded;

    public UsageWindow(string root)
    {
        InitializeComponent();

        _root = root;

        RangeBox.Items.Add("近 1 个月");
        RangeBox.Items.Add("近 3 个月");
        RangeBox.Items.Add("近 6 个月");
        RangeBox.Items.Add("近 12 个月");

        // 索引 4 是特殊项：月份不是预先生成的，而是从当前月往回走，连续 3 个空月才停。
        // 平台不设历史下限（实测 2018-01 也返回 200 的空表），所以「最早可查日期」= 你账号的第一笔消费。
        RangeBox.Items.Add("全部历史（自动探测起点）");

        RangeBox.SelectedIndex = 2;
    }

    // ---------------------------------------------------------------- 主题画刷

    private Brush Fg => Res("FgPrimary", Brushes.Black);

    private Brush Muted => Res("FgMuted", Brushes.DimGray);

    private Brush Line => Res("Line", Brushes.LightGray);

    private Brush Panel => Res("BgPanel", Brushes.WhiteSmoke);

    private Brush Surface => Res("SurfaceWhite", Brushes.White);

    private Brush Accent => Res("Accent", Brushes.SteelBlue);

    private Brush Res(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    private static Brush KeyBrush(int index) => new SolidColorBrush(Palette[index % Palette.Length]);

    // ---------------------------------------------------------------- 生命周期

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;

        RefreshTokenState();

        if (_token is not null)
        {
            FirstLoad = ReloadAsync();
            await FirstLoad.ConfigureAwait(true);
            return;
        }

        SetStatus("还没有登录态：点「从浏览器读取」，或把 userToken 粘进上面的框再点保存。");

        // 首次打开就顺手试一次浏览器 —— 大多数情况下用户根本不用手粘
        FirstLoad = TryBrowserAsync();
        await FirstLoad.ConfigureAwait(true);
    }

    // ---------------------------------------------------------------- 冒烟钩子

    /// <summary>首屏取数任务：冒烟脚本要等它，才拍得到「有柱子」的图。</summary>
    internal Task? FirstLoad { get; private set; }

    /// <summary>冒烟报告用：聚合到多少行（0 说明没取到数，图会是空的）。</summary>
    internal int RowCountForSmoke => _rows.Count;

    /// <summary>冒烟报告用：状态栏最后一行文字。</summary>
    internal string StatusForSmoke => StatusText.Text;

    /// <summary>冒烟报告用：当前 key 名单（稳定顺序）。</summary>
    internal string[] KeyNamesForSmoke => [.. KeyOrder()];

    /// <summary>
    /// 冒烟用：把界面摆到指定状态再重画一次（只被 <c>RunUsageSmoke</c> 调用）。
    /// </summary>
    /// <param name="omitEmpty">是否省略无用量日期（对应工具栏那个勾选框）。</param>
    /// <param name="keepFraction">视口保留多少比例的天数（1.0 = 全量，0.35 = 放大到约三分之一）。</param>
    /// <returns>摆好状态后日期轴上的天数。</returns>
    internal int SmokeConfigure(bool omitEmpty, double keepFraction)
    {
        OmitEmptyBox.IsChecked = omitEmpty;

        var total = Days().Count;

        _viewTotalSeen = total;
        _viewStart = 0;
        _viewLength = Math.Clamp((int)Math.Round(total * keepFraction), Math.Min(3, Math.Max(1, total)), Math.Max(1, total));

        RenderAll();
        return total;
    }

    /// <summary>
    /// 冒烟用：只显示指定的几个 key（走的是和点胶囊同一条路径）。
    /// </summary>
    /// <remarks>
    /// ★ 必须走 <see cref="ApplyChosen"/> 而不是直接赋 <c>_chosen</c> 再 RenderAll：
    ///   前者会刷新状态栏，后者漏掉（第一版就漏了，冒烟截图里状态栏还写着
    ///   「10 个 key / 合计 ¥673.78」，与图上的两条柱自相矛盾）。
    /// </remarks>
    /// <returns>筛选之后实际显示的 key 数。</returns>
    internal int SmokeSelectKeys(IEnumerable<string> keys)
    {
        var all = KeyOrder();
        var picked = keys.Where(all.Contains).ToList();

        // 一个都没匹配上、或者匹配到了全部，都等于「不筛选」
        ApplyChosen(picked.Count == 0 || picked.Count == all.Count ? null : [.. picked]);

        return ShownKeys().Count;
    }

    /// <summary>
    /// 冒烟用：等价于把胶囊一个个点掉（空集是合法状态，图/表/状态栏都有各自的分支要验）。
    /// </summary>
    internal void SmokeSelectNone() => ApplyChosen(new HashSet<string>());

    /// <summary>冒烟报告用：数据里最后一天（拿它取一条真实的悬停提示）。</summary>
    internal DateOnly? LastDayForSmoke => _rows.Count == 0 ? null : _rows.Max(r => r.Date);

    /// <summary>
    /// 冒烟报告用：最近一个「峰价和谷价都有」的日子。
    /// </summary>
    /// <remarks>
    /// ★ 为什么要单独找一天：最后一天往往整日都在谷时段（深夜跑测试），
    ///   那样只能验到「全部谷价」这一种文案，两档并存的写法反而没被验过。
    /// </remarks>
    internal DateOnly? LastMixedTierDayForSmoke
    {
        get
        {
            DateOnly? found = null;

            foreach (var r in _rows)
            {
                if (r.PeakCost > 0 && r.OffPeakCost > 0 && (found is null || r.Date > found.Value))
                    found = r.Date;
            }

            return found;
        }
    }

    /// <summary>
    /// 冒烟报告用：某一天的悬停提示原文。
    /// </summary>
    /// <remarks>
    /// ★ 峰/谷拆分是**纯字符串**行为，截图里也看不见（tooltip 不悬停不出来），
    ///   所以只能把生成的文字直接打进报告 —— 这样每次冒烟都能看到「峰 ¥x / 谷 ¥y」到底有没有。
    /// </remarks>
    internal string? TooltipForSmoke(DateOnly day)
    {
        var rows = ShownRows().Where(r => r.Date == day).ToList();
        return rows.Count == 0 ? null : BuildDayTooltip(day, rows);
    }

    private void OnRangeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded || _busy)
            return;

        _ = ReloadAsync();
    }

    private async void OnRefresh(object sender, RoutedEventArgs e)
    {
        // 刷新 = 丢掉缓存、并且**无视归档**真拉一遍。
        // 只清 _cache 是不够的：归档命中时连网络都不会走，那样「刷新」等于没刷新。
        _cache.Clear();
        await ReloadAsync(force: true).ConfigureAwait(true);
    }

    private async void OnSaveToken(object sender, RoutedEventArgs e)
    {
        var raw = TokenBox.Password;

        if (!PlatformUsageService.LooksLikeToken(raw))
        {
            SetStatus("这串不像 token（太短、带空格，或者其实是 API key / 网址）。");
            return;
        }

        var token = raw.Trim().Trim('"', '\'');

        using (var svc = new PlatformUsageService(token))
        {
            bool ok;

            try
            {
                ok = await svc.ValidateAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                SetStatus("验证失败：" + ex.Message);
                return;
            }

            if (!ok)
            {
                SetStatus("这个 token 验证不通过（多半已过期）：重新登录 platform.deepseek.com 再取一次。");
                return;
            }
        }

        PersistToken(token);
        _token = token;
        TokenBox.Password = string.Empty;
        RefreshTokenState();

        _cache.Clear();
        await ReloadAsync().ConfigureAwait(true);
    }

    private async void OnUseBrowser(object sender, RoutedEventArgs e)
    {
        await TryBrowserAsync().ConfigureAwait(true);
    }

    private async Task TryBrowserAsync()
    {
        var candidates = PlatformTokenSource.Candidates(out var detail);

        SetStatus(detail);

        if (candidates.Count == 0)
            return;

        foreach (var candidate in candidates)
        {
            try
            {
                using var svc = new PlatformUsageService(candidate);

                if (!await svc.ValidateAsync().ConfigureAwait(true))
                    continue;

                PersistToken(candidate);
                _token = candidate;
                RefreshTokenState();

                _cache.Clear();
                await ReloadAsync().ConfigureAwait(true);
                return;
            }
            catch (PlatformUsageException)
            {
                // 单条候选失败不打断：继续试下一条
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                SetStatus("验证时网络出错：" + ex.Message);
                return;
            }
        }

        SetStatus("浏览器里的登录态都验证不过（可能已过期）：重新登录 platform.deepseek.com 后再点一次。");
    }

    private void PersistToken(string token)
    {
        try
        {
            var path = PlatformUsageService.TokenFilePath(_root);

            if (File.Exists(path))
            {
                var backupDir = IOPath.Combine(_root, "_backup");
                Directory.CreateDirectory(backupDir);

                var bak = IOPath.Combine(backupDir,
                    "ds_token.txt." + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".bak");

                File.Copy(path, bak, overwrite: true);
            }

            PlatformUsageService.SaveToken(_root, token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus("token 保存失败（本次仍可用）：" + ex.Message);
        }
    }

    private void RefreshTokenState()
    {
        _token = PlatformUsageService.ResolveToken(_root);

        if (_token is null)
        {
            TokenState.Text = "未配置";
            TokenState.Foreground = Res("Warn", Brushes.DarkOrange);
            TokenBox.Visibility = Visibility.Visible;
            SaveTokenButton.Visibility = Visibility.Visible;
            return;
        }

        // 刻意不显示 token 片段：这窗口可能被截图，长度足够说明「配上了」。
        TokenState.Text = "已就绪（" + _token.Length + " 字符）";
        TokenState.Foreground = Res("IconGreen", Brushes.Green);
        TokenBox.Visibility = Visibility.Collapsed;
        SaveTokenButton.Visibility = Visibility.Collapsed;
    }

    // ---------------------------------------------------------------- 取数

    /// <param name="force">true = 无视归档与缓存，所有月份都真拉一遍（「刷新」按钮）。</param>
    private async Task ReloadAsync(bool force = false)
    {
        if (_busy || _token is null)
            return;

        _busy = true;
        RefreshButton.IsEnabled = false;

        var marks = new List<string>();
        var offline = false;
        DateTimeOffset? newest = null;

        try
        {
            _rows.Clear();

            var archive = new PlatformUsageArchive(_root);

            // ★「全部历史」的月份列表不是预先生成的，而是**边走边定**：
            //   先问平台「累计消费总额」（total_costs），再从当月往回累加，追平就停 ——
            //   这既是停止条件，也顺手完成了一次对账（累计 vs 总额）。
            //   ★ 但只靠「相等」会翻车：实测同一时刻两边差 0.21 元（function_call 口径 / 快照时间差），
            //     死等相等就会一路翻到 2018 年、白打几十个请求，还会撞 429。
            //     所以停止条件是三条任一：追平总额 / 连续 3 个空月 / 走满 60 个月（判定见 HistoryWalk）。
            var allHistory = RangeBox.SelectedIndex == 4;
            List<(int Year, int Month)> months = allHistory ? [] : SelectedMonths();

            var done = 0;
            var empties = 0;
            var accumulated = 0m;
            decimal? totalCost = null;
            var cursor = new DateTime(DateTime.Now.Year, DateTime.Now.Month, 1);

            if (allHistory)
            {
                StatusInline.Text = "正在取平台累计消费总额…";

                try
                {
                    using var probe = new PlatformUsageService(_token!);
                    totalCost = await probe.GetTotalCostAsync().ConfigureAwait(true);
                }
                catch (Exception ex) when (ex is PlatformUsageException or HttpRequestException or TaskCanceledException)
                {
                    // 拿不到总额不算失败：退化成「只靠空月」判定，照样能回溯
                    totalCost = null;
                }
            }

            while (true)
            {
                int year;
                int month;

                if (allHistory)
                {
                    year = cursor.Year;
                    month = cursor.Month;
                }
                else
                {
                    if (done >= months.Count)
                        break;

                    (year, month) = months[done];
                }

                done++;

                StatusInline.Text = allHistory
                    ? $"正在回溯 {year}-{month:00}（已累加 ¥{accumulated:F2}"
                      + (totalCost is { } t ? $" / 总额 ¥{t:F2}" : string.Empty)
                      + "）…"
                    : $"正在取 {year}-{month:00}（{done}/{months.Count}）…";

                var got = await ResolveMonthAsync(year, month, force, archive).ConfigureAwait(true);

                _rows.AddRange(got.Rows);

                if (got.Mark is not null)
                    marks.Add(got.Mark);

                if (got.FetchedAt is { } fetchedAt && (newest is null || fetchedAt > newest))
                    newest = fetchedAt;

                offline |= got.Offline;

                if (!allHistory)
                    continue;

                accumulated += got.Rows.Sum(r => r.Cost);
                empties = got.Rows.Count == 0 ? empties + 1 : 0;

                if (HistoryWalk.ShouldStop(accumulated, totalCost, empties, done))
                    break;

                cursor = cursor.AddMonths(-1);
            }

            // 数据换了：把上次的筛选收敛到新的 key 上。
            // 交集为空、或交集又等于全部，都回退成「不筛选」（规则见 UsageFilter.Narrow）——
            // 否则切了范围之后屏幕上可能什么都没有，却还挂着「已筛选」。
            _chosen = UsageFilter.Narrow(_rows.Select(r => r.KeyName).Distinct(), _chosen);

            RenderAll();

            // 措辞刻意写「有消费 N 天」而不是「共 N 天」：
            // 取消「省略无用量日期」后日期轴会铺开成 180 天，状态栏若还说「共 67 天」会自相矛盾。
            // 数字部分交给 UpdateStatusLine 统算（它要把筛选也算进去）。
            _dataNote = newest is null
                ? string.Empty
                : $"；数据截至 {newest.Value.ToLocalTime():MM-dd HH:mm}" + (offline ? "（离线）" : string.Empty);

            // 「全部历史」时把对账结论一并写出来：累计 vs 平台总额。
            // 这是这套回溯唯一的自证 —— 数字对上了才敢说「覆盖了全部历史」。
            if (allHistory)
                _dataNote += "；" + HistoryWalk.Describe(accumulated, totalCost, done);

            UpdateStatusLine();

            // 完整印戳（每个月各自的抓取时间）挂在 ToolTip 里：状态栏一行放不下，
            // 但「哪个月是哪次抓的」正是漏账排查时要看的东西。
            StatusText.ToolTip = marks.Count == 0 ? null : string.Join(Environment.NewLine, marks);
        }
        catch (PlatformUsageException ex)
        {
            SetStatus("取数失败：" + ex.Message);

            if (ex.Code is 40002 or 40003)
            {
                _token = null;
                RefreshTokenState();

                // 用户的要求：失败即刻弹小窗说明，让他自己去登录，回来我重扫。
                await PromptLoginAsync().ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            SetStatus("取数失败：" + ex.Message);
        }
        finally
        {
            _busy = false;
            RefreshButton.IsEnabled = true;
            StatusInline.Text = string.Empty;
        }
    }

    /// <summary>一个月的取数结果：行 + 印戳文字 + 抓取时刻 + 是否来自离线归档。</summary>
    private readonly record struct MonthResult(
        IReadOnlyList<PlatformUsageRow> Rows,
        string? Mark,
        DateTimeOffset? FetchedAt,
        bool Offline);

    /// <summary>
    /// 取一个月的数据：内存缓存 → 归档 → 联网；联网失败但有归档则退离线。
    /// </summary>
    /// <remarks>
    /// ★ 抽出来是为了让「固定范围」与「全部历史」共用同一条取数路径。
    ///   两套各写一遍，早晚会出现「一条路走归档、另一条不走」这种只在某个入口复现的账差。
    /// ★ 顺序刻意是「缓存 → 归档 → 网络」：先本地后网络，断网也能开窗看。
    /// </remarks>
    private async Task<MonthResult> ResolveMonthAsync(
        int year, int month, bool force, PlatformUsageArchive archive)
    {
        if (!force && _cache.TryGetValue((year, month), out var cached))
            return new MonthResult(cached, null, null, false);

        var stamp = archive.GetStamp(year, month);
        var refresh = force
                      || PlatformUsageArchive.NeedsRefresh(year, month, DateTimeOffset.Now, stamp?.FetchedAt);

        if (!refresh && archive.TryRead(year, month, out var archived, out var archivedStamp))
        {
            _cache[(year, month)] = archived;

            return new MonthResult(
                archived,
                archivedStamp is null ? $"{year}-{month:00} 归档" : archivedStamp.Describe(),
                archivedStamp?.FetchedAt,
                false);
        }

        try
        {
            using var svc = new PlatformUsageService(_token!);
            var fresh = await svc.FetchMonthAsync(year, month).ConfigureAwait(true);

            _cache[(year, month)] = fresh.Rows;
            TryArchive(archive, fresh);

            return new MonthResult(
                fresh.Rows,
                $"{year}-{month:00} · 抓取于 {fresh.FetchedAt.ToLocalTime():MM-dd HH:mm}",
                fresh.FetchedAt,
                false);
        }
        catch (Exception ex) when (ex is PlatformUsageException or HttpRequestException or TaskCanceledException)
        {
            // 拉不到：**有归档就退离线**，没归档才让整个流程失败。
            if (!archive.TryRead(year, month, out var offlineRows, out var offlineStamp))
                throw;

            _cache[(year, month)] = offlineRows;

            return new MonthResult(
                offlineRows,
                (offlineStamp is null ? $"{year}-{month:00}" : offlineStamp.Describe()) + "（离线）",
                offlineStamp?.FetchedAt,
                true);
        }
    }

    /// <summary>归档失败不该影响看图 —— 最多下次再拉一遍（磁盘满 / 只读目录都走过这条路）。</summary>
    private static void TryArchive(PlatformUsageArchive archive, MonthlyUsage usage)
    {
        try
        {
            archive.Write(usage);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 静默：归档是增强，不是取数的前提
        }
    }

    /// <summary>
    /// 登录态失效时弹小窗：说清「取不到」，让用户自己去浏览器登录，回来点一下我重扫 token。
    /// </summary>
    private async Task PromptLoginAsync()
    {
        var dialog = new LoginRequiredWindow { Owner = this };

        if (dialog.ShowDialog() != true)
        {
            SetStatus("已取消：没有取到新的登录态。登录后可以再点「刷新」。");
            return;
        }

        // 用户已确认登录 → 重扫浏览器里的 userToken → 验证 → 自动重试取数（TryBrowserAsync 内部会做）
        await TryBrowserAsync().ConfigureAwait(true);
    }


    /// <summary>下拉框 → 要抓哪几个月（升序，图表自然从左到右）。</summary>
    private List<(int Year, int Month)> SelectedMonths()
    {
        var count = RangeBox.SelectedIndex switch
        {
            0 => 1,
            1 => 3,
            3 => 12,
            _ => 6,
        };

        var list = new List<(int, int)>(count);
        var cursor = new DateTime(DateTime.Now.Year, DateTime.Now.Month, 1);

        for (var i = 0; i < count; i++)
        {
            list.Add((cursor.Year, cursor.Month));
            cursor = cursor.AddMonths(-1);
        }

        list.Reverse();
        return list;
    }

    // ---------------------------------------------------------------- 渲染

    private void RenderAll()
    {
        RenderSummary();

        // 不再单独画一行图例：上面的汇总胶囊已经带色点了，两套图例并排只会显得拥挤
        // （第一版就是两套，冒烟截图里视觉模型直接指出「信息重复」）。
        RenderChart();
        RenderTable();
    }

    /// <summary>
    /// key 的展示顺序：按总花费降序（最贵的在最左边，颜色也按这个顺序发）。
    /// </summary>
    /// <remarks>
    /// ★ 始终基于**全量** <c>_rows</c>，不受筛选影响 —— 否则取消一个 key 会让其余 key 的颜色整体换位。
    /// ★ 实现挪到 <see cref="UsageFilter.OrderByCost"/>：顺序规则只有一份，界面与单测不会走偏。
    /// </remarks>
    private List<string> KeyOrder() => UsageFilter.OrderByCost(_rows);

    /// <summary>当前要显示的 key（保持 <see cref="KeyOrder"/> 的顺序）。</summary>
    private List<string> ShownKeys()
        => KeyOrder().Where(k => UsageFilter.IsShown(_chosen, k)).ToList();

    /// <summary>
    /// 当前要显示的行（按 <c>_chosen</c> 过滤）。
    /// </summary>
    /// <remarks>
    /// ★ 每个渲染方法开头取一次到局部变量，不要在按列/按天循环里反复调 ——
    ///   那会每根柱子都重新分配一个 List。
    /// </remarks>
    private List<PlatformUsageRow> ShownRows() => UsageFilter.Apply(_rows, _chosen);

    /// <summary>
    /// 图表与表格共用的「日期轴」。
    /// </summary>
    /// <remarks>
    /// ★ 两种口径，由工具栏那个勾选框决定：
    ///   勾上（默认）= 只列有消费的日期，空档被折叠，柱子挨在一起 —— 看「哪天贵」最省地方；
    ///   取消 = 按自然日历铺开，中间没消费的日子留空位 —— 看「哪几天根本没跑」才看得出来。
    /// ★ 账单接口本身只返回**有消费的日桶**，所以「不省略」的那些零消费日
    ///   是这里补出来的（补出来之后，柱子自然变窄、图上出现断档）。
    /// ★ 口径跟着筛选走：只看 verifier 时，「有消费的日子」就该按 verifier 算 ——
    ///   否则选了单个 key 却看到一堆不属于它的空档。
    /// </remarks>
    private List<DateOnly> Days()
    {
        var used = ShownRows().Select(r => r.Date).Distinct().OrderBy(d => d).ToList();

        if (used.Count < 2 || OmitEmptyBox.IsChecked == true)
            return used;

        var list = new List<DateOnly>(used[^1].DayNumber - used[0].DayNumber + 1);

        for (var varDay = used[0]; varDay <= used[^1]; varDay = varDay.AddDays(1))
            list.Add(varDay);

        return list;
    }

    /// <summary>
    /// 汇总条：合计胶囊 + 每个 key 的胶囊（**胶囊本身就是选择器**）+ 筛选时才出现的「全选」。
    /// </summary>
    private void RenderSummary()
    {
        SummaryPanel.Children.Clear();

        var shown = ShownRows();
        var allCost = _rows.Sum(r => r.Cost);
        var shownCost = shown.Sum(r => r.Cost);

        // 筛选时把「所选 / 全部」并列：只看一个 key 时，光给一个总数会让人忘了自己在看子集。
        var totalText = _chosen is null
            ? "合计 ¥" + allCost.ToString("F2", CultureInfo.InvariantCulture)
            : "所选 ¥" + shownCost.ToString("F2", CultureInfo.InvariantCulture)
              + " / 全部 ¥" + allCost.ToString("F2", CultureInfo.InvariantCulture);

        SummaryPanel.Children.Add(Chip(totalText, accent: true));

        var keys = KeyOrder();

        for (var i = 0; i < keys.Count; i++)
        {
            var key = keys[i];
            var cost = _rows.Where(r => r.KeyName == key).Sum(r => r.Cost);

            SummaryPanel.Children.Add(KeyChip(key, cost, i, UsageFilter.IsShown(_chosen, key)));
        }

        // 只有筛过之后才需要「全选」：没筛选时它没有意义，常驻只会多一个没人按的按钮
        if (_chosen is not null)
            SummaryPanel.Children.Add(FilterButton("全选", OnSelectAllKeys));

        RenderMetric();
    }

    /// <summary>
    /// 一个 key 的胶囊，**它同时就是那个 key 的选择器**（省掉一整行勾选框）。
    /// </summary>
    /// <remarks>
    /// ★ 未选中的胶囊留在原地、压暗并把边框换成灰色：让「谁被排除了」仍然看得见，
    ///   而不是凭空少一块颜色、让人怀疑数据丢了。
    /// ★ 提示语分三种：没筛选时说「只看它」，已选中说「去掉」，未选中说「加进来」——
    ///   因为点一下的语义随状态而变（规则在 <see cref="UsageFilter.Click"/>）。
    /// </remarks>
    private UIElement KeyChip(string key, decimal cost, int colorIndex, bool selected)
    {
        var chip = Chip($"{key}  ¥{cost.ToString("F2", CultureInfo.InvariantCulture)}", accent: false, KeyBrush(colorIndex));

        chip.Opacity = selected ? 1.0 : 0.45;

        if (chip is Border border)
        {
            border.Tag = key;
            border.Cursor = System.Windows.Input.Cursors.Hand;
            border.BorderBrush = selected ? Line : Muted;
            border.ToolTip = _chosen is null
                ? "点一下：只看 " + key + "（再点别的 key 可以多选）"
                : selected
                    ? "点一下：从筛选里去掉 " + key
                    : "点一下：把 " + key + " 加进来";

            border.MouseLeftButtonUp += OnKeyChipClick;
        }

        return chip;
    }

    private void OnKeyChipClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not Border { Tag: string key })
            return;

        ApplyChosen(UsageFilter.Click(_chosen, KeyOrder(), key));
    }

    /// <summary>筛选行里的「全选」小按钮（统一尺寸，省得每处都写一遍 Padding/Margin）。</summary>
    private static Button FilterButton(string text, RoutedEventHandler onClick)
    {
        var button = new Button
        {
            Content = text,
            Padding = new Thickness(8, 1, 8, 1),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "恢复成「所有 key 一起看」",
        };

        button.Click += onClick;
        return button;
    }

    private void OnSelectAllKeys(object sender, RoutedEventArgs e) => ApplyChosen(null);

    /// <summary>
    /// 换一套选择并重画受影响的几块。
    /// </summary>
    /// <remarks>
    /// ★ 只重画汇总/图/表 + 状态栏，不走 <see cref="RenderAll"/>：汇总本来就要重建（胶囊状态变了），
    ///   而没有别的控件需要重建 —— 少一次全量重绘。
    /// ★ 缩放手不用管：日期总数一变，<see cref="EnsureView"/> 自己会复位成全量。
    /// </remarks>
    private void ApplyChosen(HashSet<string>? chosen)
    {
        _chosen = chosen;

        RenderSummary();
        RenderChart();
        RenderTable();
        UpdateStatusLine();
    }

    /// <summary>
    /// 按「当前筛选 + 已取到的数据」重写状态栏。
    /// </summary>
    /// <remarks>
    /// ★ 状态栏有三个来源（取数、筛选、失败提示），谁最后改谁负责写全 ——
    ///   所以这里统一从 <c>_rows</c> / <c>_chosen</c> / <c>_dataNote</c> 重新拼，
    ///   而不是在某处做字符串追加（追加写法一旦漏掉一条分支就会丢信息）。
    /// </remarks>
    private void UpdateStatusLine()
    {
        var shown = ShownRows();
        var dayCount = shown.Select(r => r.Date).Distinct().Count();
        var filter = UsageFilter.Describe(_chosen, KeyOrder().Count);

        SetStatus($"有消费 {dayCount} 天 / {ShownKeys().Count} 个 key，合计 ¥{shown.Sum(r => r.Cost):F2}"
                  + _dataNote
                  + (filter.Length == 0 ? string.Empty : "；" + filter));
    }

    /// <summary>
    /// 指标行：每个 key「每次请求的未命中输入 token」，从高到低排。
    /// </summary>
    /// <remarks>
    /// ★ 为什么值得单独一行：缓存命中的单价只有 0.02~0.04 元/M，未命中要 1~2 元/M，
    ///   于是「一次请求贵不贵」几乎完全由这个数决定。
    ///   当时「审核为什么突然不花钱了」的答案就在这里：审查员从每次约 9.4k 掉到约 1.8k。
    ///   只给花费总额看不出这一层 —— 总额还同时受「跑了多少次」影响。
    /// ★ 按 key 聚合而不是按天：要看的是「这个调用方本身变没变贵」，跨天平均才能去掉日波动。
    /// </remarks>
    private void RenderMetric()
    {
        // 跟着筛选走：只看 verifier 时，这一行就该只剩 verifier 的「每次未命中」。
        var perKey = ShownRows()
            .GroupBy(r => r.KeyName)
            .Select(g => new
            {
                Key = g.Key,
                Requests = g.Sum(r => r.Requests),
                Miss = g.Sum(r => r.CacheMissTokens),
            })
            .Where(x => x.Requests > 0)
            .OrderByDescending(x => (double)x.Miss / x.Requests)
            .ToList();

        if (perKey.Count == 0)
        {
            MetricText.Text = string.Empty;
            return;
        }

        MetricText.Text = "每次请求的未命中输入 token（越高越贵）："
            + string.Join("\u3000·\u3000", perKey.Select(x =>
                x.Key + " " + ((double)x.Miss / x.Requests).ToString("N0", CultureInfo.InvariantCulture)));
    }

    private UIElement Chip(string text, bool accent, Brush? dot = null)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };

        if (dot is not null)
        {
            content.Children.Add(new Rectangle
            {
                Width = 8,
                Height = 8,
                Fill = dot,
                RadiusX = 1,
                RadiusY = 1,
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        content.Children.Add(new TextBlock
        {
            Text = text,
            Foreground = accent ? Brushes.White : Fg,
            FontWeight = accent ? FontWeights.SemiBold : FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center,
        });

        return new Border
        {
            Background = accent ? Accent : Panel,
            BorderBrush = accent ? Accent : Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(0, 0, 6, 0),
            Child = content,
        };
    }

    private void OnChartSizeChanged(object sender, SizeChangedEventArgs e) => RenderChart();

    /// <summary>画柱状图：每天一根柱，按 key 堆叠。</summary>
    private void RenderChart()
    {
        ChartCanvas.Children.Clear();

        var width = ChartCanvas.ActualWidth;
        var height = ChartCanvas.ActualHeight;

        if (width < 120 || height < 80)
            return;

        // 「全不选」是合法状态：那不是「没数据」，得说清楚怎么恢复
        if (_chosen is { Count: 0 })
        {
            AddText("没有选中的 key（点「全选」恢复）", 16, 16, Muted, 13);
            return;
        }

        var allDays = Days();

        if (allDays.Count == 0)
        {
            AddText("没有数据", 16, 16, Muted, 13);
            return;
        }

        // ★ 缩放视口：_viewStart / _viewLength 是「日期索引」上的一个窗口。
        //   窗口只影响**图**；下面那张明细表始终给全量，两者用途不同
        //   （图看趋势、表查数），跟着一起缩会让人找不到某天到底多少。
        EnsureView(allDays.Count);
        var days = allDays.Skip(_viewStart).Take(_viewLength).ToList();

        var shown = ShownRows();

        // 颜色按**全量顺序**取，不按筛选后的下标：
        // 否则去掉一个 key 就让其余 key 整体换色（同一个调用方一会儿蓝一会儿绿）。
        var colorOf = new Dictionary<string, int>();

        var allKeys = KeyOrder();

        for (var i = 0; i < allKeys.Count; i++)
            colorOf[allKeys[i]] = i;

        var keys = ShownKeys();

        // 每天合计 → y 轴量程。
        // ★ 量程要「取整」再画：直接用最大值分四份会得到 0.00 / 8.95 / 18 / 27 / 36
        //   这种既不整也不等距的刻度（第一版就这样，冒烟截图里一眼可见）。
        var perDay = days.Select(d => shown.Where(r => r.Date == d).Sum(r => r.Cost)).ToList();

        var rawMax = perDay.Max() <= 0 ? 1m : perDay.Max();
        var magnitude = (decimal)Math.Pow(10, Math.Floor(Math.Log10((double)rawMax)));
        var scaled = rawMax / magnitude;
        var niceScaled = scaled <= 1m ? 1m : scaled <= 2m ? 2m : scaled <= 2.5m ? 2.5m : scaled <= 5m ? 5m : 10m;
        var max = niceScaled * magnitude;

        // 绘图区留白：这几个常量被缩放的鼠标换算复用，所以提到类级（ChartPad*）
        const double padLeft = ChartPadLeft;
        const double padRight = ChartPadRight;
        const double padTop = 12;
        const double padBottom = 26;

        var plotW = width - padLeft - padRight;
        var plotH = height - padTop - padBottom;

        if (plotW <= 10 || plotH <= 10)
            return;

        // 网格 + y 轴刻度
        for (var i = 0; i <= 4; i++)
        {
            var value = max * i / 4;
            var y = padTop + plotH - plotH * i / 4;

            ChartCanvas.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = padLeft,
                X2 = padLeft + plotW,
                Y1 = y,
                Y2 = y,
                Stroke = Line,
                StrokeThickness = 1,
                Opacity = i == 0 ? 1.0 : 0.7,
            });

            var label = new TextBlock
            {
                Text = value.ToString("0.##", CultureInfo.InvariantCulture),
                Foreground = Muted,
                FontSize = 10,
            };

            Canvas.SetLeft(label, 6);
            Canvas.SetTop(label, y - 8);
            ChartCanvas.Children.Add(label);
        }

        // x 轴日期标签（最多 10 个，避免糊成一团）
        var step = Math.Max(1, (int)Math.Ceiling(days.Count / 10.0));

        for (var i = 0; i < days.Count; i += step)
        {
            var x = padLeft + plotW * (i + 0.5) / days.Count - 16;

            var label = new TextBlock
            {
                Text = days[i].ToString("MM-dd", CultureInfo.InvariantCulture),
                Foreground = Muted,
                FontSize = 10,
            };

            Canvas.SetLeft(label, x);
            Canvas.SetTop(label, padTop + plotH + 6);
            ChartCanvas.Children.Add(label);
        }

        // ★ 按天分组一次，柱子与悬停明细共用。
        //   原来是每个格子都 shown.Where(...).Sum(...) 扫一遍全表（180 天 × 10 key = 1800 次），
        //   而拖拽平移时每帧都要重画 —— 分组之后就只扫一遍。
        var byDay = new Dictionary<DateOnly, List<PlatformUsageRow>>();

        foreach (var r in shown)
        {
            if (!byDay.TryGetValue(r.Date, out var list))
                byDay[r.Date] = list = [];

            list.Add(r);
        }

        // 柱：slot 内居中，宽度自适应
        var slot = plotW / days.Count;
        var barW = Math.Max(2, Math.Min(30, slot * 0.62));

        for (var i = 0; i < days.Count; i++)
        {
            var day = days[i];
            var x = padLeft + slot * i + (slot - barW) / 2;
            var dayRows = byDay.TryGetValue(day, out var got) ? got : [];
            double used = 0;

            foreach (var key in keys)
            {
                var cost = dayRows.Where(r => r.KeyName == key).Sum(r => r.Cost);

                if (cost <= 0)
                    continue;

                var h = (double)cost / (double)max * plotH;

                var bar = new Rectangle
                {
                    Width = barW,
                    Height = Math.Max(0.6, h),
                    Fill = KeyBrush(colorOf[key]),
                };

                Canvas.SetLeft(bar, x);
                Canvas.SetTop(bar, padTop + plotH - used - h);
                ChartCanvas.Children.Add(bar);

                used += h;
            }

            // 悬停热区：**整列**，从绘图区顶端一直到基线。
            // ★ 为什么不再「柱子多高、热区就多高」：柱子矮的日子几乎停不上去，
            //   而「这天花了多少」恰恰是矮柱子那天最想知道的事。
            // ★ 也正因为在最上层，段的 tooltip 已全部去掉 —— 留着就是永不触发的死代码。
            // ★ 提示给的是**当天全部 key 的明细**（含峰/谷拆分），不是「这一小段是谁」。
            var hot = new Rectangle
            {
                Width = slot,
                Height = plotH,
                Fill = Brushes.Transparent,
                ToolTip = BuildDayTooltip(day, dayRows),
            };

            ToolTipService.SetInitialShowDelay(hot, 180);
            ToolTipService.SetShowDuration(hot, 60000);

            Canvas.SetLeft(hot, padLeft + slot * i);
            Canvas.SetTop(hot, padTop);
            ChartCanvas.Children.Add(hot);
        }
    }

    /// <summary>
    /// 悬停某一天时显示的明细：当天合计、峰价/谷价拆分、每个 key 各花了多少。
    /// </summary>
    /// <remarks>
    /// ★ 为什么列出**每个 key**而不是只给合计：这张图存在的理由就是「钱是谁花的」。
    ///   只给合计的话，看到 11-23 花了 23 元仍然不知道是主循环还是审查员。
    /// ★ 分不出峰谷的行不硬摊（见 <see cref="PlatformUsageRow.UntieredCost"/>）：
    ///   1~6 月用的是只有单一单价的模型，那些天会明确写「分不出峰谷」，而不是编一个比例。
    /// </remarks>
    private string BuildDayTooltip(DateOnly day, List<PlatformUsageRow> rows)
    {
        var lines = new List<string>(rows.Count + 3);
        var money = rows.Sum(r => r.Cost);

        lines.Add(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                  + "\u3000合计 ¥" + money.ToString("F2", CultureInfo.InvariantCulture));

        if (money <= 0)
        {
            lines.Add("这天没有消费");
            return string.Join(Environment.NewLine, lines);
        }

        var peak = rows.Sum(r => r.PeakCost);
        var offPeak = rows.Sum(r => r.OffPeakCost);
        var untiered = money - peak - offPeak;

        if (peak + offPeak <= 0)
        {
            lines.Add("这一天的花费分不出峰谷（账单里该模型只出现一个单价）");
        }
        else if (offPeak <= 0)
        {
            lines.Add("全部峰价 ¥" + peak.ToString("F2", CultureInfo.InvariantCulture));
        }
        else if (peak <= 0)
        {
            lines.Add("全部谷价 ¥" + offPeak.ToString("F2", CultureInfo.InvariantCulture));
        }
        else
        {
            lines.Add("峰价 ¥" + peak.ToString("F2", CultureInfo.InvariantCulture)
                      + " · 谷价 ¥" + offPeak.ToString("F2", CultureInfo.InvariantCulture));
        }

        // ★ 未分档的钱只有真存在时才写，而且写成单独一句：
        //   「峰 ¥0.00 · 谷 ¥7.07 · 未分档 ¥0.02」挤在同一行，会让人以为账算错了；
        //   那 2 分钱其实是按次计费的 function_call，本来就没有峰谷之分。
        if (untiered > 0.005m && peak + offPeak > 0)
        {
            lines.Add("另有 ¥" + untiered.ToString("F2", CultureInfo.InvariantCulture)
                      + " 分不出峰谷（按次计费的 function_call 之类）");
        }

        lines.Add("——————————————");

        // 当天花费高的在前：这行列表要回答的是「谁最贵」，不是「谁先出现」。
        foreach (var r in rows.Where(r => r.Cost > 0).OrderByDescending(r => r.Cost))
        {
            var one = "　" + r.KeyName + "\u3000¥" + r.Cost.ToString("F2", CultureInfo.InvariantCulture);

            // 只有一档时不写「峰 0.00 / 谷 6.26」：那个 0.00 会让人以为是漏算。
            // parts.Count == 0 的守卫是防御性的：HasTierSplit 目前等价于「两档至少一档 > 0」，
            // 但两档都小到格式化成 0.00 时，宁可不出括号，也不要输出「（峰 0.00 / 谷 0.00）」。
            var parts = new List<string>(2);

            if (r.PeakCost > 0)
                parts.Add("峰 " + r.PeakCost.ToString("F2", CultureInfo.InvariantCulture));

            if (r.OffPeakCost > 0)
                parts.Add("谷 " + r.OffPeakCost.ToString("F2", CultureInfo.InvariantCulture));

            if (parts.Count > 0)
                one += "（" + string.Join(" / ", parts) + "）";

            one += " · " + r.Requests.ToString("N0", CultureInfo.InvariantCulture) + " 次";
            one += " · 未命中 " + Tokens(r.CacheMissTokens);
            one += " · 输出 " + Tokens(r.OutputTokens);

            lines.Add(one);
        }

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    /// token 数的紧凑写法（15.3M / 812k / 940）。
    /// </summary>
    /// <remarks>悬停提示里逐位数字（15,281,338）既占地方又读不出量级，所以统一缩到 M/k。</remarks>
    private static string Tokens(long value)
        => value >= 1_000_000
            ? (value / 1_000_000.0).ToString("0.##", CultureInfo.InvariantCulture) + "M"
            : value >= 1_000
                ? (value / 1_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "k"
                : value.ToString(CultureInfo.InvariantCulture);

    private void AddText(string text, double x, double y, Brush brush, double size)
    {
        var tb = new TextBlock { Text = text, Foreground = brush, FontSize = size };
        Canvas.SetLeft(tb, x);
        Canvas.SetTop(tb, y);
        ChartCanvas.Children.Add(tb);
    }

    /// <summary>明细表：行=日期，列=每个 key 的花费 + 合计。</summary>
    /// <remarks>
    /// ★ 列跟着筛选走：这也是「十个 key 时表格横向溢出」的解法 ——
    ///   只看两三个 key 时表就窄了，不用横向拖着看。
    /// ★ 合计列是**所选**的合计（与汇总胶囊的「所选」一致），不是全量。
    /// </remarks>
    private void RenderTable()
    {
        TableGrid.Children.Clear();
        TableGrid.ColumnDefinitions.Clear();
        TableGrid.RowDefinitions.Clear();

        var shown = ShownRows();
        var keys = ShownKeys();
        var days = Days();

        TableGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });

        foreach (var _ in keys)
            TableGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });

        TableGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });

        var rowCount = days.Count + 2; // 表头 + 明细 + 合计

        for (var i = 0; i < rowCount; i++)
            TableGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 表头
        Cell("日期", 0, 0, Accent, Brushes.White, bold: true);

        for (var k = 0; k < keys.Count; k++)
            Cell(keys[k], 0, k + 1, Accent, Brushes.White, bold: true);

        Cell("合计", 0, keys.Count + 1, Accent, Brushes.White, bold: true, right: true);

        // 明细
        for (var i = 0; i < days.Count; i++)
        {
            var day = days[i];
            var bg = i % 2 == 0 ? Surface : Panel;

            Cell(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), i + 1, 0, bg, Fg);

            for (var k = 0; k < keys.Count; k++)
            {
                var cost = shown.Where(r => r.Date == day && r.KeyName == keys[k]).Sum(r => r.Cost);

                Cell(cost > 0 ? cost.ToString("F2", CultureInfo.InvariantCulture) : "—",
                     i + 1, k + 1, bg, cost > 0 ? Fg : Muted, right: true);
            }

            Cell(shown.Where(r => r.Date == day).Sum(r => r.Cost).ToString("F2", CultureInfo.InvariantCulture),
                 i + 1, keys.Count + 1, bg, Fg, bold: true, right: true);
        }

        // 合计行
        var last = days.Count + 1;

        Cell("合计", last, 0, Line, Fg, bold: true);

        for (var k = 0; k < keys.Count; k++)
        {
            Cell(shown.Where(r => r.KeyName == keys[k]).Sum(r => r.Cost).ToString("F2", CultureInfo.InvariantCulture),
                 last, k + 1, Line, Fg, bold: true, right: true);
        }

        Cell(shown.Sum(r => r.Cost).ToString("F2", CultureInfo.InvariantCulture),
             last, keys.Count + 1, Line, Fg, bold: true, right: true);
    }

    private void Cell(string text, int row, int col, Brush background, Brush foreground,
                      bool bold = false, bool right = false)
    {
        var tb = new TextBlock
        {
            Text = text,
            Foreground = foreground,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            TextAlignment = right ? TextAlignment.Right : TextAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 3, 6, 3),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var cell = new Border
        {
            Background = background,
            BorderBrush = Line,
            BorderThickness = new Thickness(0, 0, 1, 1),
            Child = tb,
        };

        Grid.SetRow(cell, row);
        Grid.SetColumn(cell, col);
        TableGrid.Children.Add(cell);
    }

    // ---------------------------------------------------------------- 缩放（照 K 线图那套手感）

    // 绘图区左右留白：绘图与鼠标换算必须用同一组数字，否则缩放会「跟手不准」。
    private const double ChartPadLeft = 58;
    private const double ChartPadRight = 10;

    /// <summary>视口起点（日期索引）。</summary>
    private int _viewStart;

    /// <summary>视口长度（多少天）；0 表示还没初始化。</summary>
    private int _viewLength;

    /// <summary>上次见到的日期总数：数据换了（切范围 / 刷新 / 改勾选）就自动复位成全量。</summary>
    private int _viewTotalSeen;

    private bool _panning;
    private Point _panOrigin;
    private int _panStartView;

    /// <summary>
    /// 把视口夹到合法区间；日期总数一变就复位成「全量」。
    /// </summary>
    /// <remarks>
    /// ★ 为什么用「总数变化」当复位信号，而不是在换范围的地方显式调用：
    ///   会改变日期总数的入口不止一个（切范围、刷新、勾选省略、改 key 筛选、取数失败后重试）。
    ///   挨个去调用，漏一个就会出现「索引越界 → 图空白」这种只在特定操作顺序下复现的 bug。
    /// </remarks>
    private void EnsureView(int total)
    {
        if (total <= 0)
        {
            _viewStart = 0;
            _viewLength = 0;
            _viewTotalSeen = 0;
            return;
        }

        if (total != _viewTotalSeen)
        {
            _viewTotalSeen = total;
            _viewStart = 0;
            _viewLength = total;
            return;
        }

        if (_viewLength <= 0 || _viewLength > total)
            _viewLength = total;

        _viewStart = Math.Clamp(_viewStart, 0, Math.Max(0, total - _viewLength));
    }

    /// <summary>复位成「全部日期」：把 seen 置 -1，下一次 EnsureView 就当数据换了。</summary>
    private void ResetZoom()
    {
        _viewTotalSeen = -1;
        _viewStart = 0;
        _viewLength = 0;
        RenderChart();
    }

    private void OnResetZoom(object sender, RoutedEventArgs e) => ResetZoom();

    /// <summary>「省略无用量日期」勾选变化：日期轴口径变了，缩放必须一起复位。</summary>
    private void OnOmitEmptyChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
            return;

        ResetZoom();
        RenderAll();
    }

    /// <summary>滚轮缩放：以鼠标下那一天为锚点（缩放时它钉在原地，不会跑偏）。</summary>
    private void OnChartWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        var total = Days().Count;

        if (total <= 1)
            return;

        EnsureView(total);

        var plotW = Math.Max(1, ChartCanvas.ActualWidth - ChartPadLeft - ChartPadRight);
        var ratio = Math.Clamp((e.GetPosition(ChartCanvas).X - ChartPadLeft) / plotW, 0, 1);

        var anchor = _viewStart + ratio * _viewLength;

        var newLength = (int)Math.Round(_viewLength * (e.Delta > 0 ? 0.8 : 1.25));
        newLength = Math.Clamp(newLength, Math.Min(3, total), total);

        _viewStart = (int)Math.Round(anchor - ratio * newLength);
        _viewLength = newLength;
        _viewStart = Math.Clamp(_viewStart, 0, Math.Max(0, total - newLength));

        RenderChart();
        e.Handled = true;
    }

    private void OnChartMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // ★ 双击复位写在这里，而不是 XAML 的 MouseDoubleClick：
        //   MouseDoubleClick 是 Control 的事件，Canvas 继承自 Panel，根本没有这个事件，
        //   在 XAML 里挂它会直接编译失败（CS1061 那类）。MouseButtonEventArgs 自带 ClickCount。
        if (e.ClickCount == 2)
        {
            ResetZoom();
            e.Handled = true;
            return;
        }

        _panning = true;
        _panOrigin = e.GetPosition(ChartCanvas);
        _panStartView = _viewStart;
        ChartCanvas.CaptureMouse();
    }

    private void OnChartMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_panning)
            return;

        var total = Days().Count;

        if (total <= _viewLength)
            return;

        var plotW = Math.Max(1, ChartCanvas.ActualWidth - ChartPadLeft - ChartPadRight);
        var slot = plotW / Math.Max(1, _viewLength);
        var shift = -(int)Math.Round((e.GetPosition(ChartCanvas).X - _panOrigin.X) / Math.Max(1, slot));

        _viewStart = Math.Clamp(_panStartView + shift, 0, Math.Max(0, total - _viewLength));
        RenderChart();
    }

    private void OnChartMouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_panning)
            return;

        _panning = false;
        ChartCanvas.ReleaseMouseCapture();
    }

    private void OnChartMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        // 拖拽中鼠标已被捕获，离开画布不算松手；真正松手走 MouseLeftButtonUp。
    }

    private void SetStatus(string text) => StatusText.Text = text;
}
