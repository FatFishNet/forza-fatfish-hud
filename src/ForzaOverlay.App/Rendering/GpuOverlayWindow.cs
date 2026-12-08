using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using ForzaOverlay.Core.Logging;
using SharpGen.Runtime;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace ForzaOverlay.App.Rendering;

/// <summary>
/// 基于 D3D11 + Direct2D + DirectComposition 的透明覆盖窗口。
/// 绘制全部发生在 GPU 上，避免 WPF AllowsTransparency 的软件渲染瓶颈。
/// </summary>
public sealed class GpuOverlayWindow : IDisposable
{
    private const int PrimaryScreenWidth = 0;
    private const int PrimaryScreenHeight = 1;

    private const uint WsPopup = 0x80000000;
    private const uint WsExNoRedirectionBitmap = 0x00200000;
    private const uint WsExLayered = 0x00080000;
    private const uint WsExTopmost = 0x00000008;
    private const uint WsExTransparent = 0x00000020;
    private const uint WsExNoActivate = 0x08000000;
    private const uint WsExToolwindow = 0x00000080;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNomove = 0x0002;
    private const uint SwpNosize = 0x0001;
    private const int SwHide = 0;
    private const int SwShow = 5;
    private static readonly IntPtr HwndTopmost = new(-1);

    private readonly WndProcDelegate _wndProc;

    private const int D2DErrRecreateTarget = unchecked((int)0x8899000C);
    private const int DxgiErrorDeviceRemoved = unchecked((int)0x887A0005);
    private const int DxgiErrorDeviceReset = unchecked((int)0x887A0007);
    private const uint WmAppQuit = 0x8001;
    private const int InitialRecoveryDelayMs = 100;
    private const int MaxRecoveryDelayMs = 5000;

    private Thread? _messageThread;
    private Thread? _renderThread;
    private volatile bool _running;
    private readonly ManualResetEventSlim _stopEvent = new(false);
    private int _disposed;
    private bool _recoveryPending;
    private int _recoveryDelayMs = InitialRecoveryDelayMs;
    private long _nextRecoveryAttemptTick;
    private IntPtr _hwnd;
    private int _width;
    private int _height;

    private ID3D11Device1? _device;
    private ID3D11DeviceContext1? _context;
    private IDXGISwapChain1? _swapChain;
    private IDCompositionDevice? _compositionDevice;
    private IDCompositionTarget? _compositionTarget;
    private IDCompositionVisual? _compositionVisual;
    private ID2D1Factory1? _d2dFactory;
    private ID2D1RenderTarget? _d2dRenderTarget;

    private volatile bool _visible;
    private volatile bool _followPacketRate;
    private volatile int _refreshIntervalMs = 16;
    private IntPtr _waitTimer;
    private bool _endDrawErrorLogged;
    private double _fps;
    private double _lastDrawMs;
    private double _lastPresentMs;

    public double Fps => Volatile.Read(ref _fps);

    /// <summary>设备相关资源已释放；订阅方必须清理所有绑定旧 Direct2D 设备的缓存。</summary>
    public event Action? DeviceResourcesReleased;

    /// <summary>初始化时选中的显卡名称，写入性能日志的环境头。</summary>
    public string AdapterName { get; private set; } = "unknown";

    /// <summary>渲染线程与消息线程均已退出，设备与场景资源可安全释放。</summary>
    public bool IsDisposedSafely => _renderThread is null && _messageThread is null;

    /// <summary>每帧回调，参数为 D2D 设备上下文与帧间隔秒数。回调在渲染线程执行。</summary>
    public event Action<ID2D1RenderTarget, double>? Render;

    /// <summary>窗口隐藏时的空闲回调，用于继续拉取遥测数据（不绘制）。</summary>
    public event Action? IdleTick;

    /// <summary>每帧调用，返回是否收到新的遥测包；用于「以游戏发包为准」模式。</summary>
    public event Func<bool>? HasNewPacket;

    public void SetRefreshMode(int intervalMs, bool followPacketRate)
    {
        _refreshIntervalMs = Math.Max(0, intervalMs);
        _followPacketRate = followPacketRate;
    }

    public GpuOverlayWindow()
    {
        _wndProc = WndProc;
    }

