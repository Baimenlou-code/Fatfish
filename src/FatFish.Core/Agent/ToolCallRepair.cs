using FatFish.Core.Llm;

namespace FatFish.Core.Agent;

/// <summary>
/// 历史自检：把「assistant 带 tool_calls、但后面的 tool 消息没补齐」的半截记录补全。
/// </summary>
/// <remarks>
/// ★ 为什么必须有它（2026-11-27 用户报障）：
///   协议规定 assistant(tool_calls) 之后必须紧跟每个 <c>tool_call_id</c> 对应的 tool 消息。
///   而 <see cref="AgentLoop"/> 的执行顺序是：
///       assistant 入库 → 送审 → 人工报批 → 执行工具 → 逐个回填 tool 消息
///   用户在这条链的**中间**按停止（或送审/报批抛异常、批里第 2 个动作崩了），
///   那批 tool 消息就永远补不上。此后**每一次**请求都被服务端顶回来：
///       "An assistant message with 'tool_calls' must be followed by tool messages
///        responding to each 'tool_call_id'. (insufficient tool messages following tool_calls message)"
///   表现为「按了停止之后，无论说什么都报 400」—— 用户会以为是程序坏了，其实是历史脏了。
///
/// ★ 为什么是「补」而不是「删」：
///   删掉那条 assistant 会连它说的正文一起丢（模型上一轮的分析往往还有用），
///   而且在流式输出已经打到界面上的情况下，删历史会让界面与会话文件不一致。
///   补一条「这次没执行」的 tool 结果，既满足协议，也如实告诉模型「那个动作没发生」——
///   否则模型会以为工具真的跑过了，下一轮基于错误事实继续干。
///
/// ★ 幂等：对已经合法的历史调用返回 0，不产生任何改动。所以可以放心地在多个入口重复调用。
/// </remarks>
public static class ToolCallRepair
{
    /// <summary>补出来的 tool 消息正文（必须是字符串：协议要求 tool 的 content 是文本）。</summary>
    public const string InterruptedNote =
        "{\"ok\":false,\"error\":\"这次工具调用没有执行完（上一轮被中断：用户停止 / 出错 / 核验中断），结果不可用。\"}";

    /// <summary>补齐历史里所有「缺答复」的 tool_calls。</summary>
    /// <param name="history">就地修改。</param>
    /// <returns>补了多少条 tool 消息（0 = 本来就没问题）。</returns>
    public static int Repair(IList<ChatMessage> history) => Repair(history, InterruptedNote);

    /// <summary>补齐历史，并指定补出来的正文（测试用）。</summary>
    public static int Repair(IList<ChatMessage> history, string content)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(content);

        var repaired = 0;

        for (var i = 0; i < history.Count; i++)
        {
            var message = history[i];

            if (message.Role != "assistant" || message.ToolCalls is not { Count: > 0 } calls)
                continue;

            // 紧跟在后面的那串 tool 消息里，已经答复了哪些 id
            var answered = new HashSet<string>(StringComparer.Ordinal);

            for (var j = i + 1; j < history.Count && history[j].Role == "tool"; j++)
            {
                if (history[j].ToolCallId is { } id)
                    answered.Add(id);
            }

            // 插入点 = 「紧跟的那串 tool 消息」的末尾：
            //   既不能插到最后一条 tool 之前（会打乱配对顺序），
            //   也不能插到后面的 user 之后（那样 tool 就不再紧跟 tool_calls 了）。
            var insertAt = i + 1;

            while (insertAt < history.Count && history[insertAt].Role == "tool")
                insertAt++;

            foreach (var call in calls)
            {
                if (!answered.Add(call.Id))
                    continue;

                history.Insert(insertAt++, ChatMessage.ToolResult(call.Id, content));
                repaired++;
            }

            // 插进来的 tool 消息不会让循环漏看后面的 assistant：i 继续往后走，
            // 新增的条目角色是 tool，会被上面的 role 判断跳过。
        }

        return repaired;
    }

    /// <summary>
    /// 检查历史是否合法（只读，给测试与诊断用）。
    /// </summary>
    /// <returns>问题描述；合法时返回 null。</returns>
    public static string? FindProblem(IReadOnlyList<ChatMessage> history)
    {
        ArgumentNullException.ThrowIfNull(history);

        for (var i = 0; i < history.Count; i++)
        {
            var message = history[i];

            if (message.Role != "assistant" || message.ToolCalls is not { Count: > 0 } calls)
                continue;

            var answered = new HashSet<string>(StringComparer.Ordinal);

            for (var j = i + 1; j < history.Count && history[j].Role == "tool"; j++)
            {
                if (history[j].ToolCallId is { } id)
                    answered.Add(id);
            }

            foreach (var call in calls)
            {
                if (!answered.Contains(call.Id))
                    return $"第 {i} 条 assistant 的 tool_call \"{call.Id}\"（{call.Name}）缺少对应的 tool 消息";
            }
        }

        return null;
    }
}
