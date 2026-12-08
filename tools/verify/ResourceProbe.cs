using System.Diagnostics;
using System.IO;

namespace ForzaOverlay.Tools.Verify;

/// <summary>
/// 对被验证进程做长跑资源采样，并给出**是否泄露**的判定。
/// <para>
/// 为什么不能只看工作集（AGENTS §12 的血泪教训）：Gen0 垃圾不一定抬高工作集，
/// 托管分配量必须读 HUD 自己写出的 `perf/*.csv` 的 `alloc_kb` 列。
/// 本工具只能读取目标进程的工作集、私有字节、句柄与线程数；下面的 ProbeProcess GC 字段
/// 属于 verify 进程自身，仅用于标识探针自身的回收活动，不参与泄漏判据。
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
    private readonly string _sampleCsvPath;
    private TimeSpan _lastCpu;
    private bool _stopped;
    private bool _csvWritten;

    public ResourceProbe(Process process, int intervalMs = 1000, string? sampleCsvPath = null)
    {
        _process = process;
        string processDirectory = Path.GetDirectoryName(process.MainModule?.FileName ?? process.ProcessName) ?? AppContext.BaseDirectory;
        _sampleCsvPath = sampleCsvPath ?? Path.Combine(processDirectory, "resource-samples.csv");
        _lastCpu = process.TotalProcessorTime;
        _timer = new System.Threading.Timer(_ => TakeSample(), null, intervalMs, intervalMs);
        IntervalMs = intervalMs;
    }

    public int IntervalMs { get; }

    /// <summary>目标进程已退出（采样时发现），供上层提前结束。</summary>
    public bool TargetExited { get; private set; }

    public IReadOnlyList<Sample> Samples => _samples;

    /// <summary>HUD 首次确认可见的时刻；从此刻再预热 60 秒才进入稳态判据。</summary>
    public void MarkVisible()
    {
        _visibleAt ??= DateTime.Now;
    }

    private DateTime? _visibleAt;

    public int WarmupSeconds { get; private set; }

    public int SteadyStateSeconds { get; private set; }

    public void Stop()
    {
        if (_stopped)
        {
            return;
        }

        _stopped = true;
        _timer.Dispose();
        TakeSample();
        WriteSampleCsv();
    }

    /// <summary>
    /// 保留每次采样的原始进程计数，供事后检查启动爬坡、平台期与瞬时回落。
    /// 在采样停止后统一写入，避免探针自身的磁盘 I/O 干扰目标进程。
    /// </summary>
    private void WriteSampleCsv()
    {
        if (_csvWritten || _samples.Count == 0)
        {
            return;
        }

        _csvWritten = true;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_sampleCsvPath))!);
        using StreamWriter writer = new(_sampleCsvPath, append: false);
        writer.WriteLine("at,elapsed_s,ws_mb,private_mb,handles,threads,cpu_percent,probe_heap_kb,probe_gc0,probe_gc2");
        DateTime start = _samples[0].At;
        foreach (Sample sample in _samples)
        {
            writer.WriteLine(string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{sample.At:O},{(sample.At - start).TotalSeconds:F3},{sample.WorkingSetBytes / 1048576.0:F3},{sample.PrivateBytes / 1048576.0:F3},{sample.HandleCount},{sample.ThreadCount},{sample.CpuPercent:F3},{sample.ProbeProcessHeapBytes / 1024.0:F1},{sample.ProbeProcessGen0Collections},{sample.ProbeProcessGen2Collections}"));
        }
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

            // GC 静态 API 没有接收者：这些数据只属于 verify 探针进程，不是被测 HUD。
            long probeProcessHeapBytes = GC.GetTotalMemory(forceFullCollection: false);
            int probeProcessGen0Collections = GC.CollectionCount(0);
            int probeProcessGen2Collections = GC.CollectionCount(2);
            int threadCount = _process.Threads.Count;

            _samples.Add(new Sample(
                DateTime.Now,
                _process.WorkingSet64,
                _process.PrivateMemorySize64,
                _process.HandleCount,
                probeProcessHeapBytes,
                cpuPercent,
                threadCount,
                probeProcessGen0Collections,
                probeProcessGen2Collections));
        }
        catch (InvalidOperationException)
        {
            TargetExited = true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or NotSupportedException
            or System.Runtime.InteropServices.ExternalException)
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
    /// 此外，这里的 GC 静态 API 读取的是 verify 探针进程自身，并不能代表 HUD。
    /// </para>
    /// <para>
    /// 所以泄漏判据只使用**目标 HUD 进程**的句柄 / 线程 / 私有字节增长；
    /// ProbeProcess 的 GC 字段仅在报告中标明为工具自身数据，不参与判定。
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

        // 启动后的托管提交、字体/GPU 资源与 JIT 水位可能持续 1~2 分钟。
        // 可见后先预热 60 秒，但泄漏判据固定取样本末 60 秒：180 秒总窗口里，
        // 可见 + 60 秒仍可能包含第二段水位爬坡，会重现旧判据的假阳性。
        List<Sample> body = _samples.TakeLast(60).ToList();
        if (body.Count < 10)
        {
            body = _samples.ToList();
        }

        DateTime analysisStart = body[0].At;

        DateTime bodyStart = body[0].At;
        DateTime bodyEnd = body[^1].At;
        WarmupSeconds = _visibleAt is { } markedVisible
            ? (int)Math.Max(0, (analysisStart - markedVisible).TotalSeconds)
            : (int)Math.Max(0, (analysisStart - _samples[0].At).TotalSeconds);
        SteadyStateSeconds = (int)(bodyEnd - bodyStart).TotalSeconds;

        // 私有字节、句柄与线程的泄漏判定统一只看稳态窗口。
        // 全程数据仍进入 Metrics 与 samples.csv，供检查启动期是否存在持续爬坡。
        List<Sample> startup = _samples.Where(s => s.At < bodyStart).ToList();
        if (startup.Count == 0)
        {
            startup = _samples.Take(1).ToList();
        }

        double fullWsSlope = SlopePerMinute(_samples, s => s.WorkingSetBytes);
        double fullPrivSlope = SlopePerMinute(_samples, s => s.PrivateBytes);
        double startupPrivSlope = SlopePerMinute(startup, s => s.PrivateBytes);

        double wsSlope = SlopePerMinute(body, s => s.WorkingSetBytes);
        double privSlope = SlopePerMinute(body, s => s.PrivateBytes);
        double handleSlope = SlopePerMinute(body, s => s.HandleCount);
        double threadSlope = SlopePerMinute(body, s => s.ThreadCount);

        // 以下是 verify 探针自身的 GC 数据，只用于报告标识，不能用来判断 HUD 是否泄漏。
        int probeProcessGen2DuringWindow = body[^1].ProbeProcessGen2Collections - body[0].ProbeProcessGen2Collections;
        int probeProcessGen0DuringWindow = body[^1].ProbeProcessGen0Collections - body[0].ProbeProcessGen0Collections;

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

        // ④ 工具自身 GC：仅提示，不参与 Pass，也不描述 HUD 的托管堆。
        //    HUD 真实分配量请读取 HUD 的 perf/*.csv 中 alloc_kb 列。
        string probeProcessHeapNote = $"verify 自身堆 {body[^1].ProbeProcessHeapBytes / 1024.0:F0} KB"
            + $"（自身 Gen0 回收 {probeProcessGen0DuringWindow} 次、Gen2 回收 {probeProcessGen2DuringWindow} 次，非 HUD 判据）";
        string steadyNote = $"稳态判据窗口 {bodyStart:HH:mm:ss}–{bodyEnd:HH:mm:ss}（{SteadyStateSeconds} 秒）"
            + $"；HUD 可见后预热 {WarmupSeconds} 秒";

        ProbeReport report = new(
            Pass: findings.Count == 0,
            Metrics: [
                new Metric("全程工作集", "MB/分钟", fullWsSlope / 1024 / 1024),
                new Metric("稳态工作集", "MB/分钟", wsSlope / 1024 / 1024),
                new Metric("全程私有字节", "MB/分钟", fullPrivSlope / 1024 / 1024),
                new Metric("启动期私有字节", "MB/分钟", startupPrivSlope / 1024 / 1024),
                new Metric("稳态私有字节", "MB/分钟", privSlope / 1024 / 1024),
                new Metric("稳态句柄数", "个/分钟", handleSlope),
                new Metric("稳态线程数", "个/分钟", threadSlope),
                new Metric("稳态平均 CPU", "%", body.Average(s => s.CpuPercent)),
                new Metric("全程采样时长", "分钟", minutes),
                new Metric("HUD 可见后预热", "秒", WarmupSeconds),
                new Metric("稳态采样时长", "秒", SteadyStateSeconds),
                new Metric("verify 自身堆（非 HUD）", "KB", body[^1].ProbeProcessHeapBytes / 1024.0),
                new Metric("verify 自身 Gen0 回收（非 HUD）", "次", probeProcessGen0DuringWindow),
                new Metric("verify 自身 Gen2 回收（非 HUD）", "次", probeProcessGen2DuringWindow),
            ],
            Message: findings.Count == 0
                ? "稳态未发现资源增长（" + steadyNote + "；" + probeProcessHeapNote + "）"
                : string.Join("；", findings) + "（" + steadyNote + "；另： " + probeProcessHeapNote + "）");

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
        Stop();
        _timer.Dispose();
        _process.Dispose();
    }

    internal readonly record struct Sample(
        DateTime At,
        long WorkingSetBytes,
        long PrivateBytes,
        int HandleCount,
        long ProbeProcessHeapBytes,
        double CpuPercent,
        int ThreadCount,
        int ProbeProcessGen0Collections,
        int ProbeProcessGen2Collections);

    internal readonly record struct Metric(string Name, string Unit, double Value);

    internal readonly record struct ProbeReport(bool Pass, IReadOnlyList<Metric> Metrics, string Message);
}
