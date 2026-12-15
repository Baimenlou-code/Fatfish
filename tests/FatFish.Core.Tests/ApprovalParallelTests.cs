using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FatFish.Core.Agent;
using FatFish.Core.Llm;
using FatFish.Core.Safety;
using FatFish.Core.Tools;
using FatFish.Core.Tools.Workspace;
using Xunit;

namespace FatFish.Core.Tests;

/// <summary>
/// 并联审批（2026-12-15）：同一批里多个需要人工确认的动作，
/// 审批请求必须**一起发出**（同时在飞），而不是「执行一个、弹一个」。
/// </summary>
public class ApprovalParallelTests : IDisposable
{
    private readonly string _root;

    public ApprovalParallelTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "fatfish_parappr_" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }

        GC.SuppressFinalize(this);
    }

    // ---------- 桩 ----------

    private sealed class SequenceHandler : HttpMessageHandler
    {
        private readonly Queue<string> _script;

        public SequenceHandler(params string[] responses) => _script = new Queue<string>(responses);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = _script.Count > 0 ? _script.Dequeue() : SseText("（无脚本）");
            var content = new StringContent(body, Encoding.UTF8);
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private static string SseText(string text)
    {
        var json = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new { index = 0, delta = new { content = text }, finish_reason = (string?)null },
            },
        });

        return $"data: {json}\n\ndata: {{\"choices\":[{{\"index\":0,\"delta\":{{}},\"finish_reason\":\"stop\"}}]}}\n\ndata: [DONE]\n\n";
    }

    private static string SseToolCalls(params (string Id, string Name, string Args)[] calls)
    {
        var items = calls.Select((c, i) => new Dictionary<string, object?>
        {
            ["index"] = i,
            ["id"] = c.Id,
            ["type"] = "function",
            ["function"] = new Dictionary<string, object?>
            {
                ["name"] = c.Name,
                ["arguments"] = c.Args,
            },
        }).ToArray();

        var start = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    index = 0,
                    delta = new { tool_calls = items },
                    finish_reason = (string?)null,
                },
            },
        });

        return $"data: {start}\n\ndata: {{\"choices\":[{{\"index\":0,\"delta\":{{}},\"finish_reason\":\"tool_calls\"}}]}}\n\ndata: [DONE]\n\n";
    }

    /// <summary>
    /// 会「等着看有没有第二条同时进来」的观察者。
    /// 若实现是串行的，第一条会一直等到超时（500ms）才放行 —— 峰值只会是 1。
    /// </summary>
    private sealed class ParallelObserver : IAgentObserver
    {
        private int _inFlight;
        private int _peak;
        private int _seq;

        private readonly TaskCompletionSource _bothArrived =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Requests => _seq;

        public int PeakInFlight => _peak;

        public List<string> RequestedTools { get; } = new();

        public List<ToolResult> Results { get; } = new();

        /// <summary>按到达顺序给裁决；null = 全批准。</summary>
        public bool?[]? Decisions { get; set; }

        public void OnToolCallFinished(string toolName, ToolResult result) => Results.Add(result);

        public async ValueTask<bool> RequestApprovalAsync(ApprovalRequest request, CancellationToken ct)
        {
            var idx = Interlocked.Increment(ref _seq) - 1;

            lock (RequestedTools)
                RequestedTools.Add(request.Tool);

            var cur = Interlocked.Increment(ref _inFlight);

            // 记录峰值（CAS 循环，测试里不需要无锁但也没代价）
            while (true)
            {
                var old = Volatile.Read(ref _peak);
                if (cur <= old || Interlocked.CompareExchange(ref _peak, cur, old) == old)
                    break;
            }

            if (cur >= 2)
                _bothArrived.TrySetResult();

            await Task.WhenAny(_bothArrived.Task, Task.Delay(TimeSpan.FromMilliseconds(500), ct))
                .ConfigureAwait(false);

            Interlocked.Decrement(ref _inFlight);

            var decided = Decisions;

            if (decided is null || idx >= decided.Length || decided[idx] is null)
                return true;

            return decided[idx]!.Value;
        }
    }

    private (AgentLoop Loop, ParallelObserver Observer) Build(params string[] script)
    {
        var guard = new PathGuard(_root);
        var tickets = new ReadTicketStore(guard);
        var policy = new ApprovalPolicy(guard);   // 默认 Strict → 每条都要人工确认

        var context = new ToolContext
        {
            Guard = guard,
            Tickets = tickets,
            Approval = policy,
        };

        var registry = new ToolRegistry(new ITool[] { new WsWriteTool() });

        var options = new LlmOptions
        {
            ApiKey = "test",
            BaseUrl = "https://example.invalid",
            Model = "test",
        };

        var llm = new DeepSeekClient(options, new HttpClient(new SequenceHandler(script)));
        var loop = new AgentLoop(llm, registry, context, policy, new AgentOptions { MaxRounds = 2 });

        return (loop, new ParallelObserver());
    }

    // ---------- 用例 ----------

    [Fact]
    public async Task TwoWrites_ApprovalRequestsAreInFlightAtTheSameTime()
    {
        var (loop, observer) = Build(
            SseToolCalls(
                ("c1", "ws_write", """{"path":"a.txt","content":"A"}"""),
                ("c2", "ws_write", """{"path":"b.txt","content":"B"}""")),
            SseText("完成。"));

        await loop.RunAsync("写两个文件", observer);

        Assert.Equal(2, observer.Requests);
        Assert.True(observer.PeakInFlight >= 2,
            $"两条审批应同时在等待（观测到峰值 {observer.PeakInFlight}）—— 失败说明还在串行等");

        Assert.True(File.Exists(Path.Combine(_root, "a.txt")));
        Assert.True(File.Exists(Path.Combine(_root, "b.txt")));
        Assert.Equal(2, observer.Results.Count);
    }

    [Fact]
    public async Task MixedDecisions_ApprovedExecutes_DeniedDoesNot_AndGetsRejectionMessage()
    {
        var (loop, observer) = Build(
            SseToolCalls(
                ("c1", "ws_write", """{"path":"a.txt","content":"A"}"""),
                ("c2", "ws_write", """{"path":"b.txt","content":"B"}""")),
            SseText("完成。"));

        // 第一条批准、第二条拒绝（按到达顺序）
        observer.Decisions = new bool?[] { true, false };

        await loop.RunAsync("写两个文件", observer);

        Assert.True(File.Exists(Path.Combine(_root, "a.txt")));
        Assert.False(File.Exists(Path.Combine(_root, "b.txt")));

        // 被拒绝的那条必须拿到「用户拒绝」的回填（协议要求每个 tool_call 都有 tool 消息）
        var deniedMsg = loop.History.First(m => m.Role == "tool" && m.ToolCallId == "c2");
        Assert.Contains("用户拒绝执行此操作", deniedMsg.Content);

        // 被拒绝不算执行过工具：只有 a.txt 那一次有结果
        Assert.Single(observer.Results);
    }
}
