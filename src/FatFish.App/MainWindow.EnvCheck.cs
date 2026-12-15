using System.Globalization;
using System.IO;
using System.Text;

namespace FatFish.App;

/// <summary>
/// 启动环境检查的落盘部分（与主窗口同一个 partial 类）。
/// </summary>
/// <remarks>
/// ★ 为什么需要落盘：日志面板（<c>Log()</c>）只往内存里的 <c>_logs</c> 追加，
///   程序一关就没了。而「SDK 到底在哪」这类信息恰恰是**事后**才需要查的 ——
///   等用户（或接手的人）意识到构建失败时，重启过的界面里已经什么都没有了。
///   所以单独落一份 <c>logs/env-check.log</c>，一眼能 grep。
///
/// ★ 为什么用带 BOM 的 UTF-8：这个文件就是给 <c>type</c> / <c>findstr</c> / 记事本看的，
///   而 cmd 按系统代码页解释内容 —— 无 BOM 的 UTF-8 中文在 cmd 里直接乱码（实测过）。
///   带 BOM 后这些工具都能正确识别。
///
/// ★ 为什么单独开文件而不是塞进 <c>MainWindow.xaml.cs</c>：
///   那个文件已经 2850 行，而这块只服务「启动自检」，和窗口装配、发送、事件泵都无关。
///
/// ★ 为什么失败要静默：环境检查是**辅助信息**，磁盘满 / 目录只读都不该拦住启动。
/// </remarks>
public partial class MainWindow
{
    /// <summary>环境检查日志文件名（位于 <c>&lt;工作台&gt;/logs</c>）。</summary>
    public const string EnvCheckLogName = "env-check.log";

    /// <summary>带 BOM 的 UTF-8：让 cmd 的 type / findstr 与记事本都能正确显示中文。</summary>
    private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);

    /// <summary>把一句环境检查结论追加到 <c>&lt;工作台&gt;/logs/env-check.log</c>。</summary>
    private void AppendEnvCheckLog(string text)
    {
        if (_guard is null || string.IsNullOrWhiteSpace(text))
            return;

        try
        {
            var dir = Path.Combine(_guard.Root, "logs");
            Directory.CreateDirectory(dir);

            var path = Path.Combine(dir, EnvCheckLogName);

            // 老文件可能是不带 BOM 的（第一版就那么写的）：先迁移一次，否则追加后仍旧乱码。
            // AppendAllText 只在「新建文件」时写 BOM，这一点很容易想当然。
            EnsureUtf8Bom(path);

            // 只保留最近 400 行：这是排障线索，不是账本，无限增长没意义
            if (File.Exists(path))
            {
                var lines = File.ReadAllLines(path);

                if (lines.Length > 400)
                    File.WriteAllLines(path, lines[^200..], Utf8WithBom);
            }

            File.AppendAllText(
                path,
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                + "  " + text + Environment.NewLine,
                Utf8WithBom);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 写不了就算了：辅助信息，不影响启动
        }
    }

    /// <summary>文件存在但没有 UTF-8 BOM 时，按 UTF-8 读出内容再用带 BOM 重写一次。</summary>
    private static void EnsureUtf8Bom(string path)
    {
        try
        {
            if (!File.Exists(path))
                return;

            var bytes = File.ReadAllBytes(path);

            if (bytes.Length == 0)
                return;

            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return;

            var text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetString(bytes);

            File.WriteAllText(path, text, Utf8WithBom);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 迁移失败不影响追加：最坏情况是这一行仍以无 BOM 写进去
        }
    }
}
