using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace FatFish.Core.Net;

/// <summary>
/// 一天 × 一个 API key 的用量与花费（官方账单口径）。
/// </summary>
/// <param name="Date">账单日（**UTC 日**，和 platform.deepseek.com 导出一致）。</param>
/// <param name="KeyName">API key 的名字（控制台里起的名字，如 <c>verifier</c>）。</param>
/// <param name="Cost">当天该 key 的花费（人民币，含峰谷两档单价）。</param>
/// <param name="Requests">当天该 key 的成功请求数。</param>
/// <param name="CacheHitTokens">命中上下文的输入 token（单价极低，0.02~0.04 元/M）。</param>
/// <param name="CacheMissTokens">未命中的输入 token（**这是花钱的主因**，1~2 元/M）。</param>
/// <param name="OutputTokens">输出 token。</param>
/// <param name="PeakCost">
/// 其中按**峰时单价**结算的部分（人民币）。0 表示这一天该 key 没有峰时段消费，
/// 或者这个模型的单价分不出峰谷（见 <see cref="PlatformUsageService.DetectTiers"/>）。
/// </param>
/// <param name="OffPeakCost">
/// 其中按**谷时单价**结算的部分（人民币）。DeepSeek 的谷时价 = 峰时价 × 0.5。
/// </param>
public sealed record PlatformUsageRow(
    DateOnly Date,
    string KeyName,
    decimal Cost,
    long Requests,
    long CacheHitTokens,
    long CacheMissTokens,
    long OutputTokens,
    decimal PeakCost = 0m,
    decimal OffPeakCost = 0m)
{
    /// <summary>输入 token 合计。</summary>
    public long InputTokens => CacheHitTokens + CacheMissTokens;

    /// <summary>
    /// 每次请求携带的**未命中**输入 token —— 判断「这次调用是贵还是便宜」最硬的指标。
    /// </summary>
    public double MissPerRequest => Requests > 0 ? (double)CacheMissTokens / Requests : 0;

    /// <summary>峰谷之外的部分：这个模型的单价在账单里分不出两档（例如只出现一个单价）。</summary>
    /// <remarks>
    /// ★ 不做「按比例硬摊」：摊出来的数字看着精确，实际是编的。
    ///   分不出来就标成未分档，界面上如实写出来 —— 这比一个漂亮但错的拆分有用。
    /// </remarks>
    public decimal UntieredCost => Cost - PeakCost - OffPeakCost;

    /// <summary>这一天该 key 是否至少有一部分能分出峰/谷。</summary>
    public bool HasTierSplit => PeakCost > 0 || OffPeakCost > 0;
}

/// <summary>
/// 一个月的取数结果：聚合好的行 + **原始 CSV 全文** + 抓取时刻。
/// </summary>
/// <param name="Year">年。</param>
/// <param name="Month">月。</param>
/// <param name="Rows">按「天 × key」聚合好的行。</param>
/// <param name="RawCsv">
/// 官方 <c>amount-YYYY-M.csv</c> 的原文（归档要存这个，不是聚合结果 ——
/// 解析规则将来变了可以拿原件重算）。
/// </param>
/// <param name="FetchedAt">抓取时刻（本机时区）。判断「要不要重拉」就看它 + 该月最后一天离现在多久。</param>
public sealed record MonthlyUsage(
    int Year,
    int Month,
    IReadOnlyList<PlatformUsageRow> Rows,
    string RawCsv,
    DateTimeOffset FetchedAt);

/// <summary>拉取用量时的可读错误（带平台返回的 code）。</summary>
public sealed class PlatformUsageException : Exception
{
    public PlatformUsageException(string message, int code = 0, Exception? inner = null)
        : base(message, inner)
        => Code = code;

    /// <summary>平台返回的 code：<c>40002</c>=没带 token、<c>40003</c>=token 无效/过期。</summary>
    public int Code { get; }
}

