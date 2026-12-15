using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using FatFish.Core.Agent;
using FatFish.Core.Llm;
using Xunit;

namespace FatFish.Core.Tests;

/// <summary>
/// 「中断后历史脏了」的修复测试。
/// </summary>
/// <remarks>
/// 这些用例锁的是用户实际报上来的那个 400：
///   "An assistant message with 'tool_calls' must be followed by tool messages
///    responding to each 'tool_call_id'. (insufficient tool messages following tool_calls message)"
/// 触发路径：按下停止时，assistant(tool_calls) 已经写进历史，tool 结果还没回填。
/// 修复的硬要求有三条：① 每个 id 都要有答复；② 补的必须是「这次没执行」而不是假装成功；
/// ③ 幂等（多个入口会重复调用，重复补会让 tool 消息越堆越多）。
/// </remarks>
public sealed class ToolCallRepairTests
{
    private static ToolCall Call(string id, string name = "ws_read")
        => new() { Id = id, Name = name };

    private static List<ChatMessage> Dangling(params ToolCall[] calls)
        =>
        [
            ChatMessage.System("sys"),
            ChatMessage.User("帮我看看"),
            ChatMessage.Assistant(null, calls),
        ];

    [Fact]
    public void Repair_AddsMissingToolMessages_AndHistoryBecomesValid()
    {
        var history = Dangling(Call("c1"), Call("c2"));

        var repaired = ToolCallRepair.Repair(history);

        Assert.Equal(2, repaired);
        Assert.Equal(5, history.Count);
        Assert.Equal("tool", history[3].Role);
        Assert.Equal("c1", history[3].ToolCallId);
        Assert.Equal("c2", history[4].ToolCallId);
        Assert.Null(ToolCallRepair.FindProblem(history));
    }

    [Fact]
    public void Repair_CompleteHistory_IsUntouched()
    {
        var history = Dangling(Call("c1"));
        history.Add(ChatMessage.ToolResult("c1", "{\"ok\":true}"));

        var repaired = ToolCallRepair.Repair(history);

        Assert.Equal(0, repaired);
        Assert.Equal(4, history.Count);
    }

    [Fact]
    public void Repair_FillsOnlyTheMissingOne()
    {
        var history = Dangling(Call("c1"), Call("c2"));
        history.Add(ChatMessage.ToolResult("c1", "{\"ok\":true}"));

        var repaired = ToolCallRepair.Repair(history);

        Assert.Equal(1, repaired);
        Assert.Single(history, m => m.ToolCallId == "c2");
        Assert.Single(history, m => m.ToolCallId == "c1");   // 原来那条没被重复补
        Assert.Null(ToolCallRepair.FindProblem(history));
    }

    [Fact]
    public void Repair_InsertsBeforeFollowingUserMessage()
    {
        // 用户按停止后又说了话：tool 消息必须补在 user 之前，否则仍然「tool 没紧跟 tool_calls」
        var history = Dangling(Call("c1"));
        history.Add(ChatMessage.User("那算了，先别动"));

        ToolCallRepair.Repair(history);

        Assert.Equal("tool", history[3].Role);
        Assert.Equal("c1", history[3].ToolCallId);
        Assert.Equal("user", history[4].Role);
        Assert.Null(ToolCallRepair.FindProblem(history));
    }

    [Fact]
    public void Repair_IsIdempotent()
    {
        var history = Dangling(Call("c1"), Call("c2"));

        Assert.Equal(2, ToolCallRepair.Repair(history));
        Assert.Equal(0, ToolCallRepair.Repair(history));
        Assert.Equal(0, ToolCallRepair.Repair(history));
        Assert.Equal(5, history.Count);
    }

    [Fact]
    public void Repair_HandlesMultipleDanglingAssistants()
    {
        var history = new List<ChatMessage>
        {
            ChatMessage.System("sys"),
            ChatMessage.User("第一轮"),
            ChatMessage.Assistant(null, [Call("a1")]),
            ChatMessage.User("第二轮"),
            ChatMessage.Assistant(null, [Call("b1"), Call("b2")]),
        };

        var repaired = ToolCallRepair.Repair(history);

        Assert.Equal(3, repaired);
        Assert.Null(ToolCallRepair.FindProblem(history));
        Assert.Equal("a1", history[3].ToolCallId);      // 紧跟第一条 assistant
        Assert.Equal("b1", history[6].ToolCallId);      // 紧跟第二条 assistant
        Assert.Equal("b2", history[7].ToolCallId);
    }

    [Fact]
    public void Repair_NoteIsMachineReadableAndSaysNotExecuted()
    {
        var history = Dangling(Call("c1"));

        ToolCallRepair.Repair(history);

        var content = history[3].Content!;
        using var doc = JsonDocument.Parse(content);

        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("没有执行完", doc.RootElement.GetProperty("error").GetString()!);
    }

    [Fact]
    public void FindProblem_ReportsTheDanglingCallId()
    {
        var problem = ToolCallRepair.FindProblem(Dangling(Call("call-abc", "ws_write")));

        Assert.NotNull(problem);
        Assert.Contains("call-abc", problem);
        Assert.Contains("ws_write", problem);
    }

    [Fact]
    public void FindProblem_AcceptsPlainConversation()
    {
        var history = new List<ChatMessage>
        {
            ChatMessage.System("sys"),
            ChatMessage.User("你好"),
            ChatMessage.Assistant("你好，有什么要做的？"),
        };

        Assert.Null(ToolCallRepair.FindProblem(history));
    }
}
