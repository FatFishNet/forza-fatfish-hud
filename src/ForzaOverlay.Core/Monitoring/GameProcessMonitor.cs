using System.Diagnostics;
using System.Runtime.InteropServices;
using ForzaOverlay.Core.Logging;
using ForzaOverlay.Core.State;

namespace ForzaOverlay.Core.Monitoring;

public sealed class GameProcessMonitor : IDisposable
{
    private static readonly (string Identifier, ForzaGameKind Kind)[] Games =
    [
        ("ForzaHorizon4", ForzaGameKind.ForzaHorizon4),
        ("ForzaHorizon5", ForzaGameKind.ForzaHorizon5),
        ("ForzaHorizon6", ForzaGameKind.ForzaHorizon6),
    ];

    private const int PollIntervalMs = 10000;
    private const int HandleRetryAttempts = 2;
    private const int HandleRetryDelayMs = 200;

    private readonly TelemetryStateManager _stateManager;
    private readonly SynchronizationContext? _callerContext;
    private readonly object _startGate = new();
    private Timer? _timer;
    private int _polling;
    private volatile bool _wasGameRunningLastCheck;
    private volatile IntPtr _gameWindowHandle;
    private volatile ForzaGameKind _gameKind;
    private volatile bool _disposed;
    private int _dispatcherSequence;

    public event Action<IntPtr, ForzaGameKind>? GameWindowHandleChanged;

    public GameProcessMonitor(TelemetryStateManager? stateManager = null)
    {
        _stateManager = stateManager ?? TelemetryStateManager.Instance;
        _callerContext = SynchronizationContext.Current;
    }

    public IntPtr GameWindowHandle => _gameWindowHandle;

