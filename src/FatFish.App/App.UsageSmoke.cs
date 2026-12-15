using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FatFish.App;

/// <summary>
/// 用量账单窗口的 GUI 冒烟（与 <c>App.xaml.cs</c> 同一个 partial 类）。
/// </summary>
/// <remarks>
/// ★ 为什么需要它：编译通过只证明 XAML 语法没问题，证明不了
///   「DynamicResource 能解析」「PasswordBox / GridSplitter 能建出来」「取数回来渲染不炸」。
///   这几件事只在**窗口真正构造并渲染**的那一刻才暴露。
///
/// ★ 为什么放在 App 而不是测试项目：测试项目是 net10.0（无 WPF），引用不了 Window。
///   GUI 只能靠真启动进程来验 —— 与厂房里 <c>RunEnvEditorSmoke</c> / <c>RunApprovalSmoke</c> 同一套路。
///
/// ★ 为什么要等 FirstLoad：只 Show 不等待的话，截到的永远是空图
///   （柱子是取数回来后画进 Canvas 的）。等 25 秒是上限，没 token / 没网也不影响窗口本身渲染。
///
/// ★ 为什么一次拍三张：这个窗口的两个开关（省略无用量日期、缩放）都是**纯视觉**行为，
///   单测碰不到。同一个进程里摆好状态连拍三张，比启动三次便宜，也比「看一眼觉得没问题」可靠。
///
/// ★ 窗口放在 (-20000, -20000)：屏幕外渲染，不打扰正在用电脑的人。
/// </remarks>
public partial class App
{
    /// <summary>用法：<c>set FATFISH_SMOKE_USAGE=&lt;png 路径&gt;</c>，可选 <c>FATFISH_SMOKE_USAGE_ROOT</c> 指定工作台。</summary>
    private async void RunUsageSmoke(string pngPath)
    {
        UsageWindow? window = null;

        try
        {
            var root = Environment.GetEnvironmentVariable("FATFISH_SMOKE_USAGE_ROOT");

            if (string.IsNullOrWhiteSpace(root))
                root = Directory.GetCurrentDirectory();

            window = new UsageWindow(root.Trim())
            {
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
                Width = 1060,
                Height = 780,
            };

            // FATFISH_SMOKE_USAGE_RANGE=all 时以「全部历史」模式跑：
            // 这条路径会从当前月往回走、连续 3 个空月才停，是唯一能自动验「回溯」的方式。
            if (string.Equals(
                    Environment.GetEnvironmentVariable("FATFISH_SMOKE_USAGE_RANGE"),
                    "all",
                    StringComparison.OrdinalIgnoreCase))
            {
                window.RangeBox.SelectedIndex = 4;
            }

            window.Show();

            var load = window.FirstLoad;

            // 「全部历史」要回溯十几个月份，25 秒可能不够：放宽到 120 秒。
            if (load is not null)
                await Task.WhenAny(load, Task.Delay(120000)).ConfigureAwait(true);

            await SettleAsync().ConfigureAwait(true);

            var report = new List<string>
            {
                "尺寸：" + Px(window.ActualWidth) + "×" + Px(window.ActualHeight),
                "数据行：" + window.RowCountForSmoke,
                "状态：" + window.StatusForSmoke,
            };

            // 悬停提示原件：峰/谷拆分只在这里看得见 —— 截图里 tooltip 不悬停不显示
            if (window.LastDayForSmoke is { } lastDay && window.TooltipForSmoke(lastDay) is { } tip)
            {
                report.Add("悬停提示（最后一天）：");
                report.Add(tip);
            }

            // 再验一条「峰谷并存」的：最后一天常常整日都在谷时段，只验它等于没验两档文案
            if (window.LastMixedTierDayForSmoke is { } mixedDay && window.TooltipForSmoke(mixedDay) is { } mixedTip)
            {
                report.Add("悬停提示（最近一个有峰有谷的日子）：");
                report.Add(mixedTip);
            }

            // ① 默认态（省略无用量日期）
            Save(window, pngPath, "");
            report.Add("shot1 = 默认（省略无用量日期）");

            // ② 取消「省略」：按自然日历铺开，零消费日留空位
            var allDays = window.SmokeConfigure(omitEmpty: false, keepFraction: 1.0);
            await SettleAsync().ConfigureAwait(true);
            Save(window, pngPath, ".alldays");
            report.Add("shot2 = 不省略（日期轴共 " + allDays + " 天）");

            // ③ 放大到约三分之一 + 省略（等价于滚轮往里滚几下）
            var zoomedDays = window.SmokeConfigure(omitEmpty: true, keepFraction: 0.35);
            await SettleAsync().ConfigureAwait(true);
            Save(window, pngPath, ".zoom");
            report.Add("shot3 = 缩放（日期轴共 " + zoomedDays + " 天，视口取 35%）");

            // ④ 只看其中 2 个 key：汇总里未选的压暗、明细表列变少、柱只剩两层
            var allKeys = window.KeyNamesForSmoke;
            var picked = new List<string>();

            for (var i = 2; i < allKeys.Length && picked.Count < 2; i++)
                picked.Add(allKeys[i]);

            if (picked.Count == 2)
            {
                var shownKeys = window.SmokeSelectKeys(picked);
                await SettleAsync().ConfigureAwait(true);
                Save(window, pngPath, ".filtered");
                report.Add("shot4 = 只看 " + string.Join(" + ", picked)
                           + "（生效 " + shownKeys + "/" + allKeys.Length + " 个 key）");

                // 状态栏必须跟着筛选变（「所选 / 已筛选 N/M」）—— 这条不进报告就等于没验
                report.Add("shot4 后状态：" + window.StatusForSmoke);
            }
            else
            {
                report.Add("shot4 = 跳过（key 少于 4 个，凑不出「只看 2 个」）");
            }

            // ⑤ 「全不选」：空集是合法状态，图会显示提示、表只剩日期+合计列
            window.SmokeSelectNone();
            await SettleAsync().ConfigureAwait(true);
            Save(window, pngPath, ".none");
            report.Add("shot5 = 全不选（空态）");
            report.Add("shot5 后状态：" + window.StatusForSmoke);

            File.WriteAllText(pngPath + ".txt", string.Join(Environment.NewLine, report));

            // tag 已经带「SMOKE_USAGE」，正文里就不再重复一遍
            WriteSmokeResult("OK" + Environment.NewLine + string.Join(Environment.NewLine, report), "SMOKE_USAGE");

            window.Close();
            Shutdown(0);
        }
        catch (Exception ex)
        {
            WriteSmokeResult("FAIL " + ex, "SMOKE_USAGE");

            try
            {
                window?.Close();
            }
            catch (InvalidOperationException)
            {
            }

            Shutdown(2);
        }
    }

    /// <summary>等布局 / 绘制跑完这一轮（Yield 是静态方法，必须用类型名限定）。</summary>
    /// <remarks>
    /// ★ Yield 返回的是 <c>DispatcherPriorityAwaitable</c>，不是 Task ——
    ///   它没有 <c>ConfigureAwait</c>（加上去是 CS1929），await 它就够了。
    /// </remarks>
    private static async Task SettleAsync()
    {
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    /// <summary>把窗口当前内容渲成 PNG；<paramref name="suffix"/> 非空时插在扩展名之前。</summary>
    private static void Save(Window window, string pngPath, string suffix)
    {
        var width = window.ActualWidth > 1 ? window.ActualWidth : 1060;
        var height = window.ActualHeight > 1 ? window.ActualHeight : 780;

        var bitmap = new RenderTargetBitmap((int)width, (int)height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));

        var target = suffix.Length == 0
            ? pngPath
            : Path.Combine(
                Path.GetDirectoryName(pngPath) ?? ".",
                Path.GetFileNameWithoutExtension(pngPath) + suffix + Path.GetExtension(pngPath));

        using var fs = File.Create(target);
        encoder.Save(fs);
    }
}
