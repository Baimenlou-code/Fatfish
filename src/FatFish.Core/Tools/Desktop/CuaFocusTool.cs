using System.Text.Json;

namespace FatFish.Core.Tools.Desktop;

/// <summary>
/// cua_focus —— 把某个窗口切到前台（有副作用，2026-12-15）。
///
/// <para>
/// 键盘事件（cua_keyboard）只发给**当前前台窗口** —— 所以「先聚焦目标窗口」是操作任何应用的前提。
/// 与 cua_mouse / cua_keyboard 同档：登记在 HighRiskTools + NeverAutoApprove（读免批档下要人点头）。
/// </para>
/// </summary>
public sealed class CuaFocusTool : ITool
{
    public const string ToolName = "cua_focus";

    public string Name => ToolName;

    public string Description =>
        "把某个窗口切到前台（键盘事件只发给前台窗口，所以动手前要先把目标窗口聚焦）。" +
        "hwnd 或 title 二选一：hwnd 来自 cua_windows；title 用子串匹配（不区分大小写，取最上面的那个）。" +
        "最小化的窗口会先还原。有副作用、要审批、永不给一键放行。";

    public JsonElement ParametersSchema => Schema.Object(
        [
            ("hwnd", Schema.Integer("目标窗口句柄（十进制，来自 cua_windows）")),
            ("title", Schema.String("或者按标题子串匹配（不区分大小写）")),
        ]);

    public bool IsReadOnly => false;

    public bool HasSideEffects => true;

    public ValueTask<ToolResult> ExecuteAsync(ToolContext context, JsonElement args, CancellationToken ct)
    {
        var hwnd = args.GetInt("hwnd", 0);
        var title = args.GetString("title");

        ct.ThrowIfCancellationRequested();

        var target = IntPtr.Zero;
        var matchedTitle = string.Empty;

        if (hwnd != 0)
        {
            target = new IntPtr(hwnd);
        }
        else if (!string.IsNullOrWhiteSpace(title))
        {
            var hit = DesktopNative.ListWindows(100)
                .FirstOrDefault(w => w.Title.Contains(title.Trim(), StringComparison.OrdinalIgnoreCase));

            if (hit.Hwnd == IntPtr.Zero)
            {
                return ValueTask.FromResult(ToolResult.Failure(
                    $"没找到标题含「{title}」的窗口：先用 cua_windows 看完整列表"));
            }

            target = hit.Hwnd;
            matchedTitle = hit.Title;
        }
        else
        {
            return ValueTask.FromResult(ToolResult.Failure("需要 hwnd 或 title 二选一"));
        }

        if (!DesktopNative.TryFocusWindow(target, out var err))
            return ValueTask.FromResult(ToolResult.Failure($"聚焦失败：{err}"));

        var fg = DesktopNative.ForegroundWindow();

        return ValueTask.FromResult(ToolResult.Success(new
        {
            hwnd = target.ToInt64(),
            title = matchedTitle,
            foreground_hwnd = fg.ToInt64(),
            focused = fg == target,
        }));
    }
}
