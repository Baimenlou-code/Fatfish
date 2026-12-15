using System.Text.Json;
using FatFish.Core.Llm;

namespace FatFish.Core.Tools.Desktop;

/// <summary>
/// cua_screenshot —— 看屏幕（Computer Use 的眼睛，2026-12-15）。
///
/// <para>
/// 抓屏 → PNG → 以**原生视觉图片块**回给模型（复用 ws_view_image 那套
/// <see cref="ToolResult.Images"/> / <see cref="ChatMessage.Images"/>）：
/// 模型直接看得到屏幕内容，不再需要另起一次模型调用去转述截图。
/// </para>
///
/// <para>
/// 只读、无副作用、不落盘 —— 因此不进审批表（读免批档下直接跑），auto 核验也不送审。
/// 画面太大时先按区域平均缩到 max_width 以内（视觉模型那边反正会缩到 ~1300 级）。
/// </para>
/// </summary>
public sealed class CuaScreenshotTool : ITool
{
    public const string ToolName = "cua_screenshot";

    public string Name => ToolName;

    public string Description =>
        "看当前电脑屏幕（截屏）。返回的是**图片本身**（原生视觉，你直接看得到屏幕上的内容），" +
        "并带 virtual_screen / captured_region / origin_x,origin_y / scale —— " +
        "把图上像素 (u,v) 换成桌面坐标：x = origin_x + u / scale，y = origin_y + v / scale。" +
        "可选 region=\"x,y,w,h\" 只截一块放大看清（桌面绝对坐标）；" +
        "max_width 控制最长边（默认 1280；传 0 = 原始像素、scale=1 不用换算但费带宽）。" +
        "只读、不落盘、不需要审批。先截图看清再动手点——别凭记忆猜坐标；动作之后立刻再截一张确认。";

    public JsonElement ParametersSchema => Schema.Object(
        [
            ("region", Schema.String(
                "可选，只截一块：\"x,y,w,h\"（桌面绝对坐标；多显示器时虚拟屏幕原点可能不在 0,0、x 可为负）")),
            ("max_width", Schema.Integer(
                "可选，截图最长边缩到这么多像素（等比缩，0=原始尺寸）。默认 1280", 0, 4096)),
        ]);

    public bool IsReadOnly => true;

    public bool HasSideEffects => false;

    /// <summary>
    /// 同批可并发执行：截屏只读、不改任何共享状态（不碰 CuaSnapshotRegistry）。
    /// 典型用法：同一批里 cua_screenshot + cua_windows 一起发。
    /// </summary>
    public bool ParallelSafe => true;

    public ValueTask<ToolResult> ExecuteAsync(ToolContext context, JsonElement args, CancellationToken ct)
    {
        var vs = DesktopNative.VirtualScreen();

        var x = vs.X;
        var y = vs.Y;
        var w = vs.Width;
        var h = vs.Height;

        var region = args.GetString("region");

        if (!string.IsNullOrWhiteSpace(region))
        {
            var parts = region.Split(',', StringSplitOptions.TrimEntries);

            if (parts.Length != 4
                || !int.TryParse(parts[0], out x)
                || !int.TryParse(parts[1], out y)
                || !int.TryParse(parts[2], out w)
                || !int.TryParse(parts[3], out h)
                || w <= 0
                || h <= 0)
            {
                return ValueTask.FromResult(ToolResult.Failure(
                    "region 格式应为 \"x,y,w,h\"（四个整数，w/h 为正）"));
            }
        }

        // 先在工具层把区域夹进虚拟屏幕：这样 captured_region / origin / scale 报的都是**实际截到的那块**
        //（TryCapturePng 内部也会夹一次；两边不一致的话模型按报出来的 origin 换算就会偏）。
        var left = Math.Max(x, vs.X);
        var top = Math.Max(y, vs.Y);
        var right = Math.Min(x + w, vs.X + vs.Width);
        var bottom = Math.Min(y + h, vs.Y + vs.Height);

        if (right <= left || bottom <= top)
        {
            return ValueTask.FromResult(ToolResult.Failure(
                $"要截的区域在屏幕之外：({x},{y},{w},{h})，虚拟屏幕 ({vs.X},{vs.Y},{vs.Width},{vs.Height})"));
        }

        var capW = right - left;
        var capH = bottom - top;

        var maxWidth = Math.Clamp(args.GetInt("max_width", 1280), 0, 4096);

        ct.ThrowIfCancellationRequested();

        if (!DesktopNative.TryCapturePng(left, top, capW, capH, maxWidth, out var png, out var outW, out var outH, out var err))
            return ValueTask.FromResult(ToolResult.Failure($"截图失败：{err}"));

        // 图上像素 → 桌面坐标：x = origin_x + u / scale（scale = 输出宽 / 截取宽，缩放时 <1）
        var scale = Math.Round((double)outW / Math.Max(1, capW), 4);

        var image = new ChatImage("image/png", Convert.ToBase64String(png), "auto", "屏幕截图");

        return ValueTask.FromResult(ToolResult.Success(new
        {
            width = outW,
            height = outH,
            bytes = png.Length,
            origin_x = left,
            origin_y = top,
            scale,
            captured_region = new { x = left, y = top, width = capW, height = capH },
            virtual_screen = new { x = vs.X, y = vs.Y, width = vs.Width, height = vs.Height },
            hint = "图上像素 (u,v) → 桌面坐标：x = origin_x + u / scale，y = origin_y + v / scale。要免换算就传 max_width=0（scale=1）。",
        }, notice: $"屏幕截图已附在本结果里（{outW}×{outH}，scale={scale}）：直接看即可。")
            with { Images = new[] { image } });
    }
}
