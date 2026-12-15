using System.ComponentModel;
using System.Diagnostics;
using System.Windows;

namespace FatFish.App;

/// <summary>
/// 登录态失效时的提示小窗：把用户送到登录页，回来点「我已登录，重新取」。
/// </summary>
/// <remarks>
/// ★ 契约只有一条：<c>ShowDialog() == true</c> 表示「用户说他已经登录好了」，
///   调用方据此重扫浏览器里的 userToken。<see cref="LoginUrl"/> 故意做成常量，
///   将来平台换地址只改一处。
/// ★ 打开窗口时自动送一次登录页：用户在小窗里只需要做一件事（登录），
///   不用再去菜单里找入口。送不出去（没有默认浏览器）也不算错 —— 窗口上有按钮。
/// </remarks>
public partial class LoginRequiredWindow : Window
{
    /// <summary>控制台地址：登录之后 localStorage 里才会重新出现 userToken。</summary>
    public const string LoginUrl = "https://platform.deepseek.com";

    public LoginRequiredWindow()
    {
        InitializeComponent();

        Loaded += (_, _) => OpenLoginPage();
    }

    private void OnOpenLogin(object sender, RoutedEventArgs e) => OpenLoginPage();

    private void OnRetry(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    private static void OpenLoginPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(LoginUrl) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // 没有默认浏览器 / 被策略拦住：不弹二次错误，窗口上还有按钮
        }
    }
}