    public void Start()
    {
        lock (_startGate)
        {
            if (_timer is not null)
            {
                return;
            }
            _timer = new Timer(OnPoll, null, TimeSpan.Zero, TimeSpan.FromMilliseconds(PollIntervalMs));
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Timer? timer;
        lock (_startGate)
        {
            timer = _timer;
            _timer = null;
        }
        timer?.Dispose();
    }

    private async void OnPoll(object? state)
    {
        if (_disposed || Interlocked.Exchange(ref _polling, 1) == 1)
        {
            return;
        }

        long pollStart = Stopwatch.GetTimestamp();
        try
        {
            (IntPtr gameHandle, ForzaGameKind gameKind, bool isGameRunning) = await CaptureGameWindowAsync();
            if (_disposed)
            {
                return;
            }

            if (isGameRunning && !_wasGameRunningLastCheck)
            {
                _stateManager.IsTelemetryEnabled = true;
            }
            else if (!isGameRunning && _wasGameRunningLastCheck)
            {
                _stateManager.IsTelemetryEnabled = false;
            }

            _wasGameRunningLastCheck = isGameRunning;

            await RefreshGameWindowHandleAsync(gameHandle, gameKind);
            Diagnostics.Write($"扫描: 运行中={isGameRunning} 类型={_gameKind}");
        }
        catch (Exception ex) when (IsProcessQueryFailure(ex))
        {
            Diagnostics.WriteException("进程扫描失败", ex);
        }
        finally
        {
            PerfRecorder.ReportScan((Stopwatch.GetTimestamp() - pollStart) * 1000.0 / Stopwatch.Frequency);
            Interlocked.Exchange(ref _polling, 0);
        }
    }

    private async Task RefreshGameWindowHandleAsync(IntPtr handle, ForzaGameKind kind)
    {
        if (_disposed || (handle == _gameWindowHandle && kind == _gameKind))
        {
            return;
        }

        _gameWindowHandle = handle;
        _gameKind = kind;
        await DispatchGameWindowHandleChangedAsync(handle, kind);
    }

    private async Task DispatchGameWindowHandleChangedAsync(IntPtr handle, ForzaGameKind kind)
    {
        Action<IntPtr, ForzaGameKind>? handlers = GameWindowHandleChanged;
        if (handlers is null)
        {
            return;
        }

        int sequence = Interlocked.Increment(ref _dispatcherSequence);
        if (_callerContext is not null && SynchronizationContext.Current != _callerContext)
        {
            _callerContext.Post(_ =>
            {
                if (_disposed || Volatile.Read(ref _dispatcherSequence) != sequence)
                {
                    return;
                }

                InvokeGameWindowHandleChanged(handle, kind);
            }, null);

            await Task.CompletedTask;
            return;
        }

        InvokeGameWindowHandleChanged(handle, kind);
        await Task.CompletedTask;
    }

    private void InvokeGameWindowHandleChanged(IntPtr handle, ForzaGameKind kind)
    {
        try
        {
            GameWindowHandleChanged?.Invoke(handle, kind);
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or UnauthorizedAccessException)
        {
            Diagnostics.WriteException("游戏窗口变更通知失败", ex);
        }
    }

    private static Task<(IntPtr Handle, ForzaGameKind Kind, bool Running)> CaptureGameWindowAsync()
    {
        (IntPtr handle, ForzaGameKind kind) = FindByWindowEnumeration();
        if (handle != IntPtr.Zero)
        {
            return Task.FromResult((handle, kind, true));
        }

        return CaptureAfterWindowEnumerationAsync();
    }

    private static async Task<(IntPtr Handle, ForzaGameKind Kind, bool Running)> CaptureAfterWindowEnumerationAsync()
    {
        (IntPtr handle, ForzaGameKind kind, bool processRunning) = await FindByProcessNameAsync();
        if (handle != IntPtr.Zero)
        {
            return (handle, kind, true);
        }

        (handle, kind, bool windowRunning) = await FindByWindowTitleAsync();
        return (handle, kind, processRunning || windowRunning);
    }

    private static (IntPtr Handle, ForzaGameKind Kind) FindByWindowEnumeration()
    {
        (IntPtr handle, ForzaGameKind kind) found = (IntPtr.Zero, ForzaGameKind.None);

        EnumWindows((hwnd, lParam) =>
        {
            if (!IsWindowVisible(hwnd))
            {
                return true;
            }

            int length = GetWindowTextLength(hwnd);
            if (length <= 0)
            {
                return true;
            }

            char[] buffer = new char[length + 1];
            if (GetWindowText(hwnd, buffer, buffer.Length) <= 0)
            {
                return true;
            }

            string title = new string(buffer).TrimEnd('\0');
            ForzaGameKind matched = MatchTitle(title);
            if (matched == ForzaGameKind.None)
            {
                return true;
            }

            _ = GetWindowThreadProcessId(hwnd, out uint processId);
            found = (hwnd, matched);
            return false;
        }, IntPtr.Zero);

        return found;
    }

    private static ForzaGameKind MatchTitle(string title)
    {
        string haystack = title.Replace(" ", string.Empty);
        foreach (var (identifier, gameKind) in Games)
        {
            if (haystack.Contains(identifier, StringComparison.OrdinalIgnoreCase))
            {
                return gameKind;
            }
        }

        return ForzaGameKind.None;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, [Out] char[] text, int maxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    private static async Task<(IntPtr Handle, ForzaGameKind Kind, bool Running)> FindByProcessNameAsync()
    {
        bool anyRunning = false;
        foreach (var (identifier, gameKind) in Games)
        {
            Process[]? processes = null;
            try
            {
                processes = Process.GetProcessesByName(identifier);
                anyRunning |= processes.Length > 0;
                if (processes.Length > 0)
                {
                    Diagnostics.Write($"发现同名进程: {identifier}，数量={processes.Length}");
                }

                foreach (Process process in processes)
                {
                    IntPtr handle = await ReadMainWindowHandleWithRetryAsync(process);
                    Diagnostics.Write($"进程 {identifier} 主窗口句柄={(handle == IntPtr.Zero ? "0" : $"0x{handle:X}")}");
                    if (handle != IntPtr.Zero)
                    {
                        return (handle, gameKind, true);
                    }
                }
            }
            catch (Exception ex) when (IsProcessQueryFailure(ex))
            {
                Diagnostics.WriteException($"查找同名进程失败: {identifier}", ex);
            }
            finally
            {
                if (processes is not null)
                {
                    foreach (Process process in processes)
                    {
                        process.Dispose();
                    }
                }
            }

            await Task.Yield();
        }

        return (IntPtr.Zero, ForzaGameKind.None, anyRunning);
    }

    private static async Task<(IntPtr Handle, ForzaGameKind Kind, bool Running)> FindByWindowTitleAsync()
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch (Exception ex) when (IsProcessQueryFailure(ex))
        {
            Diagnostics.WriteException("全进程枚举失败", ex);
            return (IntPtr.Zero, ForzaGameKind.None, false);
        }

        try
        {
            Diagnostics.Write("进入窗口标题扫描（全进程枚举）");
            foreach (Process process in processes)
            {
                ForzaGameKind kind = MatchGameKeywords(process);
                if (kind != ForzaGameKind.None)
                {
                    Diagnostics.Write($"窗口标题匹配: 进程={process.ProcessName} 类型={kind}");
                    IntPtr handle = ReadMainWindowHandle(process);
                    if (handle != IntPtr.Zero)
                    {
                        return (handle, kind, true);
                    }
                }

                await Task.Yield();
            }

            return (IntPtr.Zero, ForzaGameKind.None, false);
        }
        finally
        {
            foreach (Process process in processes)
            {
                process.Dispose();
            }
        }
    }

    private static async Task<IntPtr> ReadMainWindowHandleWithRetryAsync(Process process)
    {
        IntPtr handle = ReadMainWindowHandle(process);
        for (int attempt = 1; handle == IntPtr.Zero && attempt < HandleRetryAttempts; attempt++)
        {
            await Task.Delay(HandleRetryDelayMs);
            handle = ReadMainWindowHandle(process);
        }

        return handle;
    }

    private static IntPtr ReadMainWindowHandle(Process process)
    {
        try
        {
            process.Refresh();
            return process.MainWindowHandle;
        }
        catch (Exception ex) when (IsProcessQueryFailure(ex))
        {
            Diagnostics.WriteException("读取进程主窗口句柄失败", ex);
            return IntPtr.Zero;
        }
    }

    private static ForzaGameKind MatchGameKeywords(Process process)
    {
        try
        {
            string processName = process.ProcessName;
            string windowTitle;
            try
            {
                windowTitle = process.MainWindowTitle;
            }
            catch (Exception ex) when (IsProcessQueryFailure(ex))
            {
                Diagnostics.WriteException("读取进程窗口标题失败", ex);
                windowTitle = string.Empty;
            }

            string haystack = string.Concat(processName, " ", windowTitle).Replace(" ", string.Empty);
            foreach (var (identifier, gameKind) in Games)
            {
                if (haystack.Contains(identifier, StringComparison.OrdinalIgnoreCase))
                {
                    return gameKind;
                }
            }
        }
        catch (Exception ex) when (IsProcessQueryFailure(ex))
        {
            Diagnostics.WriteException("匹配游戏进程名称与窗口标题失败", ex);
        }

        return ForzaGameKind.None;
    }

    private static bool IsProcessQueryFailure(Exception exception)
    {
        // Process 在目标进程退出、无权限或窗口已销毁时会抛出这些异常；其余编程错误不吞。
        return exception is InvalidOperationException
            or UnauthorizedAccessException
            or System.Security.SecurityException;
    }
}
