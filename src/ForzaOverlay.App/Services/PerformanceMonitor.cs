using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using ForzaOverlay.Core.Logging;

namespace ForzaOverlay.App.Services;

public static class PerformanceMonitor
{
    private static readonly Process Self = Process.GetCurrentProcess();

    private static long _windowStartTick = Environment.TickCount64;
    private static TimeSpan _windowStartCpu = Self.TotalProcessorTime;
    private static int _framesInWindow;

    /// <summary>
    /// 是否需要 GPU / 显存读数。**关掉时整段跳过**，只保留帧率/CPU/内存。
    /// 资源面板没开、性能日志也没开时，没人会看这两个数字。
    /// </summary>
    private static volatile bool _gpuReadingsNeeded;

    private static double _fps;
    private static double _cpuPercent;
    private static double _memoryMb;
    private static double _gpuPercent;
    private static double _vramMb;
    private static double _vramSharedMb;
    private static double _systemGpuPercent;

    public static double Fps
    {
        get => Volatile.Read(ref _fps);
        private set => Volatile.Write(ref _fps, value);
    }

    public static double CpuPercent
    {
        get => Volatile.Read(ref _cpuPercent);
        private set => Volatile.Write(ref _cpuPercent, value);
    }

    public static double MemoryMb
    {
        get => Volatile.Read(ref _memoryMb);
        private set => Volatile.Write(ref _memoryMb, value);
    }

    public static double GpuPercent
    {
        get => Volatile.Read(ref _gpuPercent);
        private set => Volatile.Write(ref _gpuPercent, value);
    }

    /// <summary>本进程**专用**显存（`GPU Process Memory` / `Local Usage`），单位 MB，与任务管理器「专用 GPU 内存」同源。</summary>
    public static double VramMb
    {
        get => Volatile.Read(ref _vramMb);
        private set => Volatile.Write(ref _vramMb, value);
    }

    /// <summary>本进程**共享**显存（`GPU Process Memory` / `Non Local Usage`），单位 MB，与任务管理器「共享 GPU 内存」同源。</summary>
    public static double VramSharedMb
    {
        get => Volatile.Read(ref _vramSharedMb);
        private set => Volatile.Write(ref _vramSharedMb, value);
    }

    /// <summary>整机 GPU 引擎利用率合计（含游戏），用来判断是否已经 GPU 饱和。</summary>
    public static double SystemGpuPercent
    {
        get => Volatile.Read(ref _systemGpuPercent);
        private set => Volatile.Write(ref _systemGpuPercent, value);
    }

    /// <summary>
    /// 当前是否有人在看 GPU / 显存读数。性能日志的整机 GPU 采样据此门控 ——
    /// 没人看的数字不该每 10 秒烧掉 77 MB 分配。
    /// </summary>
    public static bool GpuReadingsNeeded => _gpuReadingsNeeded;

    /// <summary>
    /// 由调用方在设置变化时告知「现在有没有人看 GPU / 显存读数」。
    /// HUD 的资源面板、设置页的运行日志页、性能日志开关，任一为真就需要。
    /// </summary>
    public static void SetGpuReadingsNeeded(bool needed)
    {
        if (needed == _gpuReadingsNeeded)
        {
            return;
        }

        _gpuReadingsNeeded = needed;

        // 关掉时把快照一起清掉。2026-12-08 起本类**不再长驻 PerformanceCounter**
        // （两条路径都改用 ReadCategory 快照），所以没有 PDH 句柄要 Dispose。
        if (!needed)
        {
            _gpuPrevious = null;
            _vramPrevious = null;
            _vramSharedPrevious = null;
            _systemGpuPrevious = null;
            GpuPercent = 0;
            VramMb = 0;
            VramSharedMb = 0;
            SystemGpuPercent = 0;
        }
    }

