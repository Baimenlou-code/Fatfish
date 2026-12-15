using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace FatFish.Core.Tools.Desktop;

/// <summary>
/// cua_snapshot —— 取某个窗口的 UI 自动化控件树（Windows UIA，2026-12-15）。
///
/// <para>
/// 用 dsh-computer-use-mcp / Open Computer Use 的共同做法：**按控件树（带编号 ref）操作**，
/// 比「看像素算坐标」稳得多；像素坐标降级为兜底。
/// </para>
///
/// <para>
/// 实现上不引 WPF 的 UIAutomationClient 程序集（FatFish.Core 要能跨平台编译）——
/// 这里 spawn 一个 powershell.exe，在子进程里 Add-Type UIAutomationClient 走 UIA COM，
/// 把结果 dump 成 JSON 回来。每次调用几百毫秒到 1 秒。
/// </para>
///
/// <para>
/// 只读、无副作用。每个节点带 ref / type / name / id / rect / center（桌面绝对坐标）。
/// 同时把「ref → center」写进 <see cref="CuaSnapshotRegistry"/>（只缓存最近一次），
/// 之后 cua_mouse 可以直接传 ref="#12" 点它。
/// </para>
/// </summary>
public sealed class CuaSnapshotTool : ITool
{
    public const string ToolName = "cua_snapshot";

    public string Name => ToolName;

    public string Description =>
        "取某个窗口的 UI 自动化控件树（Windows UIA）。每个节点给：ref（#1..#N）、type、name、id、class、" +
        "rect、center（桌面绝对坐标）。之后 cua_mouse 可以直接传 ref=\"#12\" 点它（用 center），比算像素坐标稳。" +
        "不传 hwnd 就取当前前台窗口（先用 cua_windows 看窗口列表）。" +
        "只读、不落盘、不需要审批。节点多会截断（truncated=true）。";

    public JsonElement ParametersSchema => Schema.Object(
        [
            ("hwnd", Schema.Integer("可选，目标窗口句柄（十进制，来自 cua_windows）；不填=当前前台窗口")),
            ("max_elements", Schema.Integer("最多取多少个控件（默认 60，上限 200）", 10, 200)),
            ("max_depth", Schema.Integer("树深度上限（默认 6，上限 12）", 1, 12)),
        ]);

    public bool IsReadOnly => true;

    public bool HasSideEffects => false;

