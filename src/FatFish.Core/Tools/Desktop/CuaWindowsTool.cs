using System.Text.Json;

namespace FatFish.Core.Tools.Desktop;

/// <summary>
/// cua_windows —— 列出顶层窗口（只读，2026-12-15）。
/// 配合 cua_snapshot（按 hwnd 取控件树）/ cua_focus（激活）用。
/// </summary>
public sealed class CuaWindowsTool : ITool
{
    public const string ToolName = "cua_windows";

    public string Name => ToolName;

    public string Description =>
        "列出当前打开的顶层窗口（Z 序，从上到下）：hwnd、标题、进程名、pid、矩形、是否前台、是否最小化。" +
        "拿到 hwnd 之后：cua_snapshot(hwnd=...) 取控件树，或 cua_focus(hwnd=...) 激活到前台。" +
        "只读、不落盘、不需要审批。";

    public JsonElement ParametersSchema => Schema.Object(
        [
            ("max", Schema.Integer("最多返回几个窗口（默认 30，上限 100）", 1, 100)),
        ]);

    public bool IsReadOnly => true;

    public bool HasSideEffects => false;

    /// <summary>同批可并发执行：只读 EnumWindows 列表，不碰任何共享状态（不写 SnapshotRegistry）。</summary>
    public bool ParallelSafe => true;

    public ValueTask<ToolResult> ExecuteAsync(ToolContext context, JsonElement args, CancellationToken ct)
    {
        var max = Math.Clamp(args.GetInt("max", 30), 1, 100);

        ct.ThrowIfCancellationRequested();

        var fg = DesktopNative.ForegroundWindow();
        var windows = DesktopNative.ListWindows(max).Select(w => new
        {
            hwnd = w.Hwnd.ToInt64(),
            title = w.Title,
            process = w.Process,
            pid = w.Pid,
            rect = new { x = w.X, y = w.Y, width = w.Width, height = w.Height },
            foreground = w.Foreground,
            minimized = w.Minimized,
        }).ToList();

        return ValueTask.FromResult(ToolResult.Success(new
        {
            count = windows.Count,
            foreground_hwnd = fg.ToInt64(),
            windows,
        }));
    }
}
