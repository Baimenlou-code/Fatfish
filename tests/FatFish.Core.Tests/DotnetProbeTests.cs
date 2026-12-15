using System.Collections.Generic;
using FatFish.Core.Config;
using Xunit;

namespace FatFish.Core.Tests;

/// <summary>
/// 启动环境检查里「.NET SDK 在哪」的探测逻辑测试。
/// </summary>
/// <remarks>
/// 这次的教训是：**报错只说不存在，不说该去哪儿找**。
/// 所以这里锁两件事：
///   ① <c>--list-sdks</c> 的解析必须能把「只有运行时」的提示当成「没有 SDK」，不能当成有；
///   ② 候选路径的顺序必须是「用户级安装优先」—— 系统 PATH 里那个只有运行时，
///      照着它去编只会得到 "No .NET SDKs were found"。
/// </remarks>
public sealed class DotnetProbeTests
{
    [Fact]
    public void ParseSdkList_RealOutput_ReturnsVersions()
    {
        var output = "10.0.403 [C:\\Users\\me\\AppData\\Local\\Microsoft\\dotnet\\sdk]\n";

        Assert.Equal(["10.0.403"], DotnetProbe.ParseSdkList(output));
    }

    [Fact]
    public void ParseSdkList_MultipleSdks_KeepsOrder()
    {
        var output = """
            10.0.403 [C:\dotnet\sdk]
            9.0.100 [C:\dotnet\sdk]
            """;

        Assert.Equal(["10.0.403", "9.0.100"], DotnetProbe.ParseSdkList(output));
    }

    [Fact]
    public void ParseSdkList_NoSdkMessage_IsNotMistakenForAVersion()
    {
        // 这正是裸 dotnet 的真实输出：整句提示，一个版本号都没有
        Assert.Empty(DotnetProbe.ParseSdkList("No SDKs were found.\n"));
        Assert.Empty(DotnetProbe.ParseSdkList(string.Empty));
        Assert.Empty(DotnetProbe.ParseSdkList(null));
    }

    [Fact]
    public void ParseSdkList_IgnoresGarbageLines()
    {
        var output = "\n  \n[warning] something\n10.0.403 [C:\\dotnet\\sdk]\n";

        Assert.Equal(["10.0.403"], DotnetProbe.ParseSdkList(output));
    }

    [Fact]
    public void CandidatePaths_UserScopeComesBeforeSystemAndPath()
    {
        var list = DotnetProbe.CandidatePaths(
            localAppData: @"C:\Users\me\AppData\Local",
            programFiles: @"C:\Program Files",
            pathVariable: @"C:\Program Files\dotnet;C:\tools");

        Assert.Equal(@"C:\Users\me\AppData\Local\Microsoft\dotnet\dotnet.exe", list[0]);
        Assert.Equal(@"C:\Program Files\dotnet\dotnet.exe", list[1]);

        // PATH 里的重复项不再追加：同一个文件只出现一次
        Assert.Equal(1, list.Count(x => x.Equals(@"C:\Program Files\dotnet\dotnet.exe", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains(@"C:\tools\dotnet.exe", list);
    }

    [Fact]
    public void CandidatePaths_HandlesQuotedAndEmptyEntries()
    {
        var list = DotnetProbe.CandidatePaths(@"C:\L", @"C:\P", "\"C:\\a\";;");

        Assert.Contains(@"C:\a\dotnet.exe", list);
        Assert.DoesNotContain(string.Empty, list);
    }

    [Fact]
    public void CandidatePaths_NoPathVariable_StillHasTwoStandardCandidates()
    {
        var list = DotnetProbe.CandidatePaths(@"C:\L", @"C:\P", null);

        Assert.Equal(2, list.Count);
    }

    // ---------------------------------------------------------------- 结论文案（纯函数）

    [Fact]
    public void Decide_UserScopeSdk_IsReportedAsUserScopeInstall()
    {
        var result = DotnetProbe.Decide(
            [(@"C:\Users\me\AppData\Local\Microsoft\dotnet\dotnet.exe", new List<string> { "10.0.403" })],
            @"C:\Users\me\AppData\Local");

        Assert.True(result.HasSdk);
        Assert.Equal("10.0.403", result.SdkVersion);
        Assert.Equal(@"C:\Users\me\AppData\Local\Microsoft\dotnet\dotnet.exe", result.DotnetPath);
        Assert.Contains("用户级安装", result.Summary);
    }

    [Fact]
    public void Decide_SystemSdk_IsReportedAsSystemInstall()
    {
        var result = DotnetProbe.Decide(
            [(@"C:\Program Files\dotnet\dotnet.exe", new List<string> { "9.0.100" })],
            @"C:\Users\me\AppData\Local");

        Assert.True(result.HasSdk);
        Assert.Contains("系统安装", result.Summary);
    }

    [Fact]
    public void Decide_FirstCandidateWithSdkWins()
    {
        var result = DotnetProbe.Decide(
            [
                (@"C:\Program Files\dotnet\dotnet.exe", new List<string>()),              // 只有运行时
                (@"C:\Users\me\AppData\Local\Microsoft\dotnet\dotnet.exe", new List<string> { "10.0.403" }),
            ],
            @"C:\Users\me\AppData\Local");

        Assert.True(result.HasSdk);
        Assert.Equal(@"C:\Users\me\AppData\Local\Microsoft\dotnet\dotnet.exe", result.DotnetPath);
    }

    [Fact]
    public void Decide_OnlyRuntime_TellsWhereTheSdkActuallyIs()
    {
        // 这条是整个功能的意义所在：报错要顺带告诉人「去哪儿找」
        var result = DotnetProbe.Decide(
            [(@"C:\Program Files\dotnet\dotnet.exe", new List<string>())],
            @"C:\Users\me\AppData\Local");

        Assert.False(result.HasSdk);
        Assert.Contains("只有运行时", result.Summary);
        Assert.Contains("%LOCALAPPDATA%", result.Summary);
        Assert.Contains(@"C:\Program Files\dotnet\dotnet.exe", result.Summary);
    }

    [Fact]
    public void Decide_NoDotnetAtAll_SaysSoPlainly()
    {
        var result = DotnetProbe.Decide([], @"C:\Users\me\AppData\Local");

        Assert.False(result.HasSdk);
        Assert.Contains("找不到任何 dotnet.exe", result.Summary);
    }
}