    public bool Start()
    {
        _waitTimer = CreateWaitableTimerExW(IntPtr.Zero, null, 0x00000002, 0x1F0003);

        _width = GetSystemMetrics(PrimaryScreenWidth);
        _height = GetSystemMetrics(PrimaryScreenHeight);

        WNDCLASSEXW wc = new()
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            style = 0x0020 | 0x0002 | 0x0001,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = GetModuleHandleW(null),
            hbrBackground = IntPtr.Zero,
            lpszClassName = "ForzaOverlayGpuWindow",
        };

        if (RegisterClassExW(ref wc) == 0)
        {
            return false;
        }

        _hwnd = CreateWindowExW(
            WsExNoRedirectionBitmap | WsExLayered | WsExTopmost | WsExTransparent | WsExNoActivate | WsExToolwindow,
            "ForzaOverlayGpuWindow",
            "ForzaOverlay GPU",
            WsPopup,
            0,
            0,
            _width,
            _height,
            IntPtr.Zero,
            IntPtr.Zero,
            GetModuleHandleW(null),
            IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            return false;
        }

        if (!InitializeD3D())
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
            return false;
        }

        _running = true;

        _messageThread = new Thread(MessageLoop)
        {
            IsBackground = true,
            Name = "ForzaOverlay.GpuMessage",
        };
        _messageThread.Start();

        _renderThread = new Thread(RenderLoop)
        {
            IsBackground = true,
            Name = "ForzaOverlay.GpuRender",
        };
        _renderThread.Start();

        return true;
    }

    private void MessageLoop()
    {
        while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.message == WmAppQuit)
            {
                return;
            }

            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    private void WaitFor(double seconds)
    {
        if (seconds <= 0)
        {
            return;
        }

        // 2026-12-09：计时基准必须用 Stopwatch，**不能用 Environment.TickCount64**。
        // TickCount64 的精度是系统时钟节拍（本机实测 15.6ms 一跳），拿它去算 16.5ms
        // 的等待期限，剩余量会在 15.6 / 16.5 / 31.2 之间跳变；一旦算成 31.2ms 就多睡
        // 整整一帧，实测 frame_p50 在 60fps（15.4~17.4ms）与掉帧（33.3~33.5ms）之间摆动，
        // 而掉帧时 draw_p99 仅 2.7ms —— 掉帧全来自等待，不是渲染慢。
        double deadline = Stopwatch.GetTimestamp() + (seconds * Stopwatch.Frequency);
        while (_running && !_stopEvent.IsSet)
        {
            double remaining = (deadline - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
            if (remaining <= 0)
            {
                return;
            }

            // 短时、可取消地等待，避免渲染线程退出被最多一个刷新周期拖住。
            if (_waitTimer == IntPtr.Zero)
            {
                Thread.Sleep((int)Math.Clamp(remaining, 1, 50));
                continue;
            }

            // remaining 单位是**毫秒**（deadline 由 seconds * 1000 得来），
            // SetWaitableTimerEx 的 lpDueTime 单位是负的 **100ns**，所以毫秒 × 10_000。
            // 2026-12-09 修复：此处原写作 Math.Min(remaining, 0.050) * 10_000_000，
            // 把毫秒当成秒来钳位与换算 —— remaining 恒 ≥ 1，Math.Min 永远取 0.050，
            // 于是任何等待都被拉成整整 50ms。三个刷新选项（60/30/发包）全部退化为
            // 19.5fps，而 draw_p99 仅 2.5ms，表现为「HUD 很省 CPU 但只有 19 帧」。
            long due = -(long)(Math.Min(remaining, 50.0) * 10_000);
            if (SetWaitableTimerEx(_waitTimer, ref due, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0))
            {
                _ = WaitForSingleObject(_waitTimer, 50);
            }
            else
            {
                Thread.Sleep((int)Math.Clamp(remaining, 1, 50));
            }
        }
    }

    private void RenderLoop()
    {
        Stopwatch clock = Stopwatch.StartNew();
        double previous = 0;
        double lastRender = 0;
        int frames = 0;
        double fpsAccumulator = 0;

        while (_running)
        {
            if (_recoveryPending)
            {
                TryRecoverD3D();
                if (!_recoveryPending)
                {
                    previous = clock.Elapsed.TotalSeconds;
                    lastRender = previous;
                }
            }

            if (!_visible)
            {
                try
                {
                    IdleTick?.Invoke();
                }
                catch (Exception ex) when (ex is COMException
                    or SharpGenException
                    or InvalidOperationException
                    or IOException)
                {
                    Diagnostics.WriteException("GPU 空闲回调异常", ex);
                }

                WaitFor(0.010);
                continue;
            }

            if (_recoveryPending)
            {
                WaitFor(_recoveryDelayMs / 1000.0);
                continue;
            }

            double now = clock.Elapsed.TotalSeconds;
            bool hasNewPacket = HasNewPacket?.Invoke() ?? false;

            if (_followPacketRate)
            {
                if (!hasNewPacket)
                {
                    WaitFor(0.002);
                    continue;
                }
            }
            else
            {
                double target = _refreshIntervalMs <= 16 ? 0.0165 : 0.0330;
                double wait = target - (now - lastRender);
                if (wait > 0.0005)
                {
                    WaitFor(wait);
                    continue;
                }
            }

            double delta = now - previous;
            previous = now;
            lastRender = now;

            try
            {
                RenderFrame(delta);
                ForzaOverlay.App.Services.PerformanceMonitor.Tick();
                PerfRecorder.OnFrame(delta * 1000.0, _lastDrawMs, _lastPresentMs, _visible);
                frames++;
            }
            catch (Exception ex) when (ex is COMException
                or SharpGenException
                or InvalidOperationException
                or IOException
                or UnauthorizedAccessException
                or Win32Exception)
            {
                // SharpGenException 是 Vortice 所有创建类 API（CreateSolidColorBrush /
                // CreatePathGeometry / CreateCompatibleRenderTarget / CreateSwapChainForComposition…）
                // 失败时抛的类型，它直接继承 Exception、不是 COMException，
                // 漏掉它异常会逃出渲染线程 → HUD 冻结且不再重建。
                Diagnostics.WriteException("GPU 渲染帧异常", ex);
                ScheduleD3DRecovery(ex);
                WaitFor(0.200);
            }

            fpsAccumulator += delta;
            if (fpsAccumulator >= 1.0)
            {
                Volatile.Write(ref _fps, frames / fpsAccumulator);
                frames = 0;
                fpsAccumulator = 0;
            }
        }
    }

    [SuppressMessage("Reliability", "CA2000",
        Justification = "COM wrapper ownership transferred to this instance's D3D fields and released by ReleaseD3DResources.")]
    private bool InitializeD3D()
    {
        try
        {
            using IDXGIFactory2 factory = DXGI.CreateDXGIFactory1<IDXGIFactory2>();

            using IDXGIAdapter1 adapter = GetHardwareAdapter(factory);
            AdapterName = adapter.Description1.Description;
            Vortice.Direct3D.FeatureLevel[] featureLevels =
            [
                (Vortice.Direct3D.FeatureLevel)45312, // 11.1
                (Vortice.Direct3D.FeatureLevel)45056, // 11.0
                (Vortice.Direct3D.FeatureLevel)41216, // 10.1
                (Vortice.Direct3D.FeatureLevel)40960, // 10.0
            ];

            var result = D3D11.D3D11CreateDevice(
                adapter,
                Vortice.Direct3D.DriverType.Unknown,
                DeviceCreationFlags.BgraSupport,
                featureLevels,
                out ID3D11Device rawDevice,
                out Vortice.Direct3D.FeatureLevel _,
                out ID3D11DeviceContext rawContext);

            if (result.Failure)
            {
                ForzaOverlay.Core.Logging.Diagnostics.Write("GPU 覆盖层初始化失败: D3D11CreateDevice 返回 " + result);
                return false;
            }

            _device = rawDevice.QueryInterface<ID3D11Device1>();
            _context = rawContext.QueryInterface<ID3D11DeviceContext1>();
            rawDevice.Dispose();
            rawContext.Dispose();

            SwapChainDescription1 description = new()
            {
                Width = (uint)_width,
                Height = (uint)_height,
                Format = Format.B8G8R8A8_UNorm,
                BufferCount = 2,
                BufferUsage = Usage.RenderTargetOutput,
                SampleDescription = SampleDescription.Default,
                Scaling = Scaling.Stretch,
                SwapEffect = SwapEffect.FlipSequential,
                AlphaMode = Vortice.DXGI.AlphaMode.Premultiplied,
                Flags = SwapChainFlags.None,
            };

            _swapChain = factory.CreateSwapChainForComposition(_device, description);

            using IDXGIDevice dxgiDevice = _device.QueryInterface<IDXGIDevice>();
            _compositionDevice = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
            _compositionDevice.CreateTargetForHwnd(_hwnd, true, out _compositionTarget);

            _compositionVisual = _compositionDevice.CreateVisual();
            _compositionVisual.SetContent(_swapChain);
            _compositionTarget.SetRoot(_compositionVisual);
            _compositionDevice.Commit();

            _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>();

            using (IDXGISurface surface = _swapChain.GetBuffer<IDXGISurface>(0))
            {
                _d2dRenderTarget = _d2dFactory.CreateDxgiSurfaceRenderTarget(
                    surface,
                    new RenderTargetProperties
                    {
                        PixelFormat = new PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
                        Type = RenderTargetType.Hardware,
                    });

                _d2dRenderTarget.TextAntialiasMode = TextAntialiasMode.Grayscale;
            }

            return true;
        }
        catch (Exception ex) when (ex is COMException or SharpGenException
            or IOException or InvalidOperationException
            or UnauthorizedAccessException or Win32Exception)
        {
            // 设备重建失败必须落在这里而不是冒出去，否则 TryRecoverD3D 的退避就不生效了。
            ForzaOverlay.Core.Logging.Diagnostics.Write("GPU 覆盖层初始化失败: " + ex);
            return false;
        }
    }

    [SuppressMessage("Reliability", "CA2000",
        Justification = "Returned adapter ownership transferred to InitializeD3D, which disposes it after creating the device.")]
    private static IDXGIAdapter1 GetHardwareAdapter(IDXGIFactory2 factory)
    {
        using IDXGIFactory6? factory6 = factory.QueryInterfaceOrNull<IDXGIFactory6>();
        if (factory6 is not null)
        {
            for (uint index = 0; factory6.EnumAdapterByGpuPreference(index, GpuPreference.HighPerformance, out IDXGIAdapter1? adapter).Success && adapter is not null; index++)
            {
                if ((adapter.Description1.Flags & AdapterFlags.Software) == AdapterFlags.None)
                {
                    return adapter;
                }

                adapter.Dispose();
            }
        }

        for (uint index = 0; factory.EnumAdapters1(index, out IDXGIAdapter1? adapter).Success && adapter is not null; index++)
        {
            if ((adapter.Description1.Flags & AdapterFlags.Software) == AdapterFlags.None)
            {
                return adapter;
            }

            adapter.Dispose();
        }

        throw new InvalidOperationException("No hardware adapter found");
    }

    private void RenderFrame(double delta)
    {
        ID2D1RenderTarget? renderTarget = _d2dRenderTarget;
        IDXGISwapChain1? swapChain = _swapChain;
        if (swapChain is null || renderTarget is null)
        {
            _lastDrawMs = 0;
            _lastPresentMs = 0;
            ScheduleD3DRecovery(new InvalidOperationException("D3D render target or swap chain is unavailable"));
            return;
        }

        long drawStart = Stopwatch.GetTimestamp();
        int endDrawResult = 0;
        int presentResultCode = 0;
        ulong tag1 = 0;
        ulong tag2 = 0;
        try
        {
            renderTarget.BeginDraw();
            renderTarget.Clear(new Color4(0, 0, 0, 0));
            Render?.Invoke(renderTarget, delta);
        }
        finally
        {
            SharpGen.Runtime.Result result = renderTarget.EndDraw(out tag1, out tag2);
            endDrawResult = result.Code;
            if (result.Failure)
            {
                ReportDeviceErrorOnce("GPU EndDraw 失败", result, tag1, tag2);
            }
        }

        long drawEnd = Stopwatch.GetTimestamp();
        if (endDrawResult != D2DErrRecreateTarget && swapChain != null)
        {
            SharpGen.Runtime.Result presentResult = swapChain.Present(0, PresentFlags.None);
            presentResultCode = presentResult.Code;
            if (presentResult.Failure)
            {
                ReportDeviceErrorOnce("GPU Present 失败", presentResult, 0, 0);
            }
        }

        _compositionDevice?.Commit();
        long presentEnd = Stopwatch.GetTimestamp();

        _lastDrawMs = (drawEnd - drawStart) * 1000.0 / Stopwatch.Frequency;
        _lastPresentMs = (presentEnd - drawEnd) * 1000.0 / Stopwatch.Frequency;

        if (endDrawResult == D2DErrRecreateTarget
            || presentResultCode is DxgiErrorDeviceRemoved or DxgiErrorDeviceReset)
        {
            ScheduleD3DRecovery(new InvalidOperationException("Direct2D/DXGI reported device loss"));
        }
    }

    private void ReportDeviceErrorOnce(string message, SharpGen.Runtime.Result result, ulong tag1, ulong tag2)
    {
        if (_endDrawErrorLogged)
        {
            return;
        }

        _endDrawErrorLogged = true;
        Diagnostics.Write(
            $"{message}: {result} (HRESULT=0x{result.Code:X8}) tag1={tag1} tag2={tag2}");
    }

    private void ScheduleD3DRecovery(Exception reason)
    {
        if (!_running || _recoveryPending)
        {
            return;
        }

        Diagnostics.WriteException("GPU 设备资源需要重建", reason);
        ReleaseD3DResources();
        _recoveryPending = true;
        _nextRecoveryAttemptTick = Environment.TickCount64;
    }

    private void TryRecoverD3D()
    {
        if (!_recoveryPending || !_running)
        {
            return;
        }

        long remaining = _nextRecoveryAttemptTick - Environment.TickCount64;
        if (remaining > 0)
        {
            WaitFor(remaining / 1000.0);
            return;
        }

        if (InitializeD3D())
        {
            _recoveryPending = false;
            _recoveryDelayMs = InitialRecoveryDelayMs;
            _nextRecoveryAttemptTick = 0;
            _endDrawErrorLogged = false;
            Diagnostics.Write("GPU 设备资源重建成功");
            return;
        }

        // 初始化失败已由 InitializeD3D 记录；释放半成品，按指数退避后再试。
        ReleaseD3DResources();
        _recoveryDelayMs = Math.Min(MaxRecoveryDelayMs, _recoveryDelayMs * 2);
        _nextRecoveryAttemptTick = Environment.TickCount64 + _recoveryDelayMs;
        Diagnostics.Write($"GPU 设备资源重建失败，{_recoveryDelayMs}ms 后重试");
    }

    /// <summary>
    /// 释放设备相关资源，但保留渲染/遥测事件订阅；调用方需保证渲染线程未访问这些资源。
    /// </summary>
    private void ReleaseD3DResources()
    {
        try
        {
            _d2dRenderTarget?.Dispose();
        }
        catch (Exception ex) when (ex is COMException or IOException or InvalidOperationException)
        {
            Diagnostics.WriteException("释放 Direct2D RenderTarget 失败", ex);
        }

        _d2dRenderTarget = null;

        try
        {
            _d2dFactory?.Dispose();
        }
        catch (Exception ex) when (ex is COMException or IOException or InvalidOperationException)
        {
            Diagnostics.WriteException("释放 Direct2D Factory 失败", ex);
        }

        _d2dFactory = null;

        try
        {
            _compositionVisual?.Dispose();
        }
        catch (Exception ex) when (ex is COMException or IOException or InvalidOperationException)
        {
            Diagnostics.WriteException("释放 CompositionVisual 失败", ex);
        }

        _compositionVisual = null;

        try
        {
            _compositionTarget?.Dispose();
        }
        catch (Exception ex) when (ex is COMException or IOException or InvalidOperationException)
        {
            Diagnostics.WriteException("释放 CompositionTarget 失败", ex);
        }

        _compositionTarget = null;

        try
        {
            _compositionDevice?.Dispose();
        }
        catch (Exception ex) when (ex is COMException or IOException or InvalidOperationException)
        {
            Diagnostics.WriteException("释放 CompositionDevice 失败", ex);
        }

        _compositionDevice = null;

        try
        {
            _swapChain?.Dispose();
        }
        catch (Exception ex) when (ex is COMException or IOException or InvalidOperationException)
        {
            Diagnostics.WriteException("释放 SwapChain 失败", ex);
        }

        _swapChain = null;

        try
        {
            _context?.Dispose();
        }
        catch (Exception ex) when (ex is COMException or IOException or InvalidOperationException)
        {
            Diagnostics.WriteException("释放 D3D DeviceContext 失败", ex);
        }

        _context = null;

        try
        {
            _device?.Dispose();
        }
        catch (Exception ex) when (ex is COMException or IOException or InvalidOperationException)
        {
            Diagnostics.WriteException("释放 D3D Device 失败", ex);
        }

        _device = null;

        Action? handlers = DeviceResourcesReleased;
        if (handlers is null)
        {
            return;
        }

        foreach (Action handler in handlers.GetInvocationList())
        {
            try
            {
                handler();
            }
            catch (Exception ex) when (ex is COMException or SharpGenException
                or IOException or InvalidOperationException)
            {
                Diagnostics.WriteException("设备资源失效回调失败", ex);
            }
        }
    }

    public void SetVisible(bool visible)
    {
        if (_hwnd == IntPtr.Zero || _visible == visible)
        {
            return;
        }

        _visible = visible;
        PerfRecorder.OnVisibilityChanged(visible);
        ShowWindow(_hwnd, visible ? SwShow : SwHide);

        if (visible)
        {
            SetWindowPos(_hwnd, HwndTopmost, 0, 0, 0, 0, SwpNoActivate | SwpNomove | SwpNosize);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _running = false;
        _stopEvent.Set();

        if (_renderThread is not null && !_renderThread.Join(2000))
        {
            Diagnostics.Write("GPU 渲染线程退出超时；保留其 D3D 资源，避免 use-after-free");
        }
        else
        {
            ReleaseD3DResources();
            _renderThread = null;
        }

        if (_hwnd != IntPtr.Zero)
        {
            _ = PostMessageW(_hwnd, WmAppQuit, UIntPtr.Zero, IntPtr.Zero);
        }

        if (_messageThread is not null && !_messageThread.Join(2000))
        {
            Diagnostics.Write("GPU 消息线程退出超时；保留窗口与消息队列");
        }
        else
        {
            _messageThread = null;
            if (_hwnd != IntPtr.Zero)
            {
                DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
        }

        if (_renderThread is null && _messageThread is null)
        {
            if (_waitTimer != IntPtr.Zero)
            {
                _ = CloseHandle(_waitTimer);
                _waitTimer = IntPtr.Zero;
            }

            _stopEvent.Dispose();
        }

        // 事件订阅仅在真正退出时解绑；设备重建不能触碰它们。
        if (_renderThread is null && _messageThread is null)
        {
            Render = null;
            IdleTick = null;
            HasNewPacket = null;
            DeviceResourcesReleased = null;
        }
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        const uint WmDestroy = 0x0002;
        const uint WmClose = 0x0010;
        const uint WmNchittest = 0x0084;

        if (msg == WmNchittest)
        {
            return new IntPtr(-1);
        }

        if (msg == WmDestroy)
        {
            // 窗口在 UI 线程创建，PostQuitMessage 会毒死 WPF 的消息循环，不能调。
            return IntPtr.Zero;
        }

        if (msg == WmClose)
        {
            return IntPtr.Zero;
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string? lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int x;
        public int y;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(
        uint exStyle,
        string className,
        string windowName,
        uint style,
        int x,
        int y,
        int width,
        int height,
        IntPtr parent,
        IntPtr menu,
        IntPtr instance,
        IntPtr param);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG msg, IntPtr hWnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int code);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? name);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int command);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateWaitableTimerExW(
        IntPtr lpTimerAttributes,
        [MarshalAs(UnmanagedType.LPWStr)] string? lpTimerName,
        uint dwFlags,
        uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimerEx(IntPtr hTimer, ref long lpDueTime, int lPeriod, IntPtr pfnCompletionRoutine, IntPtr lpArgToCompletionRoutine, IntPtr wakeContext, uint tolerableDelay);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
