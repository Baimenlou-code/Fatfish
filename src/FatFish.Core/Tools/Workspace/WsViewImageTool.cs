using System.Text.Json;
using FatFish.Core.Llm;

namespace FatFish.Core.Tools.Workspace;

/// <summary>
/// ws_view_image —— 让主模型**原生看一张图片**（2026-12-15）。
///
/// <para>
/// deepseek-flash 自 V4.1 起原生支持图片输入（OpenAI 兼容的 image_url 内容块，也可以出现在
/// tool 消息里）。之前的看图方式是调 <c>image_describe</c> 插件 —— 那会**再起一次模型调用**，
/// 把图转述成文字回来，双重开销且细节会丢。现在模型直接调用本工具，图片就附在它的
/// tool 结果里（<see cref="ToolResult.Images"/> → <c>ChatMessage.Images</c> → content 块数组），
/// 同一条对话里自己看。
/// </para>
///
/// <para>
/// ★ 格式按**文件内容**（魔数）判断，不看扩展名 —— 官方文档也是按内容判。
///   单张上限 32 MiB（官方 base64 通道口径；base64 后 ~43 MiB，仍在 48 MiB 请求体上限内）。
/// ★ data 里**不放 base64**：那会让 SerializeForModel 给模型灌几千万字符的 JSON 文本。
///   图片只走 <see cref="ToolResult.Images"/>。
/// </para>
/// </summary>
public sealed class WsViewImageTool : ITool
{
    /// <summary>工具名（AgentLoop 的 tool 消息组装按 <see cref="ToolResult.Images"/> 走，不按名字）。</summary>
    public const string ToolName = "ws_view_image";

    /// <summary>单张图片上限：与官方口径一致（base64 / 外部 URL 32 MiB）。</summary>
    private const long MaxBytes = 32L * 1024 * 1024;

    public string Name => ToolName;

    public string Description =>
        "让主模型直接看一张图片（原生视觉）：把工作台内的图片（JPEG/PNG/GIF/WebP，≤32MB）附在工具结果里，" +
        "你能直接看到原图内容与图里的文字（约 ≤1024 token/张）。" +
        "适合核对出图结果、看截图 / 界面、读图里的字。比 image_describe 插件更直接" +
        "（那个是另起一次模型调用转述，会丢细节）。path 相对工作台根目录。只读，不需要审批。";

    public JsonElement ParametersSchema => Schema.Object(
        [
            ("path", Schema.String("图片路径（相对工作台根目录），例如 artifacts/shot.png")),
            ("detail", Schema.String(
                "可选：low = 先缩到 512×512 更省 token；high / original = 保原图；默认 auto（当前等价 original）")),
        ],
        "path");

    public bool IsReadOnly => true;

    public bool HasSideEffects => false;

    /// <summary>同批可并发执行（只读 + 线程安全 + 无顺序依赖）。</summary>
    public bool ParallelSafe => true;

    public ValueTask<ToolResult> ExecuteAsync(ToolContext context, JsonElement args, CancellationToken ct)
    {
        var rel = args.GetString("path");

        if (string.IsNullOrWhiteSpace(rel))
            return ValueTask.FromResult(ToolResult.Failure(
                "缺少 path 参数：要看的图片路径（相对工作台根目录）"));

        if (!context.Guard.TryResolve(rel, out var full))
            return ValueTask.FromResult(ToolResult.Failure($"越界路径：{rel} 不在工作台内"));

        if (Directory.Exists(full))
            return ValueTask.FromResult(ToolResult.Failure($"{rel} 是目录，不是图片文件"));

        if (!File.Exists(full))
            return ValueTask.FromResult(ToolResult.Failure($"文件不存在：{rel}"));

        var info = new FileInfo(full);

        if (info.Length == 0)
            return ValueTask.FromResult(ToolResult.Failure($"{rel} 是空文件"));

        if (info.Length > MaxBytes)
            return ValueTask.FromResult(ToolResult.Failure(
                $"{rel} 过大（{info.Length:N0} 字节），超过单张图片上限 {MaxBytes / 1024 / 1024} MB"));

        ct.ThrowIfCancellationRequested();

        var bytes = File.ReadAllBytes(full);
        var mediaType = DetectMediaType(bytes);

        if (mediaType is null)
            return ValueTask.FromResult(ToolResult.Failure(
                $"{rel} 不是受支持的图片格式（按文件内容判断：仅 JPEG / PNG / GIF / WebP）；" +
                "文本文件请用 ws_read。"));

        var detail = (args.GetString("detail") ?? "auto").Trim().ToLowerInvariant();

        if (detail is not ("low" or "high" or "original" or "auto"))
            detail = "auto";

        var relPath = context.Guard.ToRelative(full);

        // Name 给「历史折叠」占位用（不发给 API）：模型重看时按这个名字再调 ws_view_image
        var image = new ChatImage(mediaType, Convert.ToBase64String(bytes), detail, relPath);

        // 注意 data 里**不放 base64**：图片只走 ToolResult.Images。
        var result = ToolResult.Success(new
        {
            path = relPath,
            media_type = mediaType,
            bytes = bytes.Length,
            detail,
            attached = true,
        }, notice: $"图片已附在本结果里（{mediaType}，{bytes.Length:N0} 字节）：直接看即可。")
            with { Images = new[] { image } };

        return ValueTask.FromResult(result);
    }

    /// <summary>按文件内容（魔数）判断格式 —— 扩展名谎报不影响，与官方口径一致。</summary>
    private static string? DetectMediaType(byte[] b)
    {
        if (b.Length >= 8
            && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47
            && b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A)
            return "image/png";

        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF)
            return "image/jpeg";

        if (b.Length >= 6 && b[0] == (byte)'G' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'8')
            return "image/gif";

        if (b.Length >= 12
            && b[0] == (byte)'R' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'F'
            && b[8] == (byte)'W' && b[9] == (byte)'E' && b[10] == (byte)'B' && b[11] == (byte)'P')
            return "image/webp";

        return null;
    }
}
