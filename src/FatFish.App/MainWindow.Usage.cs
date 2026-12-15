using System.Windows;

namespace FatFish.App;

/// <summary>
/// 主窗口的「用量账单」入口。
/// </summary>
/// <remarks>
/// ★ 为什么单独开一个 partial 文件：<c>MainWindow.xaml.cs</c> 已经 2800 行了，
///   而这块东西和「发消息、装配界面、事件泵」没有任何关系，塞进去只会让「账单窗口在哪」更难找。
///
/// ★ 为什么是非模态且只留一份：看账单的时候经常要翻会话核对「那天到底在干嘛」，
///   模态窗会把主窗口冻住；同一时刻开两个账单窗口又会各自去拉一遍导出（几十 KB ZIP），没必要。
/// </remarks>
public partial class MainWindow
{
    private UsageWindow? _usageWindow;

    /// <summary>工具栏「用量账单」按钮：打开 DeepSeek 官方用量窗口。</summary>
    private void OnOpenUsage(object sender, RoutedEventArgs e)
    {
        if (_guard is null)
            return;

        if (_usageWindow is not null)
        {
            _usageWindow.Activate();
            return;
        }

        var window = new UsageWindow(_guard.Root) { Owner = this };

        window.Closed += (_, _) => _usageWindow = null;

        _usageWindow = window;
        window.Show();
        window.Activate();

        Log("已打开用量账单窗口（数据源：platform.deepseek.com 官方导出）");
    }
}