    public async ValueTask<ToolResult> ExecuteAsync(ToolContext context, JsonElement args, CancellationToken ct)
    {
        var hwnd = (long)args.GetInt("hwnd", 0);
        var maxElements = Math.Clamp(args.GetInt("max_elements", 60), 10, 200);
        var maxDepth = Math.Clamp(args.GetInt("max_depth", 6), 1, 12);

        if (hwnd == 0)
            hwnd = DesktopNative.ForegroundWindow().ToInt64();

        if (hwnd == 0)
            return ToolResult.Failure("没有前台窗口：先用 cua_windows 看窗口列表，再把 hwnd 传进来");

        ct.ThrowIfCancellationRequested();

        var (ok, stdout, stderr) = await RunUiaAsync(hwnd, maxElements, maxDepth, ct).ConfigureAwait(false);

        if (!ok)
            return ToolResult.Failure($"cua_snapshot 失败：{stderr}");

        JsonDocument doc;
        JsonElement root;

        try
        {
            doc = JsonDocument.Parse(stdout);
            root = doc.RootElement;
        }
        catch (Exception ex)
        {
            return ToolResult.Failure($"cua_snapshot 输出不是 JSON：{ex.Message}；输出片段：{Trim(stdout, 300)}");
        }

        using (doc)
        {
            if (root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.False)
            {
                var err = root.TryGetProperty("error", out var e) ? e.GetString() : "未知错误";
                return ToolResult.Failure($"cua_snapshot 失败：{err}");
            }

            var title = root.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty;
            var truncated = root.TryGetProperty("truncated", out var tr) && tr.ValueKind == JsonValueKind.True;

            var elements = new List<object>();
            var map = new Dictionary<string, (int X, int Y, string Desc)>(StringComparer.OrdinalIgnoreCase);

            if (root.TryGetProperty("elements", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    var reference = el.TryGetProperty("ref", out var rEl) ? rEl.GetString() ?? "#?" : "#?";
                    var type = el.TryGetProperty("type", out var tyEl) ? tyEl.GetString() ?? "" : "";
                    var name = el.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    var aid = el.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                    var cls = el.TryGetProperty("class", out var cEl) ? cEl.GetString() ?? "" : "";
                    var depth = el.TryGetProperty("depth", out var dEl) && dEl.TryGetInt32(out var dv) ? dv : 0;
                    var enabled = el.TryGetProperty("enabled", out var enEl) && enEl.ValueKind == JsonValueKind.True;
                    var offscreen = el.TryGetProperty("offscreen", out var offEl) && offEl.ValueKind == JsonValueKind.True;

                    int[]? rect = ReadInts(el, "rect");
                    int[]? center = ReadInts(el, "center");

                    if (center is { Length: 2 })
                    {
                        map[reference] = (center[0], center[1], $"{type} {name}".Trim());
                    }

                    elements.Add(new
                    {
                        reference,
                        depth,
                        type,
                        name,
                        id = aid,
                        @class = cls,
                        rect,
                        center,
                        enabled,
                        offscreen,
                    });
                }
            }

            var snapshotId = CuaSnapshotRegistry.Store(map);

            return ToolResult.Success(new
            {
                snapshot = snapshotId,
                hwnd,
                title,
                count = elements.Count,
                truncated,
                hint = "点某个控件：cua_mouse(action=click, ref=\"#12\")（默认用最近一次快照；也可给 snapshot= 这个 id）。"
                       + "center 就是桌面绝对坐标，也可以自己填 x/y。",
                elements,
            });
        }
    }

