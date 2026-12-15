using System.Text.Json;
using FatFish.Core.Safety;
using FatFish.Core.Tools;
using FatFish.Core.Tools.Desktop;
using Xunit;

namespace FatFish.Core.Tests;

/// <summary>
/// Computer Use 二期（2026-12-15）：cua_windows / cua_focus / cua_snapshot（UIA 树 + ref 点击）。
/// 纯逻辑为主；真碰桌面的部分只做「不点不敲」的冒烟。
/// </summary>
public class CuaPhase2Tests
{
    private readonly PathGuard _guard = new(Path.GetTempPath());

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private ToolContext Context()
    {
        var guard = new PathGuard(Path.GetTempPath());
        return new ToolContext
        {
            Guard = guard,
            Tickets = new ReadTicketStore(guard),
            Approval = new ApprovalPolicy(guard),
        };
    }

    // ---------- 策略 ----------

    [Fact]
    public void Focus_IsHighRisk_AndNeverOneKey_WindowsAndSnapshotAreReadOnly()
    {
        var policy = new ApprovalPolicy(_guard) { Level = ApprovalLevel.ReadFree };

        Assert.Contains("cua_focus", policy.HighRiskTools);
        Assert.Contains("cua_focus", policy.NeverAutoApprove);
        Assert.True(policy.NeedsApproval("cua_focus").Need);
        Assert.True(policy.NeverAutoApproves("cua_focus"));

        // 只读的窗控工具不进审批表
        Assert.False(policy.NeedsApproval("cua_windows").Need);
        Assert.False(policy.NeedsApproval("cua_snapshot").Need);
        Assert.DoesNotContain("cua_windows", policy.HighRiskTools);
        Assert.DoesNotContain("cua_snapshot", policy.HighRiskTools);
    }

    [Fact]
    public void Phase2Tools_MapToExecDomain()
    {
        Assert.Equal(VerifyDomain.Exec, VerifyProfiles.Of("cua_focus"));
        Assert.Equal(VerifyDomain.Exec, VerifyProfiles.Of("cua_windows"));
        Assert.Equal(VerifyDomain.Exec, VerifyProfiles.Of("cua_snapshot"));
    }

    [Fact]
    public void Flags_AreRight()
    {
        Assert.True(new CuaWindowsTool().IsReadOnly);
        Assert.True(new CuaSnapshotTool().IsReadOnly);
        Assert.False(new CuaFocusTool().IsReadOnly);
        Assert.True(new CuaFocusTool().HasSideEffects);
    }

    // ---------- CuaSnapshotRegistry（ref → 坐标缓存） ----------

    [Fact]
    public void Registry_StoresAndResolves_WithOrWithoutHash()
    {
        var id = CuaSnapshotRegistry.Store(new Dictionary<string, (int, int, string)>
        {
            ["#7"] = (420, 310, "Button 确定"),
        });

        Assert.True(CuaSnapshotRegistry.TryResolve(id, "#7", out var x, out var y, out var desc, out _));
        Assert.Equal(420, x);
        Assert.Equal(310, y);
        Assert.Contains("Button", desc);

        // 不带 # 也认
        Assert.True(CuaSnapshotRegistry.TryResolve(null, "7", out x, out y, out _, out _));
        Assert.Equal(420, x);
        Assert.Equal(310, y);

        // 旧快照 id → 失败（只缓存最近一次）
        Assert.False(CuaSnapshotRegistry.TryResolve("snap_19600101", "#7", out _, out _, out _, out var err));
        Assert.Contains("只缓存最近一次", err);

        // 不存在的 ref → 失败
        Assert.False(CuaSnapshotRegistry.TryResolve(null, "#99", out _, out _, out _, out var err2));
        Assert.Contains("没有 #99", err2);
    }

    // ---------- cua_focus 参数校验（不碰桌面） ----------

    [Fact]
    public async Task Focus_WithoutTarget_Fails()
    {
        var r = await new CuaFocusTool().ExecuteAsync(Context(), Json("{}"), CancellationToken.None);

        Assert.False(r.Ok);
        Assert.Contains("hwnd 或 title", r.Error);
    }

    [Fact]
    public async Task Focus_TitleNotFound_Fails()
    {
        var r = await new CuaFocusTool().ExecuteAsync(
            Context(), Json("""{"title":"__definitely_no_such_window__"}"""), CancellationToken.None);

        Assert.False(r.Ok);
        Assert.Contains("没找到", r.Error);
    }

    // ---------- cua_mouse 的 ref 路径（失败分支不碰鼠标） ----------

    [Fact]
    public async Task Mouse_RefWithoutSnapshot_Fails()
    {
        var r = await new CuaMouseTool().ExecuteAsync(
            Context(), Json("""{"action":"click","ref":"#123456"}"""), CancellationToken.None);

        Assert.False(r.Ok);
        // 取决于有没有跑过别的快照测试：可能报「还没有快照」或「快照里没有 #123456」，都算对
        Assert.Contains("快照", r.Error);
    }

    // ---------- 冒烟：cua_windows ----------

    [Fact]
    public async Task Windows_ListsTopLevelWindows()
    {
        var r = await new CuaWindowsTool().ExecuteAsync(Context(), Json("""{"max":10}"""), CancellationToken.None);

        Assert.True(r.Ok, r.Error);
        Assert.Contains("\"windows\"", r.Data!.Value.GetRawText());
    }

    // ---------- 冒烟：cua_snapshot（有前台窗口才跑） ----------

    [Fact]
    public async Task Snapshot_ReturnsTreeWithRefs_WhenForegroundWindowExists()
    {
        var hwnd = DesktopNative.ForegroundWindow().ToInt64();

        if (hwnd == 0)
            return; // 无交互式桌面（CI）→ 不测

        var r = await new CuaSnapshotTool().ExecuteAsync(
            Context(), Json("""{"max_elements":30,"max_depth":3}"""), CancellationToken.None);

        Assert.True(r.Ok, r.Error);

        var raw = r.Data!.Value.GetRawText();
        Assert.Contains("\"snapshot\"", raw);
        Assert.Contains("\"#1\"", raw);
        Assert.NotEqual(string.Empty, CuaSnapshotRegistry.LastSnapshotId);
    }
}
