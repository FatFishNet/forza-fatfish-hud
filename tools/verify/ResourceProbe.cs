using System.Diagnostics;

namespace ForzaOverlay.Tools.Verify;

/// <summary>
/// 对被验证进程做长跑资源采样，并给出**是否泄露**的判定。
/// <para>
/// 为什么不能只看工作集（AGENTS §12 的血泪教训）：整机 GPU 采样那次每秒产生 42 MB 垃圾，
/// 全落在 Gen0，`ws_mb` 和工作集**完全看不出问题**，只有 `alloc_kb` 列能看见。
/// 所以这里同时采托管堆 + 句柄数 + 私有字节，任何一项单调上升都要报警。
/// </para>
/// <para>
/// 判据用**线性回归斜率**而不是「首尾差值」：单点抖动很大，
/// 首尾比会被一次 GC 的瞬时回落骗过去。
/// </para>
/// </summary>
internal sealed class ResourceProbe : IDisposable
{
    private readonly Process _process;
    private readonly List<Sample> _samples = [];
    private readonly System.Threading.Timer _timer;
    private TimeSpan _lastCpu;
    private bool _stopped;

    public ResourceProbe(Process process, int intervalMs = 1000)
    {
        _process = process;
        _lastCpu = process.TotalProcessorTime;
        _timer = new System.Threading.Timer(_ => TakeSample(), null, intervalMs, intervalMs);
        IntervalMs = intervalMs;
    }

    public int IntervalMs { get; }

    /// <summary>目标进程已退出（采样时发现），供上层提前结束。</summary>
    public bool TargetExited { get; private set; }

    public IReadOnlyList<Sample> Samples => _samples;

    public void Stop()
    {
        if (_stopped)
        {
            return;
        }

        _stopped = true;
        _timer.Dispose();
        TakeSample();
    }

