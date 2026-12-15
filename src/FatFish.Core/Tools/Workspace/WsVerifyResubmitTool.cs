using System.Text.Json;

namespace FatFish.Core.Tools.Workspace;

/// <summary>
/// ws_verify_resubmit —— 「报送上次审批人」（2026-12-15）。
///
/// <para>
/// 被双人核验的审查员打回之后，执行者可以**显式选择**：
/// 把修改后的这一批重新报给**上一次驳回它的同一位审查员**，
/// 并把「上次送审材料全文 + 它自己当时的裁决/要求 + 本次送审内容」一起递过去，
/// 让它核对上次的要求是否已被满足（<see cref="VerifyOutcome.PromptText"/> 与
/// <c>AgentLoop.VerifyBatchAsync</c> 里的 <c>PriorSubmission</c> / <c>PriorVerdict</c>）。
/// </para>
///
/// <para>★ 为什么是「工具」而不是自动附上：
/// 要不要让同一位审查员复核，是执行者的策略选择 ——
/// 若它换了完全不同的方案，让不知情的审查员从头审反而更干净；
/// 所以做成一个可选的标记调用，而不是无条件记忆。
/// </para>
///
/// <para>★ 本工具本身不执行任何动作，也不进核验动作清单：真实的「附上次材料」效果
/// 由 <c>AgentLoop.VerifyBatchAsync</c> 在拼送审材料时按本批里有没有这个标记决定；
/// 执行段则按「有没有可报送的上次驳回」把成功/失败如实回给模型。
/// IsReadOnly = true、HasSideEffects = false（同 ws_forget：只改本会话的核验状态）。
/// </para>
/// </summary>
public sealed class WsVerifyResubmitTool : ITool
{
    /// <summary>工具名。AgentLoop 的送审与执行两处都按这个名字认它。</summary>
    public const string ToolName = "ws_verify_resubmit";

    public string Name => ToolName;

    public string Description =>
        "【报送上次审批人】被审查员（双人核验）打回之后，用它在下一批里选择：把修改后的动作重新报给" +
        "上一次驳回你的同一位审查员。它会同时收到「上次送审全文 + 它自己上次的裁决/要求 + 本次送审内容」" +
        "（可附 note 说明改了什么），便于核对上次的要求是否已满足。" +
        "用法：在你要重新提交的那批动作的同一批 tool_calls 里一起调用（例如 [ws_verify_resubmit, ws_write ...]）。" +
        "它本身不是待核验动作；只在审查员打回之后的下一批里有效，没有上次驳回记录会报失败；" +
        "同一用户输入内可多次使用（每次都以最近一次驳回为准）。只读、无需审批。";

    public JsonElement ParametersSchema => Schema.Object(
        [("note", Schema.String("给审查员看的说明：这次你改了什么、怎么回应了它上次的要求（可选，但强烈建议写）"))]);

    public bool IsReadOnly => true;

    public bool HasSideEffects => false;

    public ValueTask<ToolResult> ExecuteAsync(ToolContext context, JsonElement args, CancellationToken ct)
    {
        // 正常情况下 AgentLoop 会拦截本工具、按「本轮有没有可报送的上次驳回」给结果。
        // 直接被执行到（例如单测里单独调）时给一句中性答复，不假装已生效。
        var note = args.GetString("note");

        return ValueTask.FromResult(ToolResult.Success(
            new
            {
                resubmit_to_last_reviewer = true,
                note = string.IsNullOrWhiteSpace(note) ? null : note,
            },
            notice: "已请求把本批报送给上一次驳回的审查员（附上次送审全文与其反馈）。"));
    }
}
