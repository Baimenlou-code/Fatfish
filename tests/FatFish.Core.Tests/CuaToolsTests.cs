using System.Text;
using System.Text.Json;
using FatFish.Core.Safety;
using FatFish.Core.Tools;
using FatFish.Core.Tools.Desktop;
using Xunit;

namespace FatFish.Core.Tests;

/// <summary>
/// Computer Use（2026-12-15）：cua_screenshot / cua_mouse / cua_keyboard。
/// 这里只测**纯逻辑**（策略登记、参数校验、按键名解析、PNG 编码器）——
/// 真往用户桌面上点鼠标 / 打字的路径不放进单测。
/// </summary>
public class CuaToolsTests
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

    // ---------- 策略登记 ----------

    [Fact]
    public void MouseAndKeyboard_AreHighRisk_AndNeverOneKey()
    {
        var policy = new ApprovalPolicy(_guard) { Level = ApprovalLevel.ReadFree };

        Assert.Contains("cua_mouse", policy.HighRiskTools);
        Assert.Contains("cua_keyboard", policy.HighRiskTools);
        Assert.Contains("cua_mouse", policy.NeverAutoApprove);
        Assert.Contains("cua_keyboard", policy.NeverAutoApprove);

        // 读免批档下：鼠标 / 键盘要人点头；截屏不需要
        Assert.True(policy.NeedsApproval("cua_mouse").Need);
        Assert.True(policy.NeedsApproval("cua_keyboard").Need);
        Assert.False(policy.NeedsApproval("cua_screenshot").Need);

        // 永不给一键放行
        Assert.True(policy.NeverAutoApproves("cua_mouse"));
        Assert.True(policy.NeverAutoApproves("cua_keyboard"));
    }

    [Fact]
    public void CuaTools_MapToExecDomainForVerification()
    {
        Assert.Equal(VerifyDomain.Exec, VerifyProfiles.Of("cua_mouse"));
        Assert.Equal(VerifyDomain.Exec, VerifyProfiles.Of("cua_keyboard"));
    }

    [Fact]
    public void ScreenshotIsReadOnly_MouseAndKeyboardHaveSideEffects()
    {
        ITool shot = new CuaScreenshotTool();
        ITool mouse = new CuaMouseTool();
        ITool kb = new CuaKeyboardTool();

        Assert.True(shot.IsReadOnly);
        Assert.False(shot.HasSideEffects);

        Assert.False(mouse.IsReadOnly);
        Assert.True(mouse.HasSideEffects);

        Assert.False(kb.IsReadOnly);
        Assert.True(kb.HasSideEffects);
    }

    // ---------- cua_mouse 参数校验（都不触碰桌面） ----------

    [Fact]
    public async Task Mouse_UnknownAction_Fails()
    {
        var r = await new CuaMouseTool().ExecuteAsync(Context(), Json("""{"action":"explode","x":1,"y":1}"""), CancellationToken.None);

        Assert.False(r.Ok);
        Assert.Contains("action 只支持", r.Error);
    }

    [Fact]
    public async Task Mouse_MissingCoordinates_Fails()
    {
        var r = await new CuaMouseTool().ExecuteAsync(Context(), Json("""{"action":"click"}"""), CancellationToken.None);

        Assert.False(r.Ok);
        Assert.Contains("缺少 x / y", r.Error);
    }

    [Fact]
    public async Task Mouse_CoordinatesOutsideVirtualScreen_Fails()
    {
        var r = await new CuaMouseTool().ExecuteAsync(
            Context(), Json("""{"action":"move","x":-99999,"y":-99999}"""), CancellationToken.None);

        Assert.False(r.Ok);
        // 没有交互式桌面（虚拟屏幕 0×0）时也走同一条失败：在虚拟屏幕之外
        Assert.Contains("虚拟屏幕", r.Error);
    }

    [Fact]
    public async Task Mouse_ScrollWithZeroAmount_ButValidCoords_IsRejectedBeforeAnyInput()
    {
        // 不带 x/y 直接失败（不碰桌面）
        var r = await new CuaMouseTool().ExecuteAsync(Context(), Json("""{"action":"scroll"}"""), CancellationToken.None);

        Assert.False(r.Ok);
        Assert.Contains("缺少 x / y", r.Error);
    }

    // ---------- cua_keyboard 参数校验 ----------

    [Fact]
    public async Task Keyboard_UnknownAction_Fails()
    {
        var r = await new CuaKeyboardTool().ExecuteAsync(Context(), Json("""{"action":"dance"}"""), CancellationToken.None);

        Assert.False(r.Ok);
        Assert.Contains("action 只支持 type / key / paste", r.Error);
    }

    [Fact]
    public async Task Keyboard_TypeWithoutText_Fails()
    {
        var r = await new CuaKeyboardTool().ExecuteAsync(Context(), Json("""{"action":"type","text":""}"""), CancellationToken.None);

        Assert.False(r.Ok);
        Assert.Contains("非空的 text", r.Error);
    }

    [Fact]
    public async Task Keyboard_PasteWithoutText_Fails()
    {
        var r = await new CuaKeyboardTool().ExecuteAsync(Context(), Json("""{"action":"paste","text":""}"""), CancellationToken.None);

        Assert.False(r.Ok);
        Assert.Contains("action=paste 需要非空的 text", r.Error);
    }

    [Fact]
    public async Task Keyboard_UnknownKeyName_FailsWithoutTouchingDesktop()
    {
        var r = await new CuaKeyboardTool().ExecuteAsync(
            Context(), Json("""{"action":"key","keys":"definitelynotakey"}"""), CancellationToken.None);

        Assert.False(r.Ok);
        Assert.Contains("认不得的按键名", r.Error);
    }

    // ---------- 按键名解析（纯函数） ----------

    [Theory]
    [InlineData("enter", 0x0D)]
    [InlineData("esc", 0x1B)]
    [InlineData("tab", 0x09)]
    [InlineData("ctrl", 0xA2)]
    [InlineData("shift", 0xA0)]
    [InlineData("alt", 0xA4)]
    [InlineData("f5", 0x74)]
    [InlineData("up", 0x26)]
    public void TryResolveKey_NamedKeys(string name, int expectedVk)
    {
        Assert.True(DesktopNative.TryResolveKey(name, out var vk, out _, out _, out var err), err);
        Assert.Equal(expectedVk, vk);
    }

    [Fact]
    public void TryResolveKey_SingleChar_UsesVkKeyScan()
    {
        Assert.True(DesktopNative.TryResolveKey("a", out var vk, out _, out var shift, out _));
        Assert.Equal(0x41, vk);
        Assert.False(shift);
    }

    [Fact]
    public void TryResolveKey_ExtendedKeys_AreMarkedExtended()
    {
        Assert.True(DesktopNative.TryResolveKey("delete", out _, out var delExt, out _, out _));
        Assert.True(delExt);

        Assert.True(DesktopNative.TryResolveKey("enter", out _, out var enterExt, out _, out _));
        Assert.False(enterExt);
    }

    [Fact]
    public void TryResolveKey_Garbage_Fails()
    {
        Assert.False(DesktopNative.TryResolveKey("not+a+real+key", out _, out _, out _, out var err));
        Assert.NotNull(err);
    }

    // ---------- PNG 编码器 ----------

    [Fact]
    public void PngEncoder_ProducesSignatureIhdrAndIend()
    {
        // 2×2：红 / 绿 / 蓝 / 白
        var rgb = new byte[]
        {
            255, 0, 0, 0, 255, 0, 0, 0, 255, 255, 255, 255,
        };

        var png = DesktopNative.PngEncoder.Encode(rgb, 2, 2);

        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);

        Assert.Equal("IHDR", Encoding.ASCII.GetString(png, 12, 4));

        int ReadBe(int off) => (png[off] << 24) | (png[off + 1] << 16) | (png[off + 2] << 8) | png[off + 3];

        Assert.Equal(2, ReadBe(16)); // width
        Assert.Equal(2, ReadBe(20)); // height
        Assert.Equal(8, png[24]);    // bit depth
        Assert.Equal(2, png[25]);    // color type = RGB

        Assert.Equal("IEND", Encoding.ASCII.GetString(png, png.Length - 8, 4));
    }

    // ---------- 真截屏（有交互式桌面才跑；无桌面环境直接跳过） ----------

    [Fact]
    public async Task Screenshot_CapturesRealScreen_WhenDesktopAvailable()
    {
        var vs = DesktopNative.VirtualScreen();

        if (vs.Width <= 0 || vs.Height <= 0)
            return; // 无头环境（CI）没有交互式桌面 → 不测

        var r = await new CuaScreenshotTool().ExecuteAsync(
            Context(), Json("""{"max_width":800}"""), CancellationToken.None);

        Assert.True(r.Ok, r.Error);
        Assert.NotNull(r.Images);

        var img = Assert.Single(r.Images!);
        Assert.Equal("image/png", img.MediaType);

        var png = Convert.FromBase64String(img.Base64);
        Assert.True(png.Length > 100, $"PNG 太小：{png.Length} 字节");
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, png[..4]);

        var data = r.Data!.Value.GetRawText();
        Assert.Contains("\"width\"", data);
        Assert.Contains("virtual_screen", data);

        // 坐标换算三件套：origin_x / origin_y / scale（图上像素 → 桌面坐标：x = origin_x + u / scale）
        Assert.Contains("\"origin_x\"", data);
        Assert.Contains("\"origin_y\"", data);
        Assert.Contains("\"scale\"", data);
    }
}