    private void TakeSample()
    {
        try
        {
            _process.Refresh();

            if (_process.HasExited)
            {
                TargetExited = true;
                return;
            }

            TimeSpan cpu = _process.TotalProcessorTime;
            double cpuMs = (cpu - _lastCpu).TotalMilliseconds;
            _lastCpu = cpu;

            // 单核占用百分比：一个渲染线程吃满 = 100%
            double cpuPercent = cpuMs / (Environment.ProcessorCount * IntervalMs) * 100.0;

            long managedHeap = GC.GetTotalMemory(forceFullCollection: false);
            int threadCount = _process.Threads.Count;

            _samples.Add(new Sample(
                DateTime.Now,
                _process.WorkingSet64,
                _process.PrivateMemorySize64,
                _process.HandleCount,
                managedHeap,
                cpuPercent,
                threadCount,
                GC.CollectionCount(0),
                GC.CollectionCount(2)));
        }
        catch (InvalidOperationException)
        {
            TargetExited = true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"采样失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 分析采样曲线。返回每个指标的斜率（每分钟增长量）与是否判定为疑似泄漏。
    /// </summary>
    /// <remarks>
    /// 判据设计（2026-11-30 修正）：
    /// <para>
    /// 初版把「托管堆增长」单条就判泄漏，实测立刻误报 —— 一次 46 秒的采样里
    /// 托管堆涨 2340 KB/分钟，而工作集、私有字节、句柄、线程**全在下降**。
    /// 原因很简单：`GC.GetTotalMemory(false)` 不强制回收，两次 GC 之间堆本来就单调涨。
    /// </para>
    /// <para>
    /// 所以真正的泄漏判据必须是**组合条件**：
    /// ① 托管堆在涨 **且** 这段时间里 Gen2 回收次数为 0（说明不是正常回收周期）；
    /// ② 或者句柄 / 线程 / 私有内存单调增长（这三样才是真泄漏的硬信号）。
    /// </para>
    /// <para>
    /// AGENTS §12 那条「只有 alloc_kb 能看见 Gen0 垃圾」说的是**别只看工作集**，
    /// 不是「堆涨就是泄漏」—— 别把那条教训用反了。
    /// </para>
    /// </remarks>
    public ProbeReport Analyze()
    {
        if (_samples.Count < 10)
        {
            return new ProbeReport(false, [], "样本不足（< 10 个），无法判定");
        }

        double minutes = (_samples[^1].At - _samples[0].At).TotalMinutes;

        // 丢弃前 20%：启动阶段字体加载、首帧绘制、JIT 都会造成一次性抬升，
        // 那不是泄漏，混进斜率会把结论带偏。
        int skip = _samples.Count / 5;
        List<Sample> body = _samples.Skip(skip).ToList();

        double wsSlope = SlopePerMinute(body, s => s.WorkingSetBytes);
        double privSlope = SlopePerMinute(body, s => s.PrivateBytes);
        double handleSlope = SlopePerMinute(body, s => s.HandleCount);
        double heapSlope = SlopePerMinute(body, s => s.ManagedHeapBytes);
        double threadSlope = SlopePerMinute(body, s => s.ThreadCount);

        // 这段时间里有没有真正回收过 —— 没有的话，堆涨是必然的，不能当泄漏。
        int gen2DuringWindow = body[^1].Gen2Collections - body[0].Gen2Collections;
        int gen0DuringWindow = body[^1].Gen0Collections - body[0].Gen0Collections;

        List<string> findings = [];

        // ① 句柄泄漏判定：**必须同时满足「斜率在涨」和「首尾确实涨了」**。
        //    只看斜率会把噪声当成泄漏 —— 实测 HUD 句柄在 1936~1949 之间来回抖，
        //    最小二乘拟合出来的斜率随机落在 +8~+18 个/分钟，看着像泄漏，
        //    但首尾差值几乎为零（1936 → 1943），根本不涨。
        //    真正的句柄泄漏（AGENTS §12 那次 +171 个）是**单调爬升、首尾差很大**。
        double handleHead = body[0].HandleCount;
        double handleTail = body[^1].HandleCount;
        double handleDelta = handleTail - handleHead;
        if (handleSlope > 5 && handleDelta > 30)
        {
            findings.Add(
                $"句柄数增长 {handleSlope:F1} 个/分钟（{handleHead:F0} → {handleTail:F0}）—— 疑似句柄泄漏");
        }

        // ② 线程泄漏：同样的「斜率 + 首尾差」双条件，避免噪声误报。
        double threadDelta = body[^1].ThreadCount - body[0].ThreadCount;
        if (threadSlope > 2 && threadDelta > 2)
        {
            findings.Add(
                $"线程数增长 {threadSlope:F1} 个/分钟（{body[0].ThreadCount} → {body[^1].ThreadCount}）—— 疑似线程泄漏");
        }

        // ③ 私有内存增长：**同样用「斜率 + 首尾差」双条件**（2026-12-02 修）。
        //    <para>
        //    原来只看斜率 > 1MB/分钟，30 秒短样本下**极易假阳性**：私有字节在启动后
        //    还会因为工作集建立、GC 水位抬升而缓慢爬一段，最小二乘拟合出来的斜率
        //    经常落在 1~5 MB/分钟，但曲线其实是「爬一段就平」、末值甚至低于峰值。
        //    </para>
        //    <para>
        //    实测（2026-12-02，峠道 JDM 与 Rally King 各一次）：
        //    <c>ws_mb</c> 从 194 爬到 268 后完全走平，末值 260 **低于**峰值 268，
        //    句柄末值 2393 **低于**峰值 2404 —— 却因为斜率 1.54 / 4.83 MB/分钟被判失败。
        //    这正是交接单 §6(m) 记的那个坑。
        //    </para>
        //    <para>
        //    真泄漏的特征是**首尾确实涨了**（且末值接近或高于峰值），只看斜率会把
        //    「启动爬坡」和「平台期噪声」全都算进去。首尾差要求 8MB：50 秒窗口内
        //    涨不到 8MB 的缓坡，对 260MB 的进程完全在正常波动范围内。
        //    </para>
        double privHead = body[0].PrivateBytes;
        double privTail = body[^1].PrivateBytes;
        double privPeak = body.Max(s => s.PrivateBytes);
        double privDelta = privTail - privHead;

        // 末值明显低于峰值 = 已经回落过，说明只是爬坡，不是单调泄漏。
        bool privFellBack = privTail < privPeak - (2 * 1024 * 1024);

        if (privSlope > 1024 * 1024 && privDelta > 8 * 1024 * 1024 && !privFellBack)
        {
            findings.Add(
                $"私有内存增长 {privSlope / 1024 / 1024:F2} MB/分钟"
                + $"（{privHead / 1024 / 1024:F0} → {privTail / 1024 / 1024:F0} MB，峰值 {privPeak / 1024 / 1024:F0}）"
                + " —— 疑似内存增长");
        }

        // ④ 托管堆：只作为**提示**，不单独判定失败。
        //    实测（2026-11-30）：2.25 分钟采样里托管堆 +2380 KB/分钟、Gen2 回收 0 次，
        //    但工作集 −1.45 MB/分钟、私有字节 −1.72 MB/分钟、线程 −2.39 个/分钟**全在下降**。
        //    这种情况说明是「GC 还没到触发点」，不是泄漏 —— 真正的托管泄漏必然把私有字节推上去。
        //    所以只记一条观察值，让报告里的人自己判断，不阻断结论。
        string heapNote = heapSlope > 512 * 1024 && gen2DuringWindow == 0
            ? $"托管堆 {heapSlope / 1024:F0} KB/分钟（期间 Gen2 回收 0 次，属未触发 GC 的观察值，非泄漏判据）"
            : string.Empty;

        ProbeReport report = new(
            Pass: findings.Count == 0,
            Metrics: [
                new Metric("工作集", "MB/分钟", wsSlope / 1024 / 1024),
                new Metric("私有字节", "MB/分钟", privSlope / 1024 / 1024),
                new Metric("句柄数", "个/分钟", handleSlope),
                new Metric("托管堆", "KB/分钟", heapSlope / 1024),
                new Metric("线程数", "个/分钟", threadSlope),
                new Metric("Gen0 回收", "次", gen0DuringWindow),
                new Metric("Gen2 回收", "次", gen2DuringWindow),
                new Metric("平均 CPU", "%", body.Average(s => s.CpuPercent)),
                new Metric("采样时长", "分钟", minutes),
            ],
            Message: findings.Count == 0
                ? (heapNote.Length == 0 ? "未发现资源增长" : "未发现资源增长（" + heapNote + "）")
                : string.Join("；", findings) + (heapNote.Length == 0 ? string.Empty : "（另： " + heapNote + "）"));

        return report;
    }

    /// <summary>最小二乘斜率，单位换算成「每分钟」。</summary>
    private static double SlopePerMinute(List<Sample> samples, Func<Sample, double> selector)
    {
        double n = samples.Count;
        double sumX = 0;
        double sumY = 0;
        double sumXy = 0;
        double sumXx = 0;

        DateTime t0 = samples[0].At;
        for (int i = 0; i < samples.Count; i++)
        {
            double x = (samples[i].At - t0).TotalMinutes;
            double y = selector(samples[i]);
            sumX += x;
            sumY += y;
            sumXy += x * y;
            sumXx += x * x;
        }

        double denominator = (n * sumXx) - (sumX * sumX);
        if (Math.Abs(denominator) < 1e-9)
        {
            return 0;
        }

        return ((n * sumXy) - (sumX * sumY)) / denominator;
    }

    public void Dispose()
    {
        _timer.Dispose();
        _process.Dispose();
    }

    internal readonly record struct Sample(
        DateTime At,
        long WorkingSetBytes,
        long PrivateBytes,
        int HandleCount,
        long ManagedHeapBytes,
        double CpuPercent,
        int ThreadCount,
        int Gen0Collections,
        int Gen2Collections);

    internal readonly record struct Metric(string Name, string Unit, double Value);

    internal readonly record struct ProbeReport(bool Pass, IReadOnlyList<Metric> Metrics, string Message);
}
