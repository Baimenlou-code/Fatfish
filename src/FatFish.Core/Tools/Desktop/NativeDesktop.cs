using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace FatFish.Core.Tools.Desktop;

/// <summary>
/// Windows 桌面原生能力封装（Computer Use 的底座，2026-12-15）：
///   截屏（GDI BitBlt → 自己写的 PNG 编码器，不依赖 System.Drawing）、
///   鼠标（SetCursorPos / SendInput）、键盘（SendInput，type 走 KEYEVENTF_UNICODE 支持中文）。
///
/// ★ 为什么不用 System.Drawing / Windows.Forms：
///   FatFish.Core 的目标框架是 net10.0（不带 -windows），要可跨平台编译、可单测。
///   引 System.Drawing.Common 会把整个内核钉死在 Windows 上，还得加 NuGet 包。
///   截屏要的只是 BitBlt + GetDIBits（gdi32 本来就在），PNG 编码用 BCL 自带的
///   ZLibStream + 手写 CRC32 / IHDR 就够 —— PNG 的最简结构只有 3 个 chunk。
///
/// ★ 坐标一律是「虚拟屏幕坐标」（多显示器时原点可能不是 0,0，x/y 可能为负），
///   与 cua_screenshot 返回的 virtual_screen 是同一套坐标系。
/// </summary>
internal static class DesktopNative
{
    // ---------------- user32 / gdi32 ----------------

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public INPUTUNION U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT p);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern short VkKeyScan(char ch);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(
        IntPtr hdcDest, int xDest, int yDest, int width, int height,
        IntPtr hdcSrc, int xSrc, int ySrc, uint rop);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(
        IntPtr hdc, IntPtr hBitmap, uint start, uint cLines, byte[] lpvBits,
        ref BITMAPINFO bmi, uint usage);

    // ---- DPI 感知 + 剪贴板（2026-12-15 从开源 Computer Use 实现学来的两条）----

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

    [DllImport("shcore.dll")]
    private static extern int SetProcessDpiAwareness(int awareness);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();

    [DllImport("user32.dll")]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll")]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;

    /// <summary>
    /// DPI 感知（静态构造时调一次）。
    /// ★ 不加这个：在 125% / 150% 显示缩放下，截图得到的尺寸和 SetCursorPos 用的坐标差一个缩放系数
    ///   （点击整体偏移）—— 这是 Windows 上 CUA 最常见的「每次点击都差一点」的原因
    ///   （realhands 的说明里点名了 SetProcessDpiAwareness(2)）。
    /// 优先 PER_MONITOR_AWARE_V2(-4)；老系统退 PER_MONITOR_AWARE(2)，再退 System(1)。
    /// </summary>
    static DesktopNative()
    {
        try
        {
            if (!SetProcessDpiAwarenessContext(new IntPtr(-4)))
            {
                try
                {
                    SetProcessDpiAwareness(2);
                }
                catch
                {
                    SetProcessDPIAware();
                }
            }
        }
        catch
        {
            // 无桌面 / 老系统：忽略 —— 坐标换算还有 scale 兜底
        }
    }

    private const uint SRCCOPY = 0x00CC0020;
    private const uint CAPTUREBLT = 0x40000000;

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;

    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private static readonly int InputSize = Marshal.SizeOf<INPUT>();

    // ---------------- 虚拟屏幕 ----------------

    public readonly record struct ScreenRect(int X, int Y, int Width, int Height);

    public static ScreenRect VirtualScreen()
    {
        // 76..79 = SM_XVIRTUALSCREEN / Y / CX / CY
        var x = GetSystemMetrics(76);
        var y = GetSystemMetrics(77);
        var w = GetSystemMetrics(78);
        var h = GetSystemMetrics(79);

        return new ScreenRect(x, y, Math.Max(0, w), Math.Max(0, h));
    }

    public static bool TryGetCursor(out int x, out int y)
    {
        if (GetCursorPos(out var p))
        {
            x = p.X;
            y = p.Y;
            return true;
        }

        x = y = 0;
        return false;
    }

    public static bool MoveCursor(int x, int y) => SetCursorPos(x, y);

    // ---------------- 截图 ----------------

    /// <summary>
    /// 抓取屏幕区域 → PNG 字节。传入的是桌面绝对坐标（虚拟屏幕坐标系）。
    /// <paramref name="maxWidth"/> &gt; 0 时把结果按比例缩到该宽度以内（省带宽）。
    /// </summary>
    public static bool TryCapturePng(
        int x, int y, int width, int height, int maxWidth,
        out byte[] png, out int outW, out int outH, out string? error)
    {
        png = Array.Empty<byte>();
        outW = outH = 0;
        error = null;

        var vs = VirtualScreen();

        if (vs.Width <= 0 || vs.Height <= 0)
        {
            error = "读不到屏幕尺寸（没有交互式桌面？）";
            return false;
        }

        // 把请求区域夹进虚拟屏幕（至少 1×1）
        var left = Math.Max(x, vs.X);
        var top = Math.Max(y, vs.Y);
        var right = Math.Min(x + width, vs.X + vs.Width);
        var bottom = Math.Min(y + height, vs.Y + vs.Height);

        var w = right - left;
        var h = bottom - top;

        if (w <= 0 || h <= 0)
        {
            error = $"要截的区域是空的：请求 ({x},{y},{width},{height})，虚拟屏幕 ({vs.X},{vs.Y},{vs.Width},{vs.Height})";
            return false;
        }

        var hdcScreen = GetDC(IntPtr.Zero);

        if (hdcScreen == IntPtr.Zero)
        {
            error = "GetDC 失败";
            return false;
        }

        var hdcMem = IntPtr.Zero;
        var hbmp = IntPtr.Zero;
        var old = IntPtr.Zero;

        try
        {
            hdcMem = CreateCompatibleDC(hdcScreen);
            hbmp = CreateCompatibleBitmap(hdcScreen, w, h);

            if (hdcMem == IntPtr.Zero || hbmp == IntPtr.Zero)
            {
                error = "创建兼容位图失败（内存不足？）";
                return false;
            }

            old = SelectObject(hdcMem, hbmp);

            if (!BitBlt(hdcMem, 0, 0, w, h, hdcScreen, left, top, SRCCOPY | CAPTUREBLT))
            {
                error = $"BitBlt 失败（Win32 错误 {Marshal.GetLastWin32Error()}）";
                return false;
            }

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = w,
                    biHeight = -h, // 负数 = top-down（第 0 行是屏幕最上面）
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0, // BI_RGB
                },
            };

            var bgra = new byte[(long)w * h * 4 > int.MaxValue ? 0 : w * h * 4];

            if (bgra.Length == 0)
            {
                error = "区域过大";
                return false;
            }

            var lines = GetDIBits(hdcMem, hbmp, 0, (uint)h, bgra, ref bmi, 0);

            if (lines == 0)
            {
                error = "GetDIBits 失败";
                return false;
            }

            // BGRA → RGB（PNG 真彩 24 位）
            var rgb = new byte[w * h * 3];

            for (int i = 0, j = 0; i < bgra.Length; i += 4, j += 3)
            {
                rgb[j] = bgra[i + 2];
                rgb[j + 1] = bgra[i + 1];
                rgb[j + 2] = bgra[i];
            }

            // 太大的图先等比缩（视觉模型那边反正会缩到 ~1300 级，缩一缩省带宽与 token 传输）
            if (maxWidth > 0 && w > maxWidth)
            {
                var nw = maxWidth;
                var nh = Math.Max(1, (int)Math.Round(h * (double)nw / w));

                rgb = DownscaleArea(rgb, w, h, nw, nh);
                w = nw;
                h = nh;
            }

            png = PngEncoder.Encode(rgb, w, h);
            outW = w;
            outH = h;
            return true;
        }
        finally
        {
            if (old != IntPtr.Zero && hdcMem != IntPtr.Zero)
                SelectObject(hdcMem, old);

            if (hbmp != IntPtr.Zero)
                DeleteObject(hbmp);

            if (hdcMem != IntPtr.Zero)
                DeleteDC(hdcMem);

            ReleaseDC(IntPtr.Zero, hdcScreen);
        }
    }

    /// <summary>区域平均（box）下采样：比最近邻干净，又比双线性便宜。</summary>
    private static byte[] DownscaleArea(byte[] rgb, int w, int h, int nw, int nh)
    {
        var dst = new byte[nw * nh * 3];

        for (var ty = 0; ty < nh; ty++)
        {
            var sy0 = ty * h / nh;
            var sy1 = Math.Max(sy0 + 1, (ty + 1) * h / nh);

            for (var tx = 0; tx < nw; tx++)
            {
                var sx0 = tx * w / nw;
                var sx1 = Math.Max(sx0 + 1, (tx + 1) * w / nw);

                int sr = 0, sg = 0, sb = 0, n = 0;

                for (var sy = sy0; sy < sy1; sy++)
                {
                    var row = sy * w * 3;

                    for (var sx = sx0; sx < sx1; sx++)
                    {
                        var p = row + sx * 3;
                        sr += rgb[p];
                        sg += rgb[p + 1];
                        sb += rgb[p + 2];
                        n++;
                    }
                }

                var d = (ty * nw + tx) * 3;
                dst[d] = (byte)(sr / n);
                dst[d + 1] = (byte)(sg / n);
                dst[d + 2] = (byte)(sb / n);
            }
        }

        return dst;
    }

    // ---------------- 鼠标 ----------------

    public static bool Click(bool right = false, bool middle = false, int count = 1)
    {
        var down = middle ? MOUSEEVENTF_MIDDLEDOWN : right ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_LEFTDOWN;
        var up = middle ? MOUSEEVENTF_MIDDLEUP : right ? MOUSEEVENTF_RIGHTUP : MOUSEEVENTF_LEFTUP;

        for (var i = 0; i < Math.Max(1, count); i++)
        {
            if (SendMouse(down) == 0)
                return false;

            Thread.Sleep(20);

            if (SendMouse(up) == 0)
                return false;

            if (i + 1 < count)
                Thread.Sleep(60);
        }

        return true;
    }

    public static bool Scroll(int wheelDelta)
    {
        var inputs = new[]
        {
            new INPUT
            {
                type = INPUT_MOUSE,
                U = new INPUTUNION
                {
                    mi = new MOUSEINPUT
                    {
                        mouseData = unchecked((uint)wheelDelta),
                        dwFlags = MOUSEEVENTF_WHEEL,
                    },
                },
            },
        };

        return SendInput((uint)inputs.Length, inputs, InputSize) == inputs.Length;
    }

    /// <summary>
    /// 写系统剪贴板（CF_UNICODETEXT）—— 供 action=paste 用。
    /// ★ 为什么需要：不少应用（尤其游戏/自绘控件/部分 Electron 窗口）不认 KEYEVENTF_UNICODE 逐字输入，
    ///   中文用 SendInput 打进去会变成乱码或直接丢；开源实现（dsh-computer-use-mcp 等）统一走「剪贴板 + Ctrl+V」。
    /// 注意：会覆盖用户当前剪贴板内容（有副作用的动作，工具侧已标 HasSideEffects）。
    /// </summary>
    public static bool TrySetClipboardText(string text)
    {
        if (!OpenClipboard(IntPtr.Zero))
            return false;

        try
        {
            EmptyClipboard();

            var bytes = (text.Length + 1) * 2;
            var hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);

            if (hGlobal == IntPtr.Zero)
                return false;

            var ptr = GlobalLock(hGlobal);

            if (ptr == IntPtr.Zero)
            {
                GlobalFree(hGlobal);
                return false;
            }

            try
            {
                Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
                Marshal.WriteInt16(ptr, text.Length * 2, 0); // UTF-16 NUL
            }
            finally
            {
                GlobalUnlock(hGlobal);
            }

            if (SetClipboardData(CF_UNICODETEXT, hGlobal) == IntPtr.Zero)
            {
                GlobalFree(hGlobal);
                return false;
            }

            return true;
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static uint SendMouse(uint flags)
    {
        var inputs = new[]
        {
            new INPUT
            {
                type = INPUT_MOUSE,
                U = new INPUTUNION { mi = new MOUSEINPUT { dwFlags = flags } },
            },
        };

        return SendInput((uint)inputs.Length, inputs, InputSize);
    }

    // ---------------- 窗口（2026-12-15：cua_windows / cua_focus / cua_snapshot 用） ----------------

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, [Out] char[] lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const int SW_RESTORE = 9;

    public readonly record struct WindowInfo(
        IntPtr Hwnd, string Title, int Pid, string Process,
        int X, int Y, int Width, int Height, bool Foreground, bool Minimized);

    public static IntPtr ForegroundWindow() => GetForegroundWindow();

    /// <summary>枚举顶层可见窗口（Z 序，从上到下；跳过无标题、不可见、工具窗）。</summary>
    public static List<WindowInfo> ListWindows(int max = 60)
    {
        var list = new List<WindowInfo>();
        var fg = GetForegroundWindow();

        EnumWindows((hwnd, _) =>
        {
            if (list.Count >= max)
                return false;

            if (!IsWindowVisible(hwnd))
                return true;

            var len = GetWindowTextLengthW(hwnd);

            if (len <= 0)
                return true;

            var exStyle = GetWindowLongPtrW(hwnd, GWL_EXSTYLE).ToInt64();

            if ((exStyle & WS_EX_TOOLWINDOW) != 0)
                return true;

            var buf = new char[len + 2];
            GetWindowTextW(hwnd, buf, buf.Length);

            var title = new string(buf).TrimEnd('\0');

            if (string.IsNullOrWhiteSpace(title))
                return true;

            GetWindowRect(hwnd, out var r);
            var w = r.Right - r.Left;
            var h = r.Bottom - r.Top;

            if (w <= 0 || h <= 0)
                return true;

            GetWindowThreadProcessId(hwnd, out var pid);
            var proc = "?";

            try
            {
                proc = System.Diagnostics.Process.GetProcessById(pid).ProcessName;
            }
            catch
            {
                // 进程可能已经退出 —— 名字缺省即可
            }

            list.Add(new WindowInfo(hwnd, title, pid, proc, r.Left, r.Top, w, h, hwnd == fg, IsIconic(hwnd)));
            return true;
        }, IntPtr.Zero);

        return list;
    }

    /// <summary>
    /// 把窗口切到前台。失败常见原因：Windows 前台锁（只有前台进程才能改前台）。
    /// 通用绕过：先敲一下 Alt 让系统认作「用户在切窗口」，再 SetForegroundWindow。
    /// </summary>
    public static bool TryFocusWindow(IntPtr hwnd, out string? error)
    {
        error = null;

        if (hwnd == IntPtr.Zero)
        {
            error = "hwnd 为空";
            return false;
        }

        if (!IsWindowVisible(hwnd))
        {
            error = "窗口不可见";
            return false;
        }

        if (IsIconic(hwnd))
            ShowWindow(hwnd, SW_RESTORE);

        var alt = new[]
        {
            KeyInput(0x12, false, keyUp: false),
            KeyInput(0x12, false, keyUp: true),
        };
        SendInput((uint)alt.Length, alt, InputSize);

        BringWindowToTop(hwnd);
        SetForegroundWindow(hwnd);

        if (GetForegroundWindow() == hwnd)
            return true;

        Thread.Sleep(60);
        SetForegroundWindow(hwnd);
        Thread.Sleep(60);

        if (GetForegroundWindow() == hwnd)
            return true;

        error = "SetForegroundWindow 没生效（Windows 前台锁：只有当前前台进程才能把别的窗口置前）；" +
                "可以先让用户点一下目标窗口，或再试一次";
        return false;
    }

    // ---------------- 键盘 ----------------

    /// <summary>逐字符打进去（KEYEVENTF_UNICODE，支持中文等任意 Unicode）。返回成功送出的字符数。</summary>
    public static int TypeText(string text)
    {
        var sent = 0;

        foreach (var ch in text)
        {
            if (ch == '\r')
                continue;

            if (ch == '\n')
            {
                if (!TapKey(0x0D)) break;
                sent++;
                Thread.Sleep(6);
                continue;
            }

            if (ch == '\t')
            {
                if (!TapKey(0x09)) break;
                sent++;
                Thread.Sleep(6);
                continue;
            }

            var down = new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new INPUTUNION { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE } },
            };

            var up = new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new INPUTUNION { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } },
            };

            if (SendInput(1, new[] { down }, InputSize) == 0) break;
            if (SendInput(1, new[] { up }, InputSize) == 0) break;

            sent++;
            Thread.Sleep(5);
        }

        return sent;
    }

    /// <summary>常用按键名 → 虚拟键码（修饰键用左键版本）。</summary>
    private static readonly Dictionary<string, ushort> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0xA2, ["control"] = 0xA2,
        ["shift"] = 0xA0,
        ["alt"] = 0xA4,
        ["win"] = 0x5B, ["lwin"] = 0x5B,
        ["enter"] = 0x0D, ["return"] = 0x0D,
        ["esc"] = 0x1B, ["escape"] = 0x1B,
        ["tab"] = 0x09,
        ["space"] = 0x20,
        ["backspace"] = 0x08, ["bs"] = 0x08,
        ["delete"] = 0x2E, ["del"] = 0x2E,
        ["insert"] = 0x2D, ["ins"] = 0x2D,
        ["home"] = 0x24, ["end"] = 0x23,
        ["pageup"] = 0x21, ["pgup"] = 0x21,
        ["pagedown"] = 0x22, ["pgdn"] = 0x22,
        ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27,
        ["capslock"] = 0x14,
        ["printscreen"] = 0x2C, ["prtsc"] = 0x2C,
        ["pause"] = 0x13,
        ["apps"] = 0x5D,
        ["f1"] = 0x70, ["f2"] = 0x71, ["f3"] = 0x72, ["f4"] = 0x73,
        ["f5"] = 0x74, ["f6"] = 0x75, ["f7"] = 0x76, ["f8"] = 0x77,
        ["f9"] = 0x78, ["f10"] = 0x79, ["f11"] = 0x7A, ["f12"] = 0x7B,
    };

    /// <summary>需要 KEYEVENTF_EXTENDEDKEY 的键（方向键 / 编辑键 / 右-alt 那些）。</summary>
    private static readonly HashSet<ushort> ExtendedKeys = new()
    {
        0x2E, 0x2D, 0x24, 0x23, 0x21, 0x22, 0x26, 0x28, 0x25, 0x27, 0x2C, 0x5D,
    };

    /// <summary>
    /// 按一个按键或组合键，例如 "enter" / "ctrl+c" / "alt+tab" / "ctrl+shift+esc" / "f5"。
    /// 组合键：前面几段是修饰键（按下），最后一段是主键（点一下），然后按相反顺序抬起。
    /// </summary>
    public static bool TryPressCombo(string combo, out string? error)
    {
        error = null;

        var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (parts.Length == 0)
        {
            error = "keys 为空";
            return false;
        }

        var keys = new List<(ushort Vk, bool Extended)>();
        var needShift = false;

        foreach (var part in parts)
        {
            if (!TryResolveKey(part, out var vk, out var extended, out var shift, out var err))
            {
                error = err;
                return false;
            }

            keys.Add((vk, extended));
            needShift |= shift;
        }

        var modCount = keys.Count - 1;

        // 字符需要 shift 才打得出（比如 '+' '?'），且组合里没写 shift → 自动补一个 shift
        var addShift = needShift && !keys.Take(modCount).Any(k => k.Vk is 0xA0 or 0xA1);

        var inputs = new List<INPUT>(keys.Count * 2 + 2);

        if (addShift)
            inputs.Add(KeyInput(0xA0, extended: false, keyUp: false));

        for (var i = 0; i < modCount; i++)
            inputs.Add(KeyInput(keys[i].Vk, keys[i].Extended, keyUp: false));

        var main = keys[^1];
        inputs.Add(KeyInput(main.Vk, main.Extended, keyUp: false));
        inputs.Add(KeyInput(main.Vk, main.Extended, keyUp: true));

        for (var i = modCount - 1; i >= 0; i--)
            inputs.Add(KeyInput(keys[i].Vk, keys[i].Extended, keyUp: true));

        if (addShift)
            inputs.Add(KeyInput(0xA0, extended: false, keyUp: true));

        var arr = inputs.ToArray();
        var sent = SendInput((uint)arr.Length, arr, InputSize);

        if (sent != arr.Length)
        {
            error = $"SendInput 只送出了 {sent}/{arr.Length} 个事件（Win32 错误 {Marshal.GetLastWin32Error()}）";
            return false;
        }

        return true;
    }

    internal static bool TryResolveKey(
        string name, out ushort vk, out bool extended, out bool needsShift, out string? error)
    {
        vk = 0;
        extended = false;
        needsShift = false;
        error = null;

        if (NamedKeys.TryGetValue(name, out var named))
        {
            vk = named;
            extended = ExtendedKeys.Contains(named);
            return true;
        }

        if (name.Length == 1)
        {
            var scan = VkKeyScan(name[0]);

            if (scan == -1)
            {
                error = $"当前键盘布局打不出字符 '{name}'";
                return false;
            }

            vk = (ushort)(scan & 0xFF);
            needsShift = ((scan >> 8) & 1) != 0;
            return true;
        }

        error = $"认不得的按键名：{name}";
        return false;
    }

    private static INPUT KeyInput(ushort vk, bool extended, bool keyUp)
    {
        var flags = 0u;

        if (extended)
            flags |= KEYEVENTF_EXTENDEDKEY;

        if (keyUp)
            flags |= KEYEVENTF_KEYUP;

        return new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new INPUTUNION { ki = new KEYBDINPUT { wVk = vk, dwFlags = flags } },
        };
    }

    /// <summary>点一下某个虚拟键（按下 + 抬起，一次 SendInput 送完）。</summary>
    private static bool TapKey(ushort vk, bool extended = false)
    {
        var arr = new[]
        {
            KeyInput(vk, extended, keyUp: false),
            KeyInput(vk, extended, keyUp: true),
        };

        return SendInput((uint)arr.Length, arr, InputSize) == arr.Length;
    }

    // ---------------- PNG 编码器 ----------------

    /// <summary>
    /// 极简 PNG 编码（真彩 24 位，不压缩 filter）。PNG 的最简结构就三块：
    /// IHDR（宽高/位深/色彩类型）+ IDAT（zlib 压过的扫描行）+ IEND，每块带 CRC32。
    /// </summary>
    internal static class PngEncoder
    {
        public static byte[] Encode(byte[] rgb, int width, int height)
        {
            var stride = width * 3;
            var raw = new byte[height * (1 + stride)];

            for (var y = 0; y < height; y++)
            {
                raw[y * (1 + stride)] = 0; // 扫描行 filter 类型 0 = None
                Buffer.BlockCopy(rgb, y * stride, raw, y * (1 + stride) + 1, stride);
            }

            byte[] idat;

            using (var ms = new MemoryStream())
            {
                using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                    z.Write(raw, 0, raw.Length);

                idat = ms.ToArray();
            }

            using var outMs = new MemoryStream();
            outMs.Write(Signature);

            var ihdr = new byte[13];
            WriteBE(ihdr, 0, (uint)width);
            WriteBE(ihdr, 4, (uint)height);
            ihdr[8] = 8;  // bit depth
            ihdr[9] = 2;  // color type 2 = Truecolor(RGB)
            ihdr[10] = 0; // compression method
            ihdr[11] = 0; // filter method
            ihdr[12] = 0; // interlace method

            WriteChunk(outMs, "IHDR", ihdr);
            WriteChunk(outMs, "IDAT", idat);
            WriteChunk(outMs, "IEND", Array.Empty<byte>());

            return outMs.ToArray();
        }

        private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

        private static void WriteBE(byte[] buf, int off, uint v)
        {
            buf[off] = (byte)(v >> 24);
            buf[off + 1] = (byte)(v >> 16);
            buf[off + 2] = (byte)(v >> 8);
            buf[off + 3] = (byte)v;
        }

        private static void WriteChunk(Stream s, string type, byte[] data)
        {
            var len = new byte[4];
            WriteBE(len, 0, (uint)data.Length);
            s.Write(len);

            var typeBytes = Encoding.ASCII.GetBytes(type);
            s.Write(typeBytes);

            if (data.Length > 0)
                s.Write(data);

            var crc = Crc32(typeBytes, data);
            var crcBytes = new byte[4];
            WriteBE(crcBytes, 0, crc);
            s.Write(crcBytes);
        }

        private static readonly uint[] CrcTable = BuildCrcTable();

        private static uint[] BuildCrcTable()
        {
            var t = new uint[256];

            for (uint n = 0; n < 256; n++)
            {
                var c = n;

                for (var k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;

                t[n] = c;
            }

            return t;
        }

        private static uint Crc32(byte[] a, byte[] b)
        {
            var c = 0xFFFFFFFFu;

            foreach (var x in a)
                c = CrcTable[(c ^ x) & 0xFF] ^ (c >> 8);

            foreach (var x in b)
                c = CrcTable[(c ^ x) & 0xFF] ^ (c >> 8);

            return c ^ 0xFFFFFFFFu;
        }
    }
}
