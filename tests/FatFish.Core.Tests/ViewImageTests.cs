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
/// 主通道原生看图（2026-12-15）：ws_view_image 把图片作为 tool 结果带回主模型。
/// </summary>
public class ViewImageTests : IDisposable
{
    private readonly string _root;

    // 够用的 PNG 头（魔数 + IHDR 开头）—— 检测只看魔数。
    private static readonly byte[] PngBytes =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, (byte)'I', (byte)'H', (byte)'D', (byte)'R',
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
    ];

    public ViewImageTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "fatfish_viewimg_" + Guid.NewGuid().ToString("N")[..12]);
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

    private ToolContext Context()
    {
        var guard = new PathGuard(_root);
        return new ToolContext
        {
            Guard = guard,
            Tickets = new ReadTicketStore(guard),
            Approval = new ApprovalPolicy(guard),
        };
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    // ---------- 工具本身 ----------

    [Fact]
    public async Task ViewImage_ValidPng_ReturnsImagePayload()
    {
        File.WriteAllBytes(Path.Combine(_root, "shot.png"), PngBytes);

        var result = await new WsViewImageTool().ExecuteAsync(
            Context(), Json("""{"path":"shot.png"}"""), CancellationToken.None);

        Assert.True(result.Ok);
        Assert.NotNull(result.Images);
        var img = Assert.Single(result.Images!);
        Assert.Equal("image/png", img.MediaType);
        Assert.Equal(Convert.ToBase64String(PngBytes), img.Base64);

        // data 里不放 base64（否则会灌进模型好几千万字符的 JSON 文本）
        var dataJson = result.Data!.Value.GetRawText();
        Assert.Contains("attached", dataJson);
        Assert.DoesNotContain("base64", dataJson);
    }

    [Fact]
    public async Task ViewImage_NotAnImage_Fails()
    {
        File.WriteAllText(Path.Combine(_root, "notes.png"), "not really a png");

        var result = await new WsViewImageTool().ExecuteAsync(
            Context(), Json("""{"path":"notes.png"}"""), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("不是受支持的图片格式", result.Error);
        Assert.Null(result.Images);
    }

    [Fact]
    public async Task ViewImage_EscapePath_IsRejected()
    {
        var result = await new WsViewImageTool().ExecuteAsync(
            Context(), Json("""{"path":"../outside.png"}"""), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("越界", result.Error);
    }

    [Fact]
    public async Task ViewImage_DetailLow_IsCarried()
    {
        File.WriteAllBytes(Path.Combine(_root, "a.png"), PngBytes);

        var result = await new WsViewImageTool().ExecuteAsync(
            Context(), Json("""{"path":"a.png","detail":"LOW"}"""), CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal("low", Assert.Single(result.Images!).Detail);
    }

    // ---------- 端到端：tool 消息带图片块进下一次请求 ----------

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly Queue<string> _script;

        public List<string> Bodies { get; } = new();

        public CapturingHandler(params string[] script) => _script = new Queue<string>(script);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null)
                Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));

            var body = _script.Count > 0 ? _script.Dequeue() : SseText("（无脚本）");
            var content = new StringContent(body, Encoding.UTF8);
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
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

    [Fact]
    public async Task AgentLoop_ViewImage_CarriesImageBlockInNextRequest()
    {
        File.WriteAllBytes(Path.Combine(_root, "shot.png"), PngBytes);

        var handler = new CapturingHandler(
            SseToolCalls(("c1", "ws_view_image", """{"path":"shot.png"}""")),
            SseText("看到了。"));

        var guard = new PathGuard(_root);
        var policy = new ApprovalPolicy(guard) { Level = ApprovalLevel.ReadFree };
        var context = new ToolContext
        {
            Guard = guard,
            Tickets = new ReadTicketStore(guard),
            Approval = policy,
        };

        var registry = new ToolRegistry(new ITool[] { new WsViewImageTool() });
        var llm = new DeepSeekClient(
            new LlmOptions { ApiKey = "k", BaseUrl = "https://example.invalid", Model = "test" },
            new HttpClient(handler));

        var loop = new AgentLoop(llm, registry, context, policy, new AgentOptions { MaxRounds = 2 });

        await loop.RunAsync("看看图", new SilentObserver());

        // 1) 历史里那条 tool 消息带了图片
        var toolMsg = loop.History.First(m => m.Role == "tool");
        Assert.NotNull(toolMsg.Images);
        Assert.Single(toolMsg.Images!);

        // 2) 第二次请求体里出现 image_url 块 + data URL（模型真的能看到图）
        Assert.Equal(2, handler.Bodies.Count);
        Assert.Contains("\"type\":\"image_url\"", handler.Bodies[1]);
        Assert.Contains("data:image/png;base64,", handler.Bodies[1]);
    }

    private static int CountOf(string text, string needle)
    {
        var n = 0;
        var idx = 0;

        while ((idx = text.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            n++;
            idx += needle.Length;
        }

        return n;
    }

    /// <summary>
    /// 历史里最多留最近 10 张原图；第 11 张进来时最旧那张被折叠成文字占位（带来源名）。
    /// </summary>
    [Fact]
    public async Task AgentLoop_HistoryKeepsNewestTenImages_RestCollapsed()
    {
        for (var i = 1; i <= 12; i++)
            File.WriteAllBytes(Path.Combine(_root, $"shot{i:00}.png"), PngBytes);

        var script = new List<string>();

        for (var i = 1; i <= 12; i++)
            script.Add(SseToolCalls(($"c{i}", "ws_view_image", $$"""{"path":"shot{{i:00}}.png"}""")));

        script.Add(SseText("看完了。"));

        var handler = new CapturingHandler(script.ToArray());

        var guard = new PathGuard(_root);
        var policy = new ApprovalPolicy(guard) { Level = ApprovalLevel.ReadFree };
        var context = new ToolContext
        {
            Guard = guard,
            Tickets = new ReadTicketStore(guard),
            Approval = policy,
        };

        var registry = new ToolRegistry(new ITool[] { new WsViewImageTool() });
        var llm = new DeepSeekClient(
            new LlmOptions { ApiKey = "k", BaseUrl = "https://example.invalid", Model = "test" },
            new HttpClient(handler));

        var loop = new AgentLoop(llm, registry, context, policy, new AgentOptions { MaxRounds = 20 });

        await loop.RunAsync("连看 12 张图", new SilentObserver());

        // 原图只剩最近 10 张：shot03 .. shot12
        var keptNames = loop.History
            .Where(m => m.Images is { Count: > 0 })
            .SelectMany(m => m.Images!)
            .Select(i => i.Name)
            .ToList();

        Assert.Equal(10, keptNames.Count);
        Assert.DoesNotContain("shot01.png", keptNames);
        Assert.DoesNotContain("shot02.png", keptNames);
        Assert.Contains("shot03.png", keptNames);
        Assert.Contains("shot12.png", keptNames);

        var toolMessages = loop.History.Where(m => m.Role == "tool").ToList();

        // #1：带一次操作说明
        var first = toolMessages[0];
        Assert.Null(first.Images);
        Assert.Contains("历史图片已折叠#1：shot01.png", first.Content);
        Assert.Contains("需再看请再调用 ws_view_image", first.Content);

        // #2：极简占位「图#2-再看请再调」（不带说明、不带文件名 —— 路径仍在同条消息的 data 里）
        var second = toolMessages[1];
        Assert.Null(second.Images);
        Assert.Contains("图#2-再看请再调", second.Content);
        Assert.DoesNotContain("历史图片已折叠#2", second.Content);
        Assert.DoesNotContain("再看请再调用 ws_view_image", second.Content);

        // 折叠后消息里的自述不再说谎：attached:false，notice 不再写「图片已附在本结果里…直接看即可」
        Assert.Contains("\"attached\":false", first.Content);
        Assert.DoesNotContain("\"attached\":true", first.Content);
        Assert.Contains("图片已折叠", first.Content);
        Assert.DoesNotContain("图片已附在本结果里", first.Content);
        Assert.DoesNotContain("直接看即可", first.Content);

        // 最后一次请求体里只有 10 个 image_url 块 —— 多出来的 2 张不再重发
        var lastBody = handler.Bodies[^1];
        Assert.Equal(10, CountOf(lastBody, "\"type\":\"image_url\""));
    }
}