    public static void Tick()
    {
        _framesInWindow++;

        long now = Environment.TickCount64;
        double elapsedMs = now - _windowStartTick;
        if (elapsedMs < 1000)
        {
            return;
        }

        TimeSpan cpuNow = Self.TotalProcessorTime;
        double cpuMs = (cpuNow - _windowStartCpu).TotalMilliseconds;

        Fps = _framesInWindow * 1000.0 / elapsedMs;
        CpuPercent = elapsedMs > 0 ? cpuMs / elapsedMs * 100.0 / Environment.ProcessorCount : 0;
        // ⚠️ **不能用 `Self.WorkingSet64`**（2026-12-11 实测）：
        //   ① 它是**总**工作集，含共享 DLL / D3D 驱动映射，比任务管理器「内存」列（专用工作集）大近一倍
        //      （实测 HUD 313.7 MB vs 159.7 MB）；
        //   ② 它是 .NET 缓存的 ProcessInfo 快照，**不调 Refresh() 就永远是新值不变** ——
        //      实测进程分配 150 MB 后读数仍停在 80.2 MB，调 Refresh 才跳到 85.4 MB。
        //      这正是用户看到的「内存很久不刷新」。
        MemoryMb = ReadPrivateWorkingSetMb();

        // GPU / 显存读数只在真的有人看时才刷新（省掉 99% 的枚举开销）。
        if (_gpuReadingsNeeded)
        {
            RefreshGpu();
            RefreshVram();
        }

        // 整机 GPU 汇总由性能日志的后台线程采样，这里只上报轻量指标。
        if (PerfRecorder.Enabled)
        {
            PerfRecorder.SampleSystem(CpuPercent, GpuPercent, VramMb);
        }

        _framesInWindow = 0;
        _windowStartTick = now;
        _windowStartCpu = cpuNow;
    }

