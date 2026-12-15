using System.Diagnostics;
using System.IO;
using System.Text;

namespace FatFish.Core.Config;

/// <summary>
/// 启动时的「.NET SDK 到底在哪」探测。
/// </summary>
/// <remarks>
/// ★ 为什么需要它（2026-11-27 的一次真实事故）：
///   这台机器上 **SDK 装在用户级目录** <c>%LOCALAPPDATA%\Microsoft\dotnet</c>，
///   而系统 PATH 里的 <c>C:\Program Files\dotnet</c> **只有运行时**。
///   于是裸敲 <c>dotnet</c> 得到的是「No .NET SDKs were found」——
///   连当时的我都被绕进去了：查目录、全盘搜、甚至准备下载 300MB 的 SDK，
///   而答案就写在仓库自带的 <c>build.cmd</c> 注释里。
///
///   这类问题的特征是：**报错只说不存在，不说该去哪儿找**。
///   所以这里把三件事一次讲清：候选路径有哪些、哪个真的有 SDK、没有时该用哪个命令。
///
/// ★ 为什么不放在 <see cref="EnvHealth"/> 里：
///   那里是「配置体检」，输入是 .env 文档、纯计算、瞬间返回；
///   这里要**启动子进程**跑 <c>--list-sdks</c>（最长 3 秒超时）。
///   把它塞进体检会让打开配置编辑器时卡一下，所以只在启动时做一次，结果写进日志。
/// </remarks>
public static class DotnetProbe
{
    /// <summary>探测结论。</summary>
    /// <param name="HasSdk">是否找到一个真能编译的 dotnet。</param>
    /// <param name="DotnetPath">能用的那个 dotnet.exe 完整路径（没有则为 null）。</param>
    /// <param name="SdkVersion">第一个 SDK 版本号（没有则为 null）。</param>
    /// <param name="Summary">给日志/界面看的一句话。</param>
    public sealed record Result(bool HasSdk, string? DotnetPath, string? SdkVersion, string Summary);

    /// <summary>候选 dotnet.exe，按「最可能能用」排序：用户级安装优先，然后系统安装，最后 PATH。</summary>
    public static IReadOnlyList<string> CandidatePaths(string localAppData, string programFiles, string? pathVariable)
    {
        var list = new List<string>(4)
        {
            Path.Combine(localAppData, "Microsoft", "dotnet", "dotnet.exe"),
            Path.Combine(programFiles, "dotnet", "dotnet.exe"),
        };

        if (!string.IsNullOrWhiteSpace(pathVariable))
        {
            foreach (var dir in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = dir.Trim().Trim('"');

                if (trimmed.Length == 0)
                    continue;

                var candidate = Path.Combine(trimmed, "dotnet.exe");

                if (!list.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                    list.Add(candidate);
            }
        }

        return list;
    }

    /// <summary>
    /// 解析 <c>dotnet --list-sdks</c> 的输出。
    /// </summary>
    /// <remarks>
    /// 真实输出形如：<c>10.0.403 [C:\Users\me\AppData\Local\Microsoft\dotnet\sdk]</c>
    /// 只取行首版本号；空行与怪行直接跳过 —— 探不到 SDK 时必须安静地返回空表，
    /// 而不是抛异常把启动路径搞挂。
    /// </remarks>
    public static IReadOnlyList<string> ParseSdkList(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return [];

        var versions = new List<string>();

        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();

            if (line.Length == 0)
                continue;

            var space = line.IndexOf(' ');
            var head = space > 0 ? line[..space] : line;

            // 版本号一定以数字开头；"No SDKs were found" 这类提示会被这行挡掉
            if (head.Length == 0 || !char.IsDigit(head[0]))
                continue;

            versions.Add(head);
        }

        return versions;
    }

    /// <summary>真实探测：逐个候选跑 <c>--list-sdks</c>，第一个有 SDK 的就是答案。</summary>
    public static Result Inspect()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var candidates = CandidatePaths(
            localAppData,
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetEnvironmentVariable("PATH"));

        var probes = candidates
            .Where(File.Exists)
            .Select(exe => (Path: exe, Sdks: ListSdks(exe)))
            .ToList();

        return Decide(probes, localAppData);
    }

    /// <summary>
    /// 把「每个候选跑出来的结果」汇成一句结论 —— 纯函数，所以两条分支的文案都能被单测锁住。
    /// </summary>
    /// <remarks>
    /// ★ 为什么值得单独抽出来：这个功能的全部价值在**文案**上。
    ///   「只有运行时」那种情形，报错本身不会告诉你去 `%LOCALAPPDATA%\Microsoft\dotnet` 找 ——
    ///   而那句话正是让人（和 AI）少走半小时弯路的东西。所以它必须被测试盯住，不能靠人肉复读。
    /// </remarks>
    /// <param name="probes">候选路径 + 该路径下 <c>--list-sdks</c> 的解析结果（顺序即优先级）。</param>
    /// <param name="localAppData">用于判断「用户级安装」还是「系统安装」。</param>
    public static Result Decide(IReadOnlyList<(string Path, IReadOnlyList<string> Sdks)> probes, string localAppData)
    {
        ArgumentNullException.ThrowIfNull(probes);

        if (probes.Count == 0)
            return new Result(false, null, null,
                "环境检查：找不到任何 dotnet.exe（既没有用户级安装，也没有系统安装）");

        var userScopeRoot = Path.Combine(localAppData ?? string.Empty, "Microsoft", "dotnet");

        foreach (var (path, sdks) in probes)
        {
            if (sdks.Count == 0)
                continue;

            var kind = path.StartsWith(userScopeRoot, StringComparison.OrdinalIgnoreCase) ? "用户级安装" : "系统安装";

            return new Result(true, path, sdks[0], $"环境检查：dotnet SDK {sdks[0]}（{kind}）→ {path}");
        }

        // 全都只有运行时：这是最容易让人误判「本机没 SDK」的情形，把该怎么做写清楚
        return new Result(false, null, null,
            "环境检查：⚠ 找到 dotnet 但没有可用 SDK（只有运行时）："
            + string.Join("；", probes.Select(p => p.Path))
            + "。编译请用 `%LOCALAPPDATA%\\Microsoft\\dotnet\\dotnet.exe`（build.cmd 就是这么做的）");
    }

    /// <summary>跑一次 <c>&lt;exe&gt; --list-sdks</c>；任何异常都当成「没有 SDK」。</summary>
    private static IReadOnlyList<string> ListSdks(string exe)
    {
        try
        {
            var info = new ProcessStartInfo(exe, "--list-sdks")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            // 环境变量要清掉 DOTNET_ROOT：否则子进程会认那个变量，而我们要测的正是「这个 exe 自己」
            info.Environment.Remove("DOTNET_ROOT");

            using var process = Process.Start(info);

            if (process is null)
                return [];

            var stdout = process.StandardOutput.ReadToEnd();

            if (!process.WaitForExit(3000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }

                return [];
            }

            return ParseSdkList(stdout);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception
                                       or InvalidOperationException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
