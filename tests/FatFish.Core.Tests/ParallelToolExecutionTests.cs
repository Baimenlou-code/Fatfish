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
/// 工具并发执行（2026-12-15）：
///   · 声明 ParallelSafe 的只读工具在同一批里同时执行；
///   · 写/执行工具仍串行，并且要等前面的并发组跑完（同批「先读后写」不乱序）；
///   · tool 消息仍按 tool_calls 原顺序进 history。
/// </summary>
public class ParallelToolExecutionTests : IDisposable
{
    private readonly string _root;

    public ParallelToolExecutionTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "fatfish_partool_" + Guid.NewGuid().ToString("N")[..12]);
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

    // ---------- HTTP 桩 ----------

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

    private sealed class SilentObserver : IAgentObserver { }

    // ---------- 测试用工具 ----------

    private sealed class SyncState
    {
        public int Started;

        /// <summary>两个「互相等待」的并发工具都进到 ExecuteAsync 后才放行。</summary>
        public readonly TaskCompletionSource BothStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly object _gate = new();
        private readonly List<string> _order = new();

        public void Add(string s)
        {
            lock (_gate)
                _order.Add(s);
        }

        public List<string> Order
        {
            get
            {
                lock (_gate)
                    return new List<string>(_order);
            }
        }
    }

    /// <summary>只读、声明 ParallelSafe 的慢工具。waitForPeer=true 时会等第二个并发工具的 start。</summary>
    private sealed class SlowParallelTool : ITool
    {
        private readonly SyncState _state;
        private readonly bool _waitForPeer;
        private readonly int _delayMs;

        public SlowParallelTool(string name, SyncState state, bool waitForPeer, int delayMs = 0)
        {
            Name = name;
            _state = state;
            _waitForPeer = waitForPeer;
            _delayMs = delayMs;
        }

        public string Name { get; }

        public string Description => "测试用：并行安全慢工具";

        public JsonElement ParametersSchema => Schema.Object([]);

        public bool IsReadOnly => true;

        public bool HasSideEffects => false;

        public bool ParallelSafe => true;

        public async ValueTask<ToolResult> ExecuteAsync(ToolContext context, JsonElement args, CancellationToken ct)
        {
            var n = Interlocked.Increment(ref _state.Started);
            _state.Add($"{Name}-start");

            if (_waitForPeer)
            {
                if (n >= 2)
                    _state.BothStarted.TrySetResult();

                // 若实现是串行的：第一个会在此等 5 秒超时 → TimeoutException → 结果失败。
                await _state.BothStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
            else if (_delayMs > 0)
            {
                await Task.Delay(_delayMs, ct).ConfigureAwait(false);
            }

            _state.Add($"{Name}-end");
            return ToolResult.Success(new { name = Name });
        }
    }

    /// <summary>带副作用的「写」工具（不声明 ParallelSafe → 默认串行）。</summary>
    private sealed class FakeWriteTool : ITool
    {
        private readonly SyncState _state;

        public FakeWriteTool(string name, SyncState state)
        {
            Name = name;
            _state = state;
        }

        public string Name { get; }

        public string Description => "测试用：写工具";

        public JsonElement ParametersSchema => Schema.Object([]);

        public bool IsReadOnly => false;

        public bool HasSideEffects => true;

        public ValueTask<ToolResult> ExecuteAsync(ToolContext context, JsonElement args, CancellationToken ct)
        {
            _state.Add($"{Name}-run");
            return ValueTask.FromResult(ToolResult.Success(new { wrote = true }));
        }
    }

    // ---------- 装配 ----------

    private AgentLoop Build(ITool[] tools, params string[] script)
    {
        var guard = new PathGuard(_root);
        var policy = new ApprovalPolicy(guard) { Level = ApprovalLevel.ReadFree };

        var context = new ToolContext
        {
            Guard = guard,
            Tickets = new ReadTicketStore(guard),
            Approval = policy,
        };

        var registry = new ToolRegistry(tools);
        var llm = new DeepSeekClient(
            new LlmOptions { ApiKey = "k", BaseUrl = "https://example.invalid", Model = "test" },
            new HttpClient(new SequenceHandler(script)));

        return new AgentLoop(llm, registry, context, policy, new AgentOptions { MaxRounds = 3 });
    }

    // ---------- 用例 ----------

    [Fact]
    public async Task ParallelSafeTools_ExecuteConcurrently_AndMessagesKeepOrder()
    {
        var state = new SyncState();

        var tools = new ITool[]
        {
            new SlowParallelTool("ws_fake_par_a", state, waitForPeer: true),
            new SlowParallelTool("ws_fake_par_b", state, waitForPeer: true),
        };

        var loop = Build(tools,
            SseToolCalls(
                ("c1", "ws_fake_par_a", "{}"),
                ("c2", "ws_fake_par_b", "{}")),
            SseText("done"));

        await loop.RunAsync("并发跑两个只读工具", new SilentObserver());

        // 并发证据：两个工具都在对方结束前就启动了（串行实现会 5 秒超时并失败）
        Assert.True(state.BothStarted.Task.IsCompleted,
            "两个 ParallelSafe 工具应当同时在执行（串行实现会超时）");

        var toolMsgs = loop.History.Where(m => m.Role == "tool").ToList();
        Assert.Equal(2, toolMsgs.Count);

        // 消息顺序仍按 tool_calls 原顺序（协议要求）
        Assert.Equal(new[] { "c1", "c2" }, toolMsgs.Select(m => m.ToolCallId).ToArray());

        // 两个都成功（串行的话会 TimeoutException → ok:false）
        Assert.All(toolMsgs, m => Assert.Contains("\"ok\":true", m.Content));
    }

    [Fact]
    public async Task SideEffectTool_WaitsForPrecedingParallelGroup()
    {
        var state = new SyncState();

        var tools = new ITool[]
        {
            new SlowParallelTool("ws_fake_slow", state, waitForPeer: false, delayMs: 120),
            new FakeWriteTool("ws_fake_write", state),
        };

        var loop = Build(tools,
            SseToolCalls(
                ("c1", "ws_fake_slow", "{}"),
                ("c2", "ws_fake_write", "{}")),
            SseText("done"));

        await loop.RunAsync("先读后写", new SilentObserver());

        var order = state.Order;

        // 写工具必须在并发的只读工具**结束之后**才跑（否则「先读后写」会被乱序）
        var slowEnd = order.IndexOf("ws_fake_slow-end");
        var writeRun = order.IndexOf("ws_fake_write-run");

        Assert.True(slowEnd >= 0 && writeRun >= 0, "记录顺序：" + string.Join(", ", order));
        Assert.True(slowEnd < writeRun, "写工具不应先于并发的读工具结束：" + string.Join(", ", order));

        // 消息顺序仍是 c1 → c2
        var ids = loop.History.Where(m => m.Role == "tool").Select(m => m.ToolCallId).ToArray();
        Assert.Equal(new[] { "c1", "c2" }, ids);
    }

    [Fact]
    public void BuiltinReadOnlyTools_DeclaredParallelSafe_WriteToolsNot()
    {
        ITool read = new WsReadTool();
        ITool list = new WsListTool();
        ITool search = new WsSearchTool();
        ITool where = new WsWhereTool();
        ITool view = new WsViewImageTool();

        Assert.True(read.ParallelSafe);
        Assert.True(list.ParallelSafe);
        Assert.True(search.ParallelSafe);
        Assert.True(where.ParallelSafe);
        Assert.True(view.ParallelSafe);

        // 并联化二期（2026-12-15）：联网 / 后台任务查看 / 插件查询 / 车间清单 / 窗口列表 / 截屏
        // 同样是只读且线程安全的，同批可并发。
        ITool webSearch = new FatFish.Core.Tools.Web.WebSearchTool();
        ITool webFetch = new FatFish.Core.Tools.Web.WebFetchTool();
        ITool balance = new FatFish.Core.Tools.Web.NetBalanceTool();
        ITool bgList = new WsBgListTool();
        ITool bgTail = new WsBgTailTool();
        ITool pluginList = new WsPluginListTool();
        ITool pluginInfo = new WsPluginInfoTool();
        ITool siteList = new WsSiteListTool();
        ITool cuaWindows = new FatFish.Core.Tools.Desktop.CuaWindowsTool();
        ITool cuaShot = new FatFish.Core.Tools.Desktop.CuaScreenshotTool();

        Assert.True(webSearch.ParallelSafe && webSearch.IsReadOnly);
        Assert.True(webFetch.ParallelSafe && webFetch.IsReadOnly);
        Assert.True(balance.ParallelSafe && balance.IsReadOnly);
        Assert.True(bgList.ParallelSafe && bgList.IsReadOnly);
        Assert.True(bgTail.ParallelSafe && bgTail.IsReadOnly);
        Assert.True(pluginList.ParallelSafe && pluginList.IsReadOnly);
        Assert.True(pluginInfo.ParallelSafe && pluginInfo.IsReadOnly);
        Assert.True(siteList.ParallelSafe && siteList.IsReadOnly);
        Assert.True(cuaWindows.ParallelSafe && cuaWindows.IsReadOnly);
        Assert.True(cuaShot.ParallelSafe && cuaShot.IsReadOnly);

        // 有副作用 / 会改共享状态的仍然串行
        ITool cuaMouse = new FatFish.Core.Tools.Desktop.CuaMouseTool();
        ITool cuaFocus = new FatFish.Core.Tools.Desktop.CuaFocusTool();
        ITool cuaKeyboard = new FatFish.Core.Tools.Desktop.CuaKeyboardTool();
        ITool cuaSnapshot = new FatFish.Core.Tools.Desktop.CuaSnapshotTool();
        ITool deleteTool = new WsDeleteTool();
        ITool bgCmd = new WsBgCmdTool();
        ITool bgKill = new WsBgKillTool();
        ITool forget = new WsForgetTool();

        Assert.False(cuaMouse.ParallelSafe);
        Assert.False(cuaFocus.ParallelSafe);
        Assert.False(cuaKeyboard.ParallelSafe);
        Assert.False(cuaSnapshot.ParallelSafe); // 写 SnapshotRegistry
        Assert.False(deleteTool.ParallelSafe);
        Assert.False(bgCmd.ParallelSafe);
        Assert.False(bgKill.ParallelSafe);
        Assert.False(forget.ParallelSafe);

        // 写工具默认不并发（没覆写 ParallelSafe → 接口默认 false）
        ITool write = new WsWriteTool();
        ITool cmd = new WsRunCmdTool();

        Assert.False(write.ParallelSafe);
        Assert.False(cmd.ParallelSafe);
    }
}