/// <summary>
/// DeepSeek 控制台用量取数（官方导出接口）。
/// </summary>
/// <remarks>
/// ★ 为什么不是「按 key 查用量」的 JSON 接口：
///   DeepSeek 公开 API 只有 <c>GET /user/balance</c>，没有用量接口；
///   网页端那两个 <c>usage/by_api_key/amount</c> / <c>cost</c> 在 2026-11-27 实测 **404**（文档过期了）。
///   真正还在工作的只有 <c>GET /api/v0/usage/export?month=&amp;year=</c>：
///   它返回一个 ZIP，里面是 <c>amount-YYYY-M.csv</c>（按天 × 按 key × 计费类型，带每 token 单价）
///   和 <c>cost-YYYY-M.csv</c>。所以这里走导出，而不是走某个不存在的 JSON 接口。
///
/// ★ 为什么要 userToken 而不是 API key：
///   导出接口认的是**控制台登录态**（浏览器 localStorage 里的 <c>userToken</c>）。
///   API key 打过去只会得到 <c>{"code":40002,"msg":"Missing Token"}</c>。
///
/// ★ 记账口径：<c>cost = price × amount</c>，逐行相加。
///   不能「用单一均价 × token 总数」—— 账单里同一个类型会出现**两个不同单价**（峰/谷），
///   均价一乘就把差额算丢了。<c>request_count</c> 行没有 price，只拿它数请求数。
/// </remarks>
public sealed class PlatformUsageService : IDisposable
{
    /// <summary>平台接口根地址（私有接口，随时可能变）。</summary>
    public const string BaseUrl = "https://platform.deepseek.com/api/v0/";

    /// <summary>认哪些环境变量作为 token（先查环境，再查文件）。</summary>
    public static readonly string[] TokenEnvKeys = ["PLATFORM_TOKEN", "DEEPSEEK_PLATFORM_TOKEN", "DEEPSEEK_USER_TOKEN"];

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _token;

    public PlatformUsageService(string token, HttpMessageHandler? handler = null)
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new PlatformUsageException("没有 token：先在窗口里粘贴一次，或用「从 Edge/Chrome 读取登录态」自动取。");

        _token = token.Trim().Trim('"', '\'');

        if (_token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            _token = _token[7..].Trim();

        // 无论有没有外部 handler，HttpClient 都是本类自己 new 的，所以由本类释放；
        // 传进来的 handler 走 disposeHandler:false，不会被我们连坐释放。
        _ownsHttp = true;
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromSeconds(60);
    }

    /// <summary>token 文件位置：<c>&lt;工作台&gt;/_secrets/ds_token.txt</c>。</summary>
    public static string TokenFilePath(string root) => Path.Combine(root, "_secrets", "ds_token.txt");