    private static int[]? ReadInts(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var p) || p.ValueKind != JsonValueKind.Array)
            return null;

        var list = new List<int>();

        foreach (var x in p.EnumerateArray())
        {
            if (x.ValueKind == JsonValueKind.Number && x.TryGetInt32(out var v))
                list.Add(v);
        }

        return list.Count == 2 || list.Count == 4 ? list.ToArray() : null;
    }

    private static string Trim(string s, int n) => s.Length <= n ? s : s[..n];

    // ---------------- PowerShell UIA 桥 ----------------

    private static readonly string ScriptPath =
        Path.Combine(Path.GetTempPath(), "fatfish_cua_snapshot.ps1");

    private static readonly object ScriptGate = new();

    /// <summary>
    /// 在 Windows PowerShell 5.1 里跑 UIAutomationClient（UIA3）；结果 JSON 从 stdout 回。
    /// 15 秒超时 —— 跨进程 UIA 遇到卡死的目标窗口时不能一直等。
    /// </summary>
    private static async Task<(bool Ok, string Stdout, string Stderr)> RunUiaAsync(
        long hwnd, int maxElements, int maxDepth, CancellationToken ct)
    {
        // ★ 必须带 BOM（UTF-8 with BOM）：Windows PowerShell 5.1 读无 BOM 的 .ps1 会按系统 ANSI 码页（国区=GBK）解析，
        //   脚本里的中文全变乱码，直接语法错误（2026-12-15 实测踩到：'FromHandle 返回空' 乱码后引号失配）。
        lock (ScriptGate)
            File.WriteAllText(ScriptPath, UiaScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(ScriptPath);

        psi.Environment["CUA_HWND"] = hwnd.ToString();
        psi.Environment["CUA_MAX_ELEMENTS"] = maxElements.ToString();
        psi.Environment["CUA_MAX_DEPTH"] = maxDepth.ToString();

        using var proc = new Process { StartInfo = psi };

        try
        {
            proc.Start();
        }
        catch (Exception ex)
        {
            return (false, string.Empty, $"起不来 powershell.exe：{ex.Message}");
        }

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));

        try
        {
            await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // 已经退了
            }

            return (false, string.Empty, "powershell UIA 超时（15s）：目标窗口可能卡死了");
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        // PowerShell 5.1 的 ConvertTo-Json 可能带 BOM / 首尾空白：清一下
        stdout = stdout.Trim().TrimStart('\uFEFF');

        if (proc.ExitCode != 0 && stdout.Length == 0)
            return (false, string.Empty, $"powershell 退出码 {proc.ExitCode}：{stderr.Trim()}");

        return (true, stdout, stderr.Trim());
    }

    /// <summary>
    /// UIA 抓取脚本（Windows PowerShell 5.1 兼容）。
    /// ★ Chinese 输出：首行设 [Console]::OutputEncoding = UTF8，否则重定向里中文会按 OEM 码页乱码。
    /// ★ 广度优先、有 max_elements / max_depth 与每层 sibling 60 的闸 —— 跨进程 UIA 遍历没有闸会卡很久。
    /// </summary>
    private const string UiaScript = """
        [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
        $ErrorActionPreference = 'Stop'
        try {
          Add-Type -AssemblyName UIAutomationClient
          Add-Type -AssemblyName UIAutomationTypes

          $hwnd = [int64]$env:CUA_HWND
          $maxElements = [int]$env:CUA_MAX_ELEMENTS
          $maxDepth = [int]$env:CUA_MAX_DEPTH

          $root = [System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$hwnd)
          if ($null -eq $root) { throw 'FromHandle 返回空' }

          $out = New-Object System.Collections.ArrayList
          $queue = New-Object System.Collections.Queue
          $queue.Enqueue(@($root, 0))
          $truncated = $false
          $seen = 0

          while ($queue.Count -gt 0) {
            $item = $queue.Dequeue()
            $el = $item[0]
            $depth = [int]$item[1]
            $seen++
            if ($seen -gt $maxElements) { $truncated = $true; break }

            $cur = $el.Current
            $ct = $cur.ControlType.ProgrammaticName -replace '^ControlType\.', ''
            $name = [string]$cur.Name
            if ($name.Length -gt 60) { $name = $name.Substring(0, 60) }
            $aid = [string]$cur.AutomationId
            $cls = [string]$cur.ClassName

            $rect = $null
            $center = $null
            try {
              $r = $cur.BoundingRectangle
              if (-not $r.IsEmpty -and -not [double]::IsNaN($r.Width) -and $r.Width -gt 0 -and $r.Height -gt 0) {
                $rect = @([int][math]::Round($r.X), [int][math]::Round($r.Y), [int][math]::Round($r.Width), [int][math]::Round($r.Height))
                $center = @([int][math]::Round($r.X + $r.Width / 2), [int][math]::Round($r.Y + $r.Height / 2))
              }
            } catch { }

            $nextRef = $out.Count + 1
            [void]$out.Add([ordered]@{
              ref = ('#' + $nextRef)
              depth = $depth
              type = $ct
              name = $name
              id = $aid
              class = $cls
              rect = $rect
              center = $center
              enabled = [bool]$cur.IsEnabled
              offscreen = [bool]$cur.IsOffscreen
            })

            if ($depth -lt $maxDepth) {
              try {
                $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
                $child = $walker.GetFirstChild($el)
                $guard = 0
                while ($null -ne $child -and $guard -lt 60) {
                  $queue.Enqueue(@($child, $depth + 1))
                  $child = $walker.GetNextSibling($child)
                  $guard++
                }
              } catch { }
            }
          }

          $title = ''
          try { $title = [string]$root.Current.Name } catch { }

          $obj = [ordered]@{
            ok = $true
            hwnd = $hwnd
            title = $title
            truncated = $truncated
            elements = $out
          }
          $obj | ConvertTo-Json -Depth 6 -Compress
        } catch {
          @{ ok = $false; error = ($_.Exception.Message) } | ConvertTo-Json -Compress
        }
        """;
}
