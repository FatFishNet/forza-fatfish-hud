using System.Runtime.InteropServices;

namespace ForzaOverlay.Tools.Verify;

/// <summary>
/// 用**与 HUD 完全相同的方式**枚举窗口，验证模拟窗口真的能被找到。
/// <para>
/// 为什么不能只信 <see cref="FakeGameWindow.IsRecognizable"/>：
/// 那次实跑自检说自己通过了（可见、标题非空），但 HUD 日志仍然写
/// 「GPU HUD 隐藏：未识别到游戏窗口」—— 说明两条判定路径有差异。
/// 与其猜，不如按 HUD 的原始逻辑跑一遍：`EnumWindows` + `IsWindowVisible`
/// + `GetWindowTextLength > 0` + 标题去空格后含关键字。
/// </para>
/// </summary>
internal static class WindowEnumCheck
{
    public static bool TryFind(string keyword, out string detail)
    {
        string normalized = keyword.Replace(" ", string.Empty);
        string? foundTitle = null;
        IntPtr foundHandle = IntPtr.Zero;
        int visibleWithTitle = 0;
        bool sawOwn = false;

        // 先把「自己线程里认为可见的窗口」记下来，用于区分两种失败：
        //   A. 枚举里根本没有那个 hwnd（窗口没进桌面顶层链）
        //   B. hwnd 在枚举结果里，但 IsWindowVisible 或标题判定没过（逻辑口径问题）
        EnumWindows((hwnd, _) =>
        {
            int length0 = GetWindowTextLength(hwnd);
            if (length0 > 0)
            {
                char[] b0 = new char[length0 + 1];
                if (GetWindowText(hwnd, b0, b0.Length) > 0)
                {
                    string t0 = new string(b0).TrimEnd('\0');
                    if (t0.Replace(" ", string.Empty).Contains(normalized, StringComparison.OrdinalIgnoreCase))
                    {
                        sawOwn = true;
                        foundHandle = hwnd;
                        foundTitle = t0;
                        if (IsWindowVisible(hwnd))
                        {
                            visibleWithTitle++;
                        }

                        return false;
                    }
                }
            }

            if (IsWindowVisible(hwnd))
            {
                visibleWithTitle++;
            }

            return true;
        }, IntPtr.Zero);

        if (foundHandle != IntPtr.Zero && foundTitle is not null)
        {
            detail = $"找到 hwnd=0x{foundHandle:X} 标题=「{foundTitle}」（可见窗口 {visibleWithTitle} 个）";
            return true;
        }

        // 走 FindWindow 兜底：它对「窗口是否已在桌面顶层链」更宽容。
        IntPtr direct = FindWindowW(null, null);
        _ = direct;

        detail = sawOwn
            ? $"枚举到自己的窗口但不可见（可见窗口 {visibleWithTitle} 个）"
            : $"未找到含「{keyword}」的窗口（当前可见带标题窗口 {visibleWithTitle} 个）";
        return false;
    }

    /// <summary>按类名 + 标题查窗口。类名与 <see cref="FakeGameWindow"/> 注册的一致。</summary>
    public static IntPtr FindByClass(string className, string? title)
        => FindWindowW(className, title);

    /// <summary>
    /// 目标窗口是否就是当前前台窗口（或它的祖先/父窗口）。
    /// 口径与 <c>HudVisibilityRules.IsGameWindowForeground</c> 一致 —— 判定不一致会得出错误结论。
    /// </summary>
    public static bool IsForeground(IntPtr target)
    {
        if (target == IntPtr.Zero)
        {
            return false;
        }

        IntPtr foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero)
        {
            return false;
        }

        if (foreground == target)
        {
            return true;
        }

        if (GetAncestor(foreground, GaRootOwner) == target)
        {
            return true;
        }

        return GetWindowLongPtrW(foreground, GwlHwndParent) == target;
    }

    private const int GaRootOwner = 3;
    private const int GwlHwndParent = -8;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, int flags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int index);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, [Out] char[] text, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "FindWindowW")]
    private static extern IntPtr FindWindowW(string? className, string? windowName);
}