    /// <summary>读 token：先环境变量，再工作台里的文件。都没有返回 null。</summary>
    public static string? ResolveToken(string root)
    {
        foreach (var key in TokenEnvKeys)
        {
            var v = Environment.GetEnvironmentVariable(key);

            if (!string.IsNullOrWhiteSpace(v) && LooksLikeToken(v))
                return v.Trim();
        }

        try
        {
            var path = TokenFilePath(root);

            if (File.Exists(path))
            {
                var text = File.ReadAllText(path).Trim().Trim('"', '\'');

                if (LooksLikeToken(text))
                    return text;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 读不到就当没有：下一步会提示用户粘贴或从浏览器取。
        }

        return null;
    }

    /// <summary>把 token 写进工作台文件（目录不存在就建）。调用方负责处理覆盖前的备份。</summary>
    public static void SaveToken(string root, string token)
    {
        var path = TokenFilePath(root);
        var dir = Path.GetDirectoryName(path);

        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        File.WriteAllText(path, token.Trim() + Environment.NewLine);
    }

    /// <summary>粗判「像不像一个 token」—— 太短、带空格、明显是 URL 的都判否。</summary>
    public static bool LooksLikeToken(string? s)
    {
        if (string.IsNullOrWhiteSpace(s))
            return false;

        var v = s.Trim().Trim('"', '\'');

        if (v.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            v = v[7..].Trim();

        if (v.Length < 20 || v.Length > 4096)
            return false;

        if (v.Contains(' ') || v.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }

    /// <summary>
    /// 验证 token 是否还能用。返回 true=有效。
    /// </summary>
    /// <remarks>
    /// 用 <c>users/get_user_summary</c> 探一下：无效 token 会返回 <c>code=40003</c>。
    /// 为什么不用 export 探：export 一次要传几十 KB ZIP，探活没必要那么贵。
    /// </remarks>
    public async Task<bool> ValidateAsync(CancellationToken ct = default)
    {
        var (code, _) = await CallAsync("users/get_user_summary", null, ct).ConfigureAwait(false);
        return code == 0;
    }

    /// <summary>
    /// 取账号累计消费总额（<c>total_costs</c>，默认人民币）。
    /// </summary>
    /// <remarks>
    /// ★ 这个数是「全部历史回溯」的锚：从当月往回累加，追平它就该停 —— 见 <see cref="HistoryWalk"/>。
    /// ★ 它和按 <c>amount-*.csv</c> 累加出来的数字**可能不完全相等**（实测差 0.21 元）：
    ///   口径（function_call 计费）与快照时刻（当月还在长）都会带来零头，
    ///   所以判定必须带容差，不能死等相等。
    /// </remarks>
    /// <exception cref="PlatformUsageException">拿不到 / 响应里没有该币种。</exception>
    public async Task<decimal> GetTotalCostAsync(string currency = "CNY", CancellationToken ct = default)
    {
        var (code, bytes) = await CallAsync("users/get_user_summary", null, ct).ConfigureAwait(false);

        if (code != 0 || bytes is null)
            throw DescribeFailure(code);

        using var doc = JsonDocument.Parse(bytes);

        if (!doc.RootElement.TryGetProperty("data", out var data)
            || !data.TryGetProperty("biz_data", out var biz)
            || !biz.TryGetProperty("total_costs", out var costs)
            || costs.ValueKind != JsonValueKind.Array)
            throw new PlatformUsageException("平台响应里没有 total_costs（接口可能改版了）");

        foreach (var item in costs.EnumerateArray())
        {
            var cur = item.TryGetProperty("currency", out var c) ? c.GetString() : null;

            if (!string.Equals(cur, currency, StringComparison.OrdinalIgnoreCase))
                continue;

            if (item.TryGetProperty("amount", out var amount)
                && decimal.TryParse(amount.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                return value;
        }

        throw new PlatformUsageException("平台没有返回 " + currency + " 的累计消费");
    }

    /// <summary>
    /// 取某个月的用量：聚合结果 + **原始 CSV 全文** + 抓取时刻。
    /// </summary>
    /// <remarks>
    /// ★ 为什么连原始 CSV 一起带回来（2026-11-27，为归档而改）：
    ///   归档要存**官方原件**，不是算好的结果。解析规则将来若变（比如 type 的单复数又改），
    ///   拿原件重算就行；存聚合结果等于把「当时怎么理解的」固化进磁盘，改不动了。
    /// ★ <c>FetchedAt</c> 是**抓取时刻**，不是「这个月归过了」这种粗标记：
    ///   账单按 UTC 日结，某天最后几小时的消费可能晚于归档才落库。
    ///   要不要重拉，靠「该月最后一天离现在多久」+ 抓取时刻一起判断 —— 见 PlatformUsageArchive。
    /// </remarks>
    public async Task<MonthlyUsage> FetchMonthAsync(int year, int month, CancellationToken ct = default)
    {
        if (month is < 1 or > 12)
            throw new ArgumentOutOfRangeException(nameof(month), month, "月份必须 1~12");

        var query = new Dictionary<string, string>
        {
            ["month"] = month.ToString(CultureInfo.InvariantCulture),
            ["year"] = year.ToString(CultureInfo.InvariantCulture),
        };

        var (code, bytes) = await CallAsync("usage/export", query, ct).ConfigureAwait(false);

        if (code != 0)
            throw DescribeFailure(code);

        if (bytes is null || bytes.Length == 0)
            throw new PlatformUsageException("导出接口返回了空内容");

        // 正常是一条 ZIP（PK 开头）；不是的话，里面通常是 {"code":…,"msg":…}
        if (bytes.Length < 2 || bytes[0] != 0x50 || bytes[1] != 0x4B)
            throw new PlatformUsageException("导出接口没有返回 ZIP：" + PeekText(bytes));

        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);

        foreach (var entry in zip.Entries)
        {
            var name = entry.Name;

            if (!name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!name.Contains("amount", StringComparison.OrdinalIgnoreCase))
                continue;

            using var stream = entry.Open();
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

            var raw = reader.ReadToEnd();
            using var csvReader = new StringReader(raw);

            return new MonthlyUsage(year, month, AggregateCsv(csvReader), raw, DateTimeOffset.Now);
        }

        throw new PlatformUsageException("ZIP 里没有 amount-*.csv（导出格式可能变了）");
    }

    /// <summary>
    /// 解析官方 <c>amount-*.csv</c> 并聚合到「天 × key」。
    /// </summary>
    /// <remarks>
    /// 列：<c>user_id, utc_date, model, name, api_key_name, api_key, type, price, amount</c>。
    /// 注意 <c>type</c> 在不同月份的拼写不一致（<c>input_cache_miss_token</c> / <c>…tokens</c>），
    /// 所以按前缀匹配，不按全等 —— 用全等会在某些月份静默少算一大截。
    ///
    /// ★ 峰谷拆分（2026-11-27 加）：账面只有「天」，没有小时，所以峰/谷**只能靠单价认**——
    ///   同一 <c>(model, type)</c> 在账单里出现两个单价，且高的是低的 2 倍，那就是峰/谷。
    ///   这决定了必须**扫两遍**：先扫全月收集单价，才知道哪一行属于哪一档。
    /// ★ 判不出来就标「未分档」（<see cref="PlatformUsageRow.UntieredCost"/>），不硬摊：
    ///   跨期调价也会让同一 (model, type) 出现两个单价（实测 <c>deepseek-v4-flash</c> 的
    ///   cache_hit 是 10 倍差，那是 4 月调价，不是峰谷），靠 2 倍这个比例才分得开。
    /// </remarks>
    public static IReadOnlyList<PlatformUsageRow> AggregateCsv(TextReader reader)
    {
        var text = reader.ReadToEnd();

        if (text.Length == 0)
            return [];

        using var head = new StringReader(text);
        var header = head.ReadLine();

        if (header is null)
            return [];

        var cols = SplitCsv(header);
        var idx = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < cols.Count; i++)
            idx[cols[i].Trim()] = i;

        int Need(string name) => idx.TryGetValue(name, out var i) ? i : -1;

        var iDate = Need("utc_date");
        var iKey = Need("api_key_name");
        var iModel = Need("model");
        var iType = Need("type");
        var iPrice = Need("price");
        var iAmount = Need("amount");

        if (iDate < 0 || iKey < 0 || iType < 0 || iAmount < 0)
            throw new PlatformUsageException("CSV 列名不认识：" + header);

        var needWidth = Math.Max(iDate, Math.Max(iKey, Math.Max(iType, iAmount)));

        // ---- 第一遍：只收集单价，判出每个 (model, type) 的两档 ----
        var seen = new Dictionary<(string Model, string Type), HashSet<decimal>>();

        foreach (var f in DataRows(text))
        {
            if (f.Count <= needWidth || iPrice < 0 || iPrice >= f.Count)
                continue;

            var price = ParseDecimal(f[iPrice]);

            if (price <= 0)
                continue;

            var model = iModel >= 0 && iModel < f.Count ? f[iModel].Trim() : string.Empty;
            var slot = (Model: model, Type: f[iType].Trim());

            if (!seen.TryGetValue(slot, out var set))
                seen[slot] = set = [];

            set.Add(price);
        }

        var tiers = new Dictionary<(string Model, string Type), (decimal Peak, decimal OffPeak)>();

        foreach (var (slot, prices) in seen)
        {
            if (DetectTiers(prices) is { } t)
                tiers[slot] = t;
        }

        // ---- 第二遍：聚合 ----
        var acc = new Dictionary<(DateOnly Date, string Key), Acc>();

        foreach (var f in DataRows(text))
        {
            if (f.Count <= needWidth)
                continue;

            if (!DateOnly.TryParseExact(f[iDate].Trim(), "yyyyMMdd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date))
                continue;

            var key = f[iKey].Trim();

            if (key.Length == 0)
                key = "(未命名)";

            var type = f[iType].Trim();
            var amount = ParseDecimal(f[iAmount]);

            if (!acc.TryGetValue((date, key), out var a))
            {
                a = new Acc();
                acc[(date, key)] = a;
            }

            if (type.Equals("request_count", StringComparison.OrdinalIgnoreCase))
            {
                a.Requests += (long)amount;
                continue;
            }

            // 有单价的行才产生钱；request_count / function_call 的 price 可能是空的
            var price = iPrice >= 0 && iPrice < f.Count ? ParseDecimal(f[iPrice]) : 0m;
            var money = price * amount;

            a.Cost += money;

            if (money != 0m && tiers.Count > 0)
            {
                var model = iModel >= 0 && iModel < f.Count ? f[iModel].Trim() : string.Empty;

                if (tiers.TryGetValue((model, type), out var tier))
                {
                    if (price == tier.Peak)
                        a.PeakCost += money;
                    else if (price == tier.OffPeak)
                        a.OffPeakCost += money;
                }
            }

            if (type.StartsWith("input_cache_hit", StringComparison.OrdinalIgnoreCase))
                a.CacheHit += (long)amount;
            else if (type.StartsWith("input_cache_miss", StringComparison.OrdinalIgnoreCase))
                a.CacheMiss += (long)amount;
            else if (type.StartsWith("output", StringComparison.OrdinalIgnoreCase))
                a.Output += (long)amount;
        }

        return acc
            .Select(kv => new PlatformUsageRow(
                kv.Key.Date, kv.Key.Key, kv.Value.Cost, kv.Value.Requests,
                kv.Value.CacheHit, kv.Value.CacheMiss, kv.Value.Output,
                kv.Value.PeakCost, kv.Value.OffPeakCost))
            .OrderBy(r => r.Date)
            .ThenByDescending(r => r.Cost)
            .ToList();
    }

    /// <summary>
    /// 从一组单价判断「这个 (model, type) 有没有峰谷两档」。
    /// </summary>
    /// <returns>
    /// 恰好两个单价、且高的约等于低的 <b>2 倍</b>时返回 <c>(峰, 谷)</c>；否则返回 null（= 分不出，按未分档处理）。
    /// </returns>
    /// <remarks>
    /// ★ 为什么卡 2 倍，而不是「两个单价就算峰谷」：
    ///   实测 2026-04 的 <c>deepseek-v4-flash / input_cache_hit</c> 同时有 0.00000002 与 0.0000002
    ///   （10 倍），那是**跨期调价**，不是峰谷；把它当峰谷会把 4 月整月的账拆错。
    /// ★ 容差 1.9~2.1 而不是精确相等：价格是十进制字符串，将来若出现 0.4 / 0.2 这种
    ///   别的折扣比例，宁可判不出来，也不要硬套。
    /// </remarks>
    public static (decimal Peak, decimal OffPeak)? DetectTiers(IEnumerable<decimal> prices)
    {
        ArgumentNullException.ThrowIfNull(prices);

        var distinct = prices.Where(p => p > 0m).Distinct().OrderBy(p => p).Take(3).ToList();

        if (distinct.Count != 2)
            return null;

        var low = distinct[0];
        var high = distinct[1];
        var ratio = high / low;

        return ratio is >= 1.9m and <= 2.1m ? (high, low) : null;
    }

    /// <summary>逐行切分（跳过表头与空行）。两遍扫描共用同一套切分，避免「两遍规则不一致」。</summary>
    private static IEnumerable<List<string>> DataRows(string text)
    {
        using var reader = new StringReader(text);

        // 跳过表头
        if (reader.ReadLine() is null)
            yield break;

        string? line;

        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0)
                continue;

            yield return SplitCsv(line);
        }
    }

    private sealed class Acc
    {
        public decimal Cost;
        public decimal PeakCost;
        public decimal OffPeakCost;
        public long Requests;
        public long CacheHit;
        public long CacheMiss;
        public long Output;
    }

    private static decimal ParseDecimal(string s)
        => decimal.TryParse(s?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0m;

    /// <summary>极简 CSV 切分：只处理双引号包裹（官方导出里其实没有引号，但不能假设）。</summary>
    /// <remarks>public 是给单测用的：这段逻辑错一个字符就会让整月账单算错，必须能被单独验证。</remarks>
    public static List<string> SplitCsv(string line)
    {
        var list = new List<string>(16);
        var sb = new StringBuilder(line.Length);
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];

            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        sb.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (c == ',')
            {
                list.Add(sb.ToString());
                sb.Clear();
            }
            else
            {
                sb.Append(c);
            }
        }

        list.Add(sb.ToString());
        return list;
    }

    /// <summary>
    /// 调一次接口：成功（code==0）返回原始字节；失败返回 code 与 null。
    /// </summary>
    /// <remarks>
    /// ★ 429 退避重试（2026-11-27 实测踩到）：连着打二十来个 <c>usage/export</c> 就会被平台限流，
    ///   返回 <c>HTTP 429</c>。「全部历史」正好是这种连续请求的模式，不重试的话
    ///   十几年的账会中途断在一个随机的月份上。这里退避 2s / 4s 各重试一次 ——
    ///   实测 429 是短时窗口限流，等几秒就恢复，没必要引入更复杂的令牌桶。
    /// </remarks>
    private async Task<(int Code, byte[]? Bytes)> CallAsync(
        string path, Dictionary<string, string>? query, CancellationToken ct)
    {
        var url = BaseUrl + path;

        if (query is { Count: > 0 })
            url += "?" + string.Join("&", query.Select(kv => kv.Key + "=" + Uri.EscapeDataString(kv.Value)));

        for (var attempt = 0; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _token);
            req.Headers.TryAddWithoutValidation("Accept", "*/*");
            req.Headers.TryAddWithoutValidation("x-client-platform", "web");
            req.Headers.TryAddWithoutValidation("User-Agent", "FatFish/2.1 (+usage-window)");

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);

            if ((int)resp.StatusCode == 429 && attempt < 2)
            {
                await Task.Delay(TimeSpan.FromSeconds(2 * (attempt + 1)), ct).ConfigureAwait(false);
                continue;
            }

            // ZIP 只有 export 会返回，直接当成功
            if (bytes.Length >= 2 && bytes[0] == 0x50 && bytes[1] == 0x4B)
                return (0, bytes);

            try
            {
                using var doc = JsonDocument.Parse(bytes);
                var code = doc.RootElement.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : 0;
                return (code, code == 0 ? bytes : null);
            }
            catch (JsonException)
            {
                return ((int)resp.StatusCode, null);
            }
        }
    }

    private static PlatformUsageException DescribeFailure(int code) => code switch
    {
        40002 => new PlatformUsageException(
            "平台说「Missing Token」：这串 token 没被带上，或者粘贴时截断了。", code),
        40003 => new PlatformUsageException(
            "token 已失效（多半是重新登录过）。请重新取一次登录态：Edge/Chrome 打开 platform.deepseek.com，"
            + "F12 → Console → copy(localStorage.getItem('userToken'))，再粘进窗口。", code),
        429 => new PlatformUsageException(
            "平台限流了（HTTP 429）：短时间内请求太多。已经退避重试过两次仍不行，"
            + "等半分钟再点「刷新」即可 —— 已归档的月份不会重拉，只补没抓到的。", code),
        _ => new PlatformUsageException("平台返回 code=" + code + "，取不到用量。", code),
    };

    private static string PeekText(byte[] bytes)
    {
        var s = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 200));
        return s.Replace("\r", " ").Replace("\n", " ");
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }
}
