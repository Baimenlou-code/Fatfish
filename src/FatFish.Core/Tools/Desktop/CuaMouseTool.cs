using System.Text.Json;

namespace FatFish.Core.Tools.Desktop;

/// <summary>
/// cua_mouse —— 移动 / 点击 / 滚轮（Computer Use 的手，2026-12-15）。
///
/// <para>
/// 有副作用（操作用户真实桌面），登记在 <c>ApprovalPolicy.HighRiskTools</c> 与
/// <c>NeverAutoApprove</c>：读免批档下要人点头；且永远不给一键放行（与 ws_run_cmd 同档）。
/// </para>
///
/// <para>
/// 定位两种方式：
///   · x / y  = 桌面绝对像素（与 cua_screenshot 的 virtual_screen 同一坐标系）；
///   · ref    = cua_snapshot 的控件编号（如 "#12"）—— 用快照里该控件的 center，比算像素稳
///              （2026-12-15 学 dsh-computer-use-mcp「按 ref 点」的做法）。
/// 移动用 SetCursorPos，按键用 SendInput（比老 mouse_event 可靠，能感知真实输入栈）。
/// </para>
/// </summary>
public sealed class CuaMouseTool : ITool
{
    public const string ToolName = "cua_mouse";

    public string Name => ToolName;

    public string Description =>
        "操作鼠标。定位：x / y（桌面绝对坐标，按 cua_screenshot 的公式 x = origin_x + u / scale）" +
        "**或者** ref（cua_snapshot 的控件编号，如 \"#12\"，用它给的 center —— 优先用 ref，稳）。" +
        "action：move=移到；click=左键点一下；double_click=双击；right_click=右键；middle_click=中键；" +
        "scroll=滚轮（amount 正数向上、负数向下，1=一格 120）。" +
        "这是真实操作用户的电脑，点下去就生效；**动完立刻 cua_screenshot（或 cua_snapshot）确认结果**（别假设点中了）。";

    public JsonElement ParametersSchema => Schema.Object(
        [
            ("action", Schema.String("动作", new[] { "move", "click", "double_click", "right_click", "middle_click", "scroll" })),
            ("x", Schema.Integer("目标 x（桌面绝对像素）")),
            ("y", Schema.Integer("目标 y（桌面绝对像素）")),
            ("ref", Schema.String("可选：cua_snapshot 的控件编号（如 \"#12\"）—— 代替 x/y，用它给的 center 坐标")),
            ("snapshot", Schema.String("可选：cua_snapshot 返回的 snapshot id（默认用最近一次）")),
            ("amount", Schema.Integer("scroll 的格数（正=向上，负=向下），默认 3", -50, 50)),
        ],
        "action");

    public bool IsReadOnly => false;

    public bool HasSideEffects => true;

    public ValueTask<ToolResult> ExecuteAsync(ToolContext context, JsonElement args, CancellationToken ct)
    {
        var action = (args.GetString("action") ?? string.Empty).Trim().ToLowerInvariant();
        var x = args.GetInt("x", int.MinValue);
        var y = args.GetInt("y", int.MinValue);
        var amount = Math.Clamp(args.GetInt("amount", 3), -50, 50);
        var reference = args.GetString("ref");
        var snapshotId = args.GetString("snapshot");

        if (action is not ("move" or "click" or "double_click" or "right_click" or "middle_click" or "scroll"))
        {
            return ValueTask.FromResult(ToolResult.Failure(
                "action 只支持 move / click / double_click / right_click / middle_click / scroll"));
        }

        var viaRef = false;
        var refDesc = string.Empty;
        var usedSnapshot = string.Empty;

        if (!string.IsNullOrWhiteSpace(reference))
        {
            if (!CuaSnapshotRegistry.TryResolve(snapshotId, reference, out x, out y, out refDesc, out var refErr))
                return Fail(refErr);

            viaRef = true;
            usedSnapshot = snapshotId is { Length: > 0 } ? snapshotId : CuaSnapshotRegistry.LastSnapshotId;
        }

        if (x == int.MinValue || y == int.MinValue)
        {
            return ValueTask.FromResult(ToolResult.Failure(
                "缺少 x / y（也没给 ref）：目标点的桌面绝对像素坐标 —— 先 cua_screenshot（算坐标）或 cua_snapshot（拿 ref）"));
        }

        var vs = DesktopNative.VirtualScreen();

        if (x < vs.X || x >= vs.X + vs.Width || y < vs.Y || y >= vs.Y + vs.Height)
        {
            return ValueTask.FromResult(ToolResult.Failure(
                $"({x},{y}) 在虚拟屏幕之外（范围 x {vs.X}..{vs.X + vs.Width - 1}，y {vs.Y}..{vs.Y + vs.Height - 1}）"));
        }

        ct.ThrowIfCancellationRequested();

        if (!DesktopNative.MoveCursor(x, y))
            return ValueTask.FromResult(ToolResult.Failure($"鼠标移不到 ({x},{y})（SetCursorPos 失败）"));

        Thread.Sleep(30); // 给目标窗口一点反应时间（hover / tooltip）

        switch (action)
        {
            case "move":
                break;

            case "click":
                if (!DesktopNative.Click()) return Fail("左键点击失败（SendInput 被拒绝，可能桌面已锁）");
                break;

            case "double_click":
                if (!DesktopNative.Click(count: 2)) return Fail("双击失败（SendInput 被拒绝）");
                break;

            case "right_click":
                if (!DesktopNative.Click(right: true)) return Fail("右键失败（SendInput 被拒绝）");
                break;

            case "middle_click":
                if (!DesktopNative.Click(middle: true)) return Fail("中键失败（SendInput 被拒绝）");
                break;

            case "scroll":
                if (amount == 0) return Fail("amount 不能为 0");
                if (!DesktopNative.Scroll(amount * 120)) return Fail("滚轮失败（SendInput 被拒绝）");
                break;
        }

        return ValueTask.FromResult(ToolResult.Success(new
        {
            action,
            x,
            y,
            ref_used = viaRef ? reference : null,
            snapshot = viaRef ? usedSnapshot : null,
            ref_target = viaRef ? refDesc : null,
            amount = action == "scroll" ? amount : 0,
            virtual_screen = new { x = vs.X, y = vs.Y, width = vs.Width, height = vs.Height },
        }));
    }

    private static ValueTask<ToolResult> Fail(string error)
        => ValueTask.FromResult(ToolResult.Failure(error));
}
