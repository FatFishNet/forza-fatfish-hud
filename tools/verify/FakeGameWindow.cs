using System.IO;
using System.Windows.Forms;

namespace ForzaOverlay.Tools.Verify;

/// <summary>
/// 伪造一个「游戏窗口」，让 HUD 愿意显示。
/// <para>
/// 为什么可以这么简单：`GameProcessMonitor.FindByWindowEnumeration` 的识别条件只有三条 ——
/// 窗口可见、标题非空、**标题去掉空格后包含 `ForzaHorizon6`**。
/// 它不看进程名、不看窗口类名、不看是不是真游戏。
/// </para>
/// <para>
/// 再配合 `AppSettings.AlwaysShowHud = true`（默认值就是 true），
/// `HudVisibilityRules` 里「驾驶状态」与「时速门槛」两道闸都会被跳过，
/// 只剩「窗口存在 + 未最小化 + 在前台」这三条，普通窗口就能全部满足。
/// </para>
/// <para>
/// **为什么用 WinForms 而不是手写 CreateWindowEx**（2026-11-30 实跑教训）：
/// 手写的 P/Invoke 版本能建出窗口、`IsWindowVisible` 也返回 true，
/// 但它**进不了桌面的顶层窗口链** —— 别的进程 `EnumWindows` 里根本枚举不到，
/// HUD 因此一直报「未识别到游戏窗口」，而自检却显示「可见」。
/// 换成 WinForms `Form` 后实测：创建前匹配数 0、创建后 1，立刻正常。
/// </para>
/// </summary>
internal sealed class FakeGameWindow : IDisposable
{
    /// <summary>标题刻意带上 Forza 与 Horizon 关键字，空格会被识别逻辑忽略。</summary>
    private const string DefaultTitle = "Forza Horizon 6";

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new(false);
    private Form? _form;
    private string? _error;

    public FakeGameWindow(string title = DefaultTitle)
    {
        Title = title;

        // WinForms 窗口必须有自己的 STA 消息循环。
        _thread = new Thread(RunMessageLoop)
        {
            IsBackground = true,
            Name = "FakeGameWindow",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public string Title { get; }

    /// <summary>窗口句柄；创建失败时为 <see cref="IntPtr.Zero"/>。</summary>
    public IntPtr Handle
    {
        get
        {
            _ready.Wait(TimeSpan.FromSeconds(10));
            return _form?.Handle ?? IntPtr.Zero;
        }
    }

    /// <summary>创建失败时的原因，供上层报错。</summary>
    public string? Error => _error;

    /// <summary>把窗口提到前台并激活 —— HUD 的显隐判定要求它在前台。</summary>
    /// <remarks>
    /// <para>
    /// 单纯调 <c>SetForegroundWindow</c> 在后台进程里**会被系统拒绝**：
    /// Windows 有「前台锁定」（Foreground Lock），非用户操作的窗口不允许抢占前台。
    /// 实测表现就是 `SetForegroundWindow` 不报错、窗口也确实被激活了一瞬间，
    /// 但 `GetForegroundWindow()` 仍然返回别的窗口 —— HUD 因此一直判「游戏不在前台」。
    /// </para>
    /// <para>
    /// 绕法是 **AttachThreadInput**：把自己的输入队列临时挂到当前前台窗口所在线程上，
    /// 让系统认为「是我们自己在切换前台」，此时 SetForegroundWindow 才会生效。
    /// 用完必须立刻 Detach，否则会牵连两个线程的输入处理。
    /// </para>
    /// <para>
    /// 前提：运行期间用户不碰键鼠。任何真实输入都会把前台抢回去，
    /// 这是用户明确同意过的条件（「干活的时候我不会突然抢鼠标键盘」）。
    /// </para>
    /// </remarks>
    public bool BringToFront()
    {
        Form? form = _form;
        if (form is null || form.IsDisposed)
        {
            return false;
        }

        try
        {
            IntPtr hwnd = form.Handle;

            form.Invoke(() =>
            {
                form.WindowState = FormWindowState.Normal;
                form.Show();
            });

            ForceForeground(hwnd);
            return WaitUntilForeground(hwnd);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
            or System.Runtime.InteropServices.ExternalException)
        {
            _error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 用 AttachThreadInput 抢占前台。
    /// 参考做法：先挂到「当前前台窗口」的线程，再 SetForegroundWindow，最后立刻 Detach。
    /// </summary>
    private static void ForceForeground(IntPtr hwnd)
    {
        IntPtr foreground = GetForegroundWindow();
        uint foregroundThread = foreground == IntPtr.Zero
            ? 0
            : GetWindowThreadProcessId(foreground, out _);

        uint currentThread = GetCurrentThreadId();
        bool attached = false;

        if (foregroundThread != 0 && foregroundThread != currentThread)
        {
            attached = AttachThreadInput(foregroundThread, currentThread, true);
        }

        try
        {
            // 先最小化再还原：有些系统状态下这样能可靠地夺回前台。
            ShowWindow(hwnd, SwRestore);
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
            SetActiveWindow(hwnd);
            SetFocus(hwnd);
        }
        finally
        {
            if (attached)
            {
                AttachThreadInput(foregroundThread, currentThread, false);
            }
        }
    }

    /// <summary>等前台真的切过来；系统有时会延后几十毫秒。</summary>
    private static bool WaitUntilForeground(IntPtr hwnd)
    {
        for (int i = 0; i < 40; i++)
        {
            IntPtr foreground = GetForegroundWindow();
            if (foreground == hwnd)
            {
                return true;
            }

            // 有些环境下前台会是我们的某个子窗口。
            if (foreground != IntPtr.Zero && GetAncestor(foreground, GaRootOwner) == hwnd)
            {
                return true;
            }

            Thread.Sleep(25);
        }

        return false;
    }

    private const int GaRootOwner = 3;
    private const int SwRestore = 9;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SetActiveWindow(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, int flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    public void Dispose()
    {
        Form? form = _form;
        if (form is not null && !form.IsDisposed)
        {
            try
            {
                form.Invoke(() => form.Close());
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                or System.Runtime.InteropServices.ExternalException)
            {
                // 线程可能已退出，忽略。
            }
        }

        _thread.Join(TimeSpan.FromSeconds(5));
        _ready.Dispose();
    }

    private void RunMessageLoop()
    {
        try
        {
            Application.EnableVisualStyles();

            Form form = new()
            {
                Text = Title,
                Width = 1280,
                Height = 720,
                StartPosition = FormStartPosition.Manual,
                // 放在左上角，避免盖住 HUD 常见位置（HUD 布局多在屏幕下半或居中）。
                Location = new System.Drawing.Point(20, 20),
                BackColor = System.Drawing.Color.Black,
                FormBorderStyle = FormBorderStyle.Sizable,
            };

            // 关键：窗口句柄在 Show 之后才真正创建，Handle 属性会强制提前创建。
            _ = form.Handle;
            form.Show();
            _form = form;
            _ready.Set();

            Application.Run(form);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.ExternalException
            or ArgumentException or NotSupportedException)
        {
            _error = ex.Message;
        }
        finally
        {
            _ready.Set();
        }
    }
}
