using System.Text.Json;

namespace FatFish.Core.Tools.Desktop;

/// <summary>
/// cua_keyboard —— 模拟键盘输入（Computer Use 的手，2026-12-15）。
///
/// <para>
/// 有副作用，与 cua_mouse 同档：登记在 <c>HighRiskTools</c> + <c>NeverAutoApprove</c>。
/// </para>
///
/// <para>
/// 三种动作：
///   type  = 把 text 逐字打进去（SendInput KEYEVENTF_UNICODE，短文本）；
///   paste = 写剪贴板 + Ctrl+V（长文本 / 不认 Unicode 输入的应用 / 自绘窗口 —— 2026-12-15 从开源实现学来的做法；
///           会覆盖用户当前剪贴板）；
///   key   = 按一个键或组合键，keys 形如 "enter" / "ctrl+c" / "alt+tab" / "ctrl+shift+esc" / "f5"。
/// 注意：键盘事件发给**当前前台窗口**——先确认目标窗口在前台（必要时 cua_mouse 点一下它）。
/// </para>
/// </summary>
public sealed class CuaKeyboardTool : ITool
{
    public const string ToolName = "cua_keyboard";

    /// <summary>一次 type 的字符上限：太长会卡住几十秒（逐字 5ms），也不像正常输入。</summary>
    private const int MaxTextChars = 4000;

    /// <summary>一次 paste 的字符上限（经剪贴板，没有逐字延迟，可以给得更大）。</summary>
    private const int MaxPasteChars = 20000;

    public string Name => ToolName;

    public string Description =>
        "模拟键盘（发给当前前台窗口 —— 先确认目标窗口在前台，必要时用 cua_mouse 点一下它）。" +
        "action=type：把 text 逐字打进去（SendInput Unicode，适合短文本）；" +
        "action=paste：把 text 写进剪贴板再 Ctrl+V（长文本 / 某些不认 Unicode 输入的应用用这个；会覆盖剪贴板）；" +
        "action=key：按一个键或组合键，keys 形如 \"enter\" / \"ctrl+c\" / \"alt+tab\" / \"ctrl+shift+esc\" / \"f5\" / \"ctrl+shift+s\"。" +
        "有副作用、要审批、永不给一键放行。打完建议 cua_screenshot 确认结果。";

    public JsonElement ParametersSchema => Schema.Object(
        [
            ("action", Schema.String("动作", new[] { "type", "key", "paste" })),
            ("text", Schema.String("action=type/paste 时的文字（type 最多 4000 字符；paste 最多 20000；\\n 回车、\\t 制表）")),
            ("keys", Schema.String("action=key 时的按键或组合键，例如 \"enter\" / \"ctrl+c\" / \"alt+tab\"")),
        ],
        "action");

    public bool IsReadOnly => false;

    public bool HasSideEffects => true;

    public ValueTask<ToolResult> ExecuteAsync(ToolContext context, JsonElement args, CancellationToken ct)
    {
        var action = (args.GetString("action") ?? string.Empty).Trim().ToLowerInvariant();

        ct.ThrowIfCancellationRequested();

        switch (action)
        {
            case "type":
            {
                var text = args.GetString("text");

                if (string.IsNullOrEmpty(text))
                    return ValueTask.FromResult(ToolResult.Failure("action=type 需要非空的 text"));

                if (text.Length > MaxTextChars)
                    return ValueTask.FromResult(ToolResult.Failure(
                        $"text 太长（{text.Length} 字符，上限 {MaxTextChars}）：改用 action=paste（剪贴板粘贴，上限 {MaxPasteChars}）"));

                var sent = DesktopNative.TypeText(text);

                if (sent == 0)
                    return ValueTask.FromResult(ToolResult.Failure("一个字符都没打进去（SendInput 被拒绝，可能桌面已锁）"));

                return ValueTask.FromResult(ToolResult.Success(new
                {
                    action = "type",
                    typed_chars = sent,
                    requested_chars = text.Length,
                    notice = sent < text.Length ? "只打出去了一部分（中途被中断）" : null,
                }));
            }

            case "paste":
            {
                var text = args.GetString("text");

                if (string.IsNullOrEmpty(text))
                    return ValueTask.FromResult(ToolResult.Failure("action=paste 需要非空的 text"));

                if (text.Length > MaxPasteChars)
                    return ValueTask.FromResult(ToolResult.Failure(
                        $"text 太长（{text.Length} 字符，上限 {MaxPasteChars}）"));

                if (!DesktopNative.TrySetClipboardText(text))
                    return ValueTask.FromResult(ToolResult.Failure("写剪贴板失败（被别的程序占着？稍后重试）"));

                if (!DesktopNative.TryPressCombo("ctrl+v", out var pasteErr))
                    return ValueTask.FromResult(ToolResult.Failure($"已写入剪贴板，但 Ctrl+V 失败：{pasteErr}"));

                return ValueTask.FromResult(ToolResult.Success(new
                {
                    action = "paste",
                    chars = text.Length,
                    notice = "已把文字写进剪贴板并 Ctrl+V（会覆盖你原来的剪贴板内容）",
                }));
            }

            case "key":
            {
                var keys = args.GetString("keys");

                if (string.IsNullOrWhiteSpace(keys))
                    return ValueTask.FromResult(ToolResult.Failure("action=key 需要 keys，例如 \"enter\" 或 \"ctrl+c\""));

                if (!DesktopNative.TryPressCombo(keys, out var err))
                    return ValueTask.FromResult(ToolResult.Failure($"按键失败：{err}"));

                return ValueTask.FromResult(ToolResult.Success(new { action = "key", keys }));
            }

            default:
                return ValueTask.FromResult(ToolResult.Failure("action 只支持 type / key / paste"));
        }
    }
}