    /// <summary>
    /// 本进程的**专用工作集**（任务管理器「内存」列），单位 MB。
    /// <para>
    /// 走 `GetProcessMemoryInfo` 的 `PROCESS_MEMORY_COUNTERS_EX2.PrivateWorkingSetSize`（偏移 80）。
    /// 2026-12-11 实测：本机 458 ns/次、**0 分配**，逐秒与 PDH `Working Set - Private`、
    /// 任务管理器「内存」完全一致（63.1/63.1、77.7/77.7…）。
    /// </para>
    /// <para>
    /// ⚠️ 不要换成 `PerformanceCounter("Process","Working Set - Private")`：实测单次
    /// <b>217 ms / 323 KB</b>；每秒 <c>ReadCategory()</c> 也要 <b>10 ms / 1.6 MB</b>。
    /// 两条都会卡住渲染线程（本方法在渲染线程每秒调一次）。
    /// </para>
    /// </summary>
    private static double ReadPrivateWorkingSetMb()
    {
        try
        {
            if (!_selfHandleReady)
            {
                _selfHandle = Self.Handle;
                _selfHandleReady = true;
            }

            IntPtr counters = Marshal.AllocHGlobal(MemoryCountersBufferSize);
            try
            {
                if (!GetProcessMemoryInfo(_selfHandle, counters, ProcessMemoryCountersEx2Size))
                {
                    return 0;
                }

                return Marshal.ReadIntPtr(counters, PrivateWorkingSetSizeOffset) / 1024.0 / 1024.0;
            }
            finally
            {
                Marshal.FreeHGlobal(counters);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException
            or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return 0;
        }
    }

    /// <summary>`PROCESS_MEMORY_COUNTERS_EX2.cb` 传 96 时，系统按 EX2 布局填写（实测返回 cb=96）。</summary>
    private const int ProcessMemoryCountersEx2Size = 96;

    private const int MemoryCountersBufferSize = 128;

    /// <summary>`PrivateWorkingSetSize` 在 EX2 里的字节偏移（cb/PageFaultCount 共 8 字节 + 9 个 SIZE_T）。</summary>
    private const int PrivateWorkingSetSizeOffset = 80;

    private static IntPtr _selfHandle;
    private static bool _selfHandleReady;

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetProcessMemoryInfo(IntPtr process, IntPtr counters, int size);

    private static void RefreshGpu()
    {
        GpuPercent = ReadOwnSnapshotSum("GPU Engine", "Utilization Percentage", ref _gpuPrevious);
    }

    private static void RefreshVram()
    {
        const string categoryName = "GPU Process Memory";
        try
        {
            if (!PerformanceCounterCategory.Exists(categoryName))
            {
                _vramPrevious = null;
                _vramSharedPrevious = null;
                VramMb = 0;
                VramSharedMb = 0;
                return;
            }

            // 一次 `ReadCategory()` 同时拿两列：专用（Local Usage）与共享（Non Local Usage）。
            // 分两次读会让这条每秒路径的枚举开销直接翻倍。
            InstanceDataCollectionCollection data = new PerformanceCounterCategory(categoryName).ReadCategory();
            Dictionary<string, CounterSample> local = SnapshotOf(data, "Local Usage");
            Dictionary<string, CounterSample> shared = SnapshotOf(data, "Non Local Usage");

            Dictionary<string, CounterSample>? localBefore = _vramPrevious;
            Dictionary<string, CounterSample>? sharedBefore = _vramSharedPrevious;
            _vramPrevious = local;
            _vramSharedPrevious = shared;

            VramMb = SumOwnInstances(localBefore, local) / 1024.0 / 1024.0;
            VramSharedMb = SumOwnInstances(sharedBefore, shared) / 1024.0 / 1024.0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or InvalidCastException or FormatException or OverflowException)
        {
            _vramPrevious = null;
            _vramSharedPrevious = null;
            VramMb = 0;
            VramSharedMb = 0;
        }
    }

    /// <summary>
    /// 一次 <c>ReadCategory()</c> 取全量快照，按本进程过滤后求速率合计。
    /// <para>
    /// **2026-12-08（P2）**：这条 1 秒路径原来对每个本进程实例调一次 <c>NextValue()</c>。
    /// 实测（HUD 15 个 GPU Engine + 1 个 GPU Process Memory 实例）：
    /// **分配 1,236 KB/秒，且阻塞渲染线程约 12 ms** —— 因为它跑在 <c>Tick()</c> 里，
    /// 而 <c>Tick()</c> 由渲染线程每帧调用。30fps 下 33 ms 的帧预算被吃掉三分之一。
    /// </para>
    /// <para>
    /// 改用快照后实测 **483 KB/秒、2.3 ms**，数值等价（同一时间窗）。
    /// 两个 category 各读一次 <c>ReadCategory()</c>，在内存里按 `pid_` 前缀过滤。
    /// </para>
    /// <para>
    /// ⚠️ 这里**只统计本进程**是对的（与 <c>sys_gpu</c> 的「整机」不同）：
    /// `gpu` / `vram_mb` 两列的语义历来就是「HUD 自己占了多少」。
    /// </para>
    /// </summary>
    private static double ReadOwnSnapshotSum(
        string categoryName,
        string counterName,
        ref Dictionary<string, CounterSample>? previous)
    {
        try
        {
            if (!PerformanceCounterCategory.Exists(categoryName))
            {
                previous = null;
                return 0;
            }

            Dictionary<string, CounterSample> current = ReadCategorySnapshot(categoryName, counterName);
            Dictionary<string, CounterSample>? before = previous;
            previous = current;
            return SumOwnInstances(before, current);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or InvalidCastException or FormatException or OverflowException)
        {
            previous = null;
            return 0;
        }
    }

    /// <summary>上一次的 `gpu` 列（本进程 GPU 引擎）快照。</summary>
    private static Dictionary<string, CounterSample>? _gpuPrevious;

    /// <summary>上一次的 `vram_mb` 列（本进程专用显存）快照。</summary>
    private static Dictionary<string, CounterSample>? _vramPrevious;

    /// <summary>上一次的 `vram_shared_mb` 列（本进程共享显存）快照。</summary>
    private static Dictionary<string, CounterSample>? _vramSharedPrevious;

    /// <summary>
    /// 只对本进程实例求和：按 <c>pid_&lt;当前进程ID&gt;_</c> 前缀过滤。
    /// <para>
    /// **首轮没有上一份快照时不能一律返回 0**（2026-12-08 审计发现）：这两个计数器类型不同——
    /// `Utilization Percentage` 是 <c>Timer100Ns</c> **速率**计数器，单样本算出来必然是 0（旧
    /// <c>NextValue()</c> 首轮也是 0，一致）；但 `Local Usage`（显存）是 <c>NumberOfItems64</c>
    /// **瞬时量**，单样本就有真值（实测 14 MB），旧 <c>NextValue()</c> 首轮同样有值。
    /// </para>
    /// <para>
    /// 所以首轮回退到「用当前样本单独取值」：速率计数器得 0（无害，与旧行为等价），
    /// 瞬时量得真值。这样两个列的首轮行为都与改造前一致。
    /// </para>
    /// </summary>
    private static double SumOwnInstances(
        Dictionary<string, CounterSample>? previous,
        Dictionary<string, CounterSample> current)
    {
        string marker = "pid_" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "_";
        double total = 0;

        // 首轮：没有 prev 可比。速率计数器会算成 0（与旧 NextValue 一致），
        // 瞬时量（显存）仍能取到真值 —— 不能像初版那样无条件 return 0。
        if (previous is null)
        {
            foreach (KeyValuePair<string, CounterSample> pair in current)
            {
                if (!pair.Key.Contains(marker, StringComparison.Ordinal))
                {
                    continue;
                }

                total += SafeCalculate(pair.Value, pair.Value);
            }

            return total;
        }

        foreach (KeyValuePair<string, CounterSample> pair in current)
        {
            if (!pair.Key.Contains(marker, StringComparison.Ordinal))
            {
                continue;
            }

            if (!previous.TryGetValue(pair.Key, out CounterSample before))
            {
                continue;
            }

            total += SafeCalculate(before, pair.Value);
        }

        return total;
    }

    /// <summary>
    /// 对单个实例求值，异常与坏值一律当 0 —— 一个坏实例不能让整列变 NaN。
    /// 三重兜底：NaN / ±Infinity / 负值（计数器回收后回绕）。
    /// </summary>
    private static double SafeCalculate(CounterSample before, CounterSample current)
    {
        double value;
        try
        {
            value = CounterSample.Calculate(before, current);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ArithmeticException)
        {
            return 0;
        }

        return double.IsNaN(value) || double.IsInfinity(value) || value < 0 ? 0 : value;
    }

    /// <summary>
    /// 上一次的整机 GPU 快照。`CounterSample.Calculate` 必须有两个样本才出速率，
    /// 只有当前样本时算出来恒为 0 —— 见 2026-12-08 的实测（单样本 calc=0）。
    /// </summary>
    private static Dictionary<string, CounterSample>? _systemGpuPrevious;

    /// <summary>
    /// 整机 GPU 引擎利用率合计（含游戏）。
    /// <para>
    /// **2026-12-08 改造**：原来对全机每个实例调一次 <c>NextValue()</c>。本机 `GPU Engine`
    /// 有 339 个实例，实测**单次 <c>NextValue()</c> 分配 79 KB 且与持有几个计数器无关**
    /// （内部每次都要重读整个 category）→ 一次 26,794 KB、耗时 98 ms，每 10 秒一次。
    /// </para>
    /// <para>
    /// 现改为一次 <c>ReadCategory()</c> 取全量快照，再用 <c>CounterSample.Calculate(prev, cur)</c>
    /// 求增量。实测（2026-12-08，本机 339 实例）：
    /// </para>
    /// <list type="bullet">
    /// <item>分配：<b>396 KB</b>（改前 26,794 KB，降 <b>98.5%</b>）</item>
    /// <item>耗时：<b>整个函数约 1~2 ms</b>（其中 <c>ReadCategory()</c> 单独 0.7~0.9 ms，
    ///   其余是 339 次 <c>Calculate</c> 求和）；改前约 98~105 ms，降约 <b>98%</b></item>
    /// <item>数值：同一时间窗背靠背对比 2.00 vs 2.03，差 1.7%（负载自然抖动范围内）</item>
    /// </list>
    /// <para>
    /// 语义完全等价 —— 仍然是「整机全部实例」，不是本进程。
    /// </para>
    /// <para>
    /// ⚠️ **不要改成按 pid 过滤**（曾评估过的「只查本进程」方案）：那样会把「整机含游戏」
    /// 偷换成「HUD 自己」（仅约 0.9%），失去「判断 GPU 是否饱和」的用途；而且 HUD 空闲时
    /// 没有 GPU 活动，Windows 根本不生成它的实例，该值会退化为 0。
    /// </para>
    /// </summary>
    private static void RefreshSystemGpu()
    {
        const string categoryName = "GPU Engine";
        const string counterName = "Utilization Percentage";

        try
        {
            if (!PerformanceCounterCategory.Exists(categoryName))
            {
                SystemGpuPercent = 0;
                _systemGpuPrevious = null;
                return;
            }

            Dictionary<string, CounterSample> current = ReadCategorySnapshot(categoryName, counterName);
            Dictionary<string, CounterSample>? previous = _systemGpuPrevious;
            _systemGpuPrevious = current;

            // 第一轮没有上一份快照，速率算不出来 —— 保持上次的值（初次为 0），
            // 等下一个采样周期再出数。不能拿「当前样本」硬算，那会恒等于 0。
            if (previous is null)
            {
                return;
            }

            double total = 0;
            foreach (KeyValuePair<string, CounterSample> pair in current)
            {
                // 实例会在两次采样之间出现或消失：上一份里没有就跳过，
                // 它的首个样本本来就无法求速率。
                if (!previous.TryGetValue(pair.Key, out CounterSample before))
                {
                    continue;
                }

                double value;
                try
                {
                    value = CounterSample.Calculate(before, pair.Value);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ArithmeticException)
                {
                    // 坏的单个实例不能让整列变成 NaN。
                    continue;
                }

                // 三重兜底：NaN / ±Infinity / 负值（计数器回收后回绕）都当 0。
                if (double.IsNaN(value) || double.IsInfinity(value) || value < 0)
                {
                    continue;
                }

                total += value;
            }

            SystemGpuPercent = total;
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or InvalidCastException or FormatException or OverflowException)
        {
            SystemGpuPercent = 0;
        }
    }

    /// <summary>
    /// 一次 <c>ReadCategory()</c> 取整个 category 的快照，返回「实例名 → 样本」。
    /// 这是本文件里**唯一**会碰 PDH 全量实例的地方，且每次都只读一次。
    /// <para>
    /// ⚠️ **计数器名不能假定大小写**（2026-12-08 实测）：构造 <c>PerformanceCounter</c>
    /// 时写 `"Utilization Percentage"` 没问题，但 <c>ReadCategory()</c> 返回的键是
    /// **全小写** `"utilization percentage"`。好在 <c>InstanceDataCollectionCollection</c>
    /// 的索引器本身**不区分大小写**（实测三种大小写全部命中同一集合），所以直接索引即可。
    /// </para>
    /// <para>
    /// **踩坑记录**：第一版用手写扫描 Keys + `StringComparer.Ordinal` 精确匹配，
    /// 结果永远命中不了 → 快照恒为空 → `sys_gpu` 整列变 0，而且**空快照不抛异常**，
    /// `alloc_kb` 看起来还正常（尖峰确实消失了），极易误判成「修好了」。
    /// 判断是否踩到此坑的唯一办法是**同时看 `sys_gpu` 列**，不能只看 `alloc_kb`。
    /// </para>
    /// </summary>
    private static Dictionary<string, CounterSample> ReadCategorySnapshot(
        string categoryName,
        string counterName)
    {
        InstanceDataCollectionCollection data =
            new PerformanceCounterCategory(categoryName).ReadCategory();

        return SnapshotOf(data, counterName);
    }

    /// <summary>
    /// 从**已经读出来的** category 快照里取某一个计数器的「实例名 → 样本」。
    /// <para>
    /// 单独抽出来是为了让显存那两列（专用 / 共享）共用**同一次** <c>ReadCategory()</c>：
    /// 分两次读会把每秒路径的枚举开销翻倍。
    /// </para>
    /// </summary>
    private static Dictionary<string, CounterSample> SnapshotOf(
        InstanceDataCollectionCollection data,
        string counterName)
    {
        Dictionary<string, CounterSample> snapshot = new(StringComparer.Ordinal);

        // 索引器大小写不敏感；键不存在时返回 null 而不是抛异常。
        InstanceDataCollection? collection = data?[counterName];
        if (collection is null)
        {
            return snapshot;
        }

        foreach (string instance in collection.Keys)
        {
            InstanceData? item = collection[instance];
            if (item is null)
            {
                continue;
            }

            snapshot[instance] = item.Sample;
        }

        return snapshot;
    }

    /// <summary>供 PerfRecorder 的后台结算线程调用；PDH 枚举开销大，不能放在渲染线程。</summary>
    public static double CaptureSystemGpu()
    {
        // 门控：整机 GPU 只有性能日志 + 运行日志页会看。没人看时直接返回上次的值，
        // 不能白烧 —— 一次重扫要遍历全部 GPU Engine 实例，实测 77 MB 分配。
        if (!_gpuReadingsNeeded)
        {
            return SystemGpuPercent;
        }

        RefreshSystemGpu();
        return SystemGpuPercent;
    }
}
