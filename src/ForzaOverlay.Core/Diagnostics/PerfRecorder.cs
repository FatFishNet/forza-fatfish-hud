using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace ForzaOverlay.Core.Logging;

/// <summary>
/// 卡顿诊断记录器：渲染线程只做内存累加，写盘交给后台线程。
/// 默认关闭，由「运行日志」页的开关控制；记录失败时静默停用，不影响 HUD。
/// </summary>
public static class PerfRecorder
{
    private const long MaxFileBytes = 16L * 1024 * 1024;
    private const int MaxFiles = 10;
    private const int RetainDays = 7;
    private const int FrameRingSize = 240;
    private const int SampleCapacity = 2048;
    private const int GapCapacity = 512;
    private const double DropThresholdMs = 16.7;

    // 单帧 3 帧以上才算卡顿；33ms 时代会把「切换场景掉 1~2 帧」也报成卡顿。
    private const double HitchMinMs = 50.0;
    private const double HitchP50Factor = 3.0;
    private const int QueueCapacity = 8192;
    private const int WriterOpenRetryBaseMs = 30000;
    private const int WriterOpenRetryMaxMs = 300000;
    private const int FailureLogIntervalMs = 60000;

    /// <summary>
    /// 整机 GPU 采样间隔（秒）。原先 2 秒采一次，但本机 `GPU Engine` 有近 575 个实例，
    /// 每实例一次 `NextValue()` 实测分配 134 KB —— 一次重扫 77 MB，2 秒一次就是
    /// **每秒 42 MB、约 150 GB/小时** 的纯浪费（全落在 Gen0，所以工作集看不出涨，
    /// 但 GC 与 CPU 是实打实在烧）。整机 GPU 只用来判断「是否 GPU 饱和」，10 秒完全够。
    /// </summary>
    private const int SystemGpuSampleIntervalSec = 10;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly object StateGate = new();
    private static readonly object WriterGate = new();
    private static readonly object LifecycleGate = new();
    private static readonly Process Self = Process.GetCurrentProcess();

    private static readonly float[] FrameSeconds = new float[SampleCapacity];
    private static readonly float[] DrawSeconds = new float[SampleCapacity];
    private static readonly float[] PresentSeconds = new float[SampleCapacity];
    private static readonly float[] GapSeconds = new float[GapCapacity];
    private static readonly float[] FrameRing = new float[FrameRingSize];

    // 后台结算线程用的快照缓冲，避免每秒重新分配。
    private static readonly float[] SnapshotFrames = new float[SampleCapacity];
    private static readonly float[] SnapshotDraw = new float[SampleCapacity];
    private static readonly float[] SnapshotPresent = new float[SampleCapacity];
    private static readonly float[] SnapshotGaps = new float[GapCapacity];

    private static volatile bool _enabled;
    private static volatile float _cpu;
    private static volatile float _gpu;
    private static volatile float _systemGpu;
    private static volatile float _vramMb;

    private static string _environment = string.Empty;
    private static WriterSession? _writerSession;
    private static long _startedTick;
    private static long _hitchTotal;
    private static long _lastFailureLogTick = long.MinValue;
    private static string? _lastFailureText;
    private static bool _writerStopping;

    private static int _frameCount;
    private static int _visibleFrames;
    private static int _dropFrames;
    private static int _hitchSegments;
    private static bool _inHitch;
    private static int _ringIndex;
    private static int _gapCount;
    private static int _secondPackets;
    private static float _maxPacketAge;
    private static volatile float _lastP50;
    private static long _lastPacketTick;
    private static long _lastFrameTick;
    private static long _lastScanTick = -100000;
    private static double _lastScanMs;
    private static int _gc0;
    private static int _gc1;
    private static int _gc2;
    private static long _pauseTicks;
    private static long _allocBytes;
    private static Timer? _sampler;
    private static int _sampling;
    private static int _samplerTick;
    private static Func<double>? _systemGpuSampler;
    private static volatile bool _skipNextFrame;

    public static bool Enabled => _enabled;

    public static string PerfDirectoryPath => Path.Combine(Diagnostics.LogDirectoryPath, "perf");

    public static void Configure(bool enabled)
    {
        SetEnabled(enabled);
    }

    public static void SetEnvironment(string environment)
    {
        _environment = environment ?? string.Empty;
        if (_enabled)
        {
            Enqueue("# env=" + _environment);
        }
    }

    /// <summary>
    /// HUD 显隐变化时调用。恢复显示后的第一帧，delta 是整段空闲时间，
    /// 不是真实帧耗时，必须跳过，否则启动/切场景会被误记成卡顿。
    /// </summary>
    public static void OnVisibilityChanged(bool visible)
    {
        if (visible)
        {
            _skipNextFrame = true;
        }
    }

    public static void SetEnabled(bool enabled)
    {
        lock (LifecycleGate)
        {
            lock (WriterGate)
            {
                if (enabled == _enabled)
                {
                    return;
                }

                if (enabled)
                {
                    if (!StartWriter())
                    {
                        return;
                    }

                    lock (StateGate)
                    {
                        ResetSecond();
                        _lastPacketTick = 0;
                        _lastFrameTick = 0;
                        _gapCount = 0;
                        _inHitch = false;
                        _lastP50 = 0;
                        _lastScanTick = -100000;
                        _lastScanMs = 0;
                        _gc0 = GC.CollectionCount(0);
                        _gc1 = GC.CollectionCount(1);
                        _gc2 = GC.CollectionCount(2);
                        _pauseTicks = GC.GetTotalPauseDuration().Ticks;
                        _allocBytes = GC.GetTotalAllocatedBytes(false);
                    }

                    _startedTick = Environment.TickCount64;
                    Interlocked.Exchange(ref _hitchTotal, 0);
                    _samplerTick = 0;
                    _skipNextFrame = false;
                    _enabled = true;
                    _sampler = new Timer(SampleTick, null, 1000, 1000);
                    Enqueue("# start");
                    return;
                }

                _enabled = false;
                StopSampler();
                Enqueue("# stop");
                StopWriter();
            }
        }
    }

    public static void Shutdown()
    {
        SetEnabled(false);
    }

    /// <summary>整机 GPU 采样由后台结算线程调用，避免 PDH 开销卡住渲染线程。</summary>
    public static void SetSystemGpuSampler(Func<double>? sampler)
    {
        _systemGpuSampler = sampler;
    }

    private static void StopSampler()
    {
        Timer? sampler = _sampler;
        _sampler = null;
        sampler?.Dispose();
    }

    public static string GetStatusText()
    {
        long writtenBytes;
        long nextOpenAttemptTick;
        lock (WriterGate)
        {
            if (!_enabled)
            {
                return "未开启";
            }

            writtenBytes = _writerSession?.WrittenBytes ?? 0;
            nextOpenAttemptTick = _writerSession?.NextOpenAttemptTick ?? -1;
            bool ready = _writerSession is { WriterReady: true, CurrentPath: not null };
            if (!ready)
            {
                string? failure = _lastFailureText;
                if (failure is not null)
                {
                    long retrySeconds = nextOpenAttemptTick < 0
                        ? 0
                        : Math.Max(0, (nextOpenAttemptTick - Environment.TickCount64) / 1000);
                    return "记录中（日志目录不可写：" + failure
                        + (retrySeconds > 0 ? "，" + retrySeconds.ToString(Inv) + " 秒后重试" : "，即将重试")
                        + "）";
                }

                return _writerStopping ? "记录已停止" : "记录中（日志目录不可写）";
            }
        }

        long seconds = (Environment.TickCount64 - _startedTick) / 1000;
        double kb = writtenBytes / 1024.0;
        return "已记录 "
            + (seconds / 60).ToString(Inv)
            + " 分 "
            + (seconds % 60).ToString(Inv)
            + " 秒 · "
            + kb.ToString("0", Inv)
            + " KB · 卡顿 "
            + Interlocked.Read(ref _hitchTotal).ToString(Inv)
            + " 次";
    }

    public static void OnFrame(double totalMs, double drawMs, double presentMs, bool visible)
    {
        if (!_enabled)
        {
            return;
        }

        if (_skipNextFrame)
        {
            _skipNextFrame = false;
            _lastFrameTick = Environment.TickCount64;
            return;
        }

        // 隐藏后恢复显示时，第一帧的 delta 是整段空闲时间，不能当成真实帧。
        if (totalMs is <= 0 or > 5000)
        {
            return;
        }

        long now = Environment.TickCount64;
        lock (StateGate)
        {
            if (_frameCount < SampleCapacity)
            {
                FrameSeconds[_frameCount] = (float)totalMs;
                DrawSeconds[_frameCount] = (float)drawMs;
                PresentSeconds[_frameCount] = (float)presentMs;
                _frameCount++;
            }

            if (visible)
            {
                _visibleFrames++;
            }

            if (totalMs > DropThresholdMs)
            {
                _dropFrames++;
            }

            // 包到达后紧接着的这一帧，它的「包龄」就是遥测到画面的延迟。
            if (_lastPacketTick > _lastFrameTick && _lastPacketTick > 0)
            {
                float age = (float)(now - _lastPacketTick);
                if (age > _maxPacketAge)
                {
                    _maxPacketAge = age;
                }
            }

            FrameRing[_ringIndex] = (float)totalMs;
            _ringIndex = (_ringIndex + 1) % FrameRingSize;

            double threshold = Math.Max(HitchMinMs, _lastP50 * HitchP50Factor);
            if (totalMs > threshold)
            {
                if (!_inHitch)
                {
                    _inHitch = true;
                    _hitchSegments++;
                    Interlocked.Increment(ref _hitchTotal);
                }

                WriteHitch(totalMs, drawMs, presentMs);
            }
            else
            {
                _inHitch = false;
            }

            _lastFrameTick = now;
        }
    }

    public static void OnPacket(long tickMs)
    {
        if (!_enabled)
        {
            return;
        }

        long now = tickMs > 0 ? tickMs : Environment.TickCount64;
        lock (StateGate)
        {
            if (_lastPacketTick > 0)
            {
                double gap = now - _lastPacketTick;
                if (gap is > 0 and < 1000 && _gapCount < GapCapacity)
                {
                    GapSeconds[_gapCount++] = (float)gap;
                }
            }

            _lastPacketTick = now;
            _secondPackets++;
        }
    }

    public static void SampleSystem(double cpuPercent, double gpuPercent, double vramMb)
    {
        if (!_enabled)
        {
            return;
        }

        _cpu = (float)cpuPercent;
        _gpu = (float)gpuPercent;
        _vramMb = (float)vramMb;
    }

    public static void ReportScan(double milliseconds)
    {
        if (!_enabled)
        {
            return;
        }

        lock (StateGate)
        {
            _lastScanTick = Environment.TickCount64;
            _lastScanMs = milliseconds;
        }
    }

    public static bool Mark()
    {
        if (!_enabled)
        {
            return false;
        }

        Enqueue("MARK," + TimeText());
        return true;
    }

    /// <summary>
    /// 后台线程每秒结算一次。渲染线程只负责写样本，排序、读进程信息、读 PDH、拼行全部在这里做，
    /// 否则每秒一次的开销会直接吃掉一帧（实测曾造成 400ms 卡顿）。
    /// </summary>
    private static void SampleTick(object? state)
    {
        if (!_enabled || Interlocked.Exchange(ref _sampling, 1) == 1)
        {
            return;
        }

        try
        {
            int frames;
            int visible;
            int drops;
            int hitchSegments;
            int gaps;
            int packets;
            float maxPacketAge;
            long scanMs;
            long now = Environment.TickCount64;

            lock (StateGate)
            {
                frames = _frameCount;
                visible = _visibleFrames;
                drops = _dropFrames;
                hitchSegments = _hitchSegments;
                gaps = _gapCount;
                packets = _secondPackets;
                maxPacketAge = _maxPacketAge;
                scanMs = now - _lastScanTick <= 1000 ? (long)Math.Round(_lastScanMs) : 0;

                Array.Copy(FrameSeconds, SnapshotFrames, frames);
                Array.Copy(DrawSeconds, SnapshotDraw, frames);
                Array.Copy(PresentSeconds, SnapshotPresent, frames);
                Array.Copy(GapSeconds, SnapshotGaps, gaps);

                ResetSecond();
            }

            WriteSecond(frames, visible, drops, hitchSegments, gaps, packets, maxPacketAge, scanMs);
        }
        catch (Exception ex) when (IsExpectedIoFailure(ex))
        {
            // 后台结算失败不能影响渲染；保留限频诊断，跳过这一秒。
            LogFailure("性能采样失败", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _sampling, 0);
        }
    }

    private static void WriteSecond(
        int frames,
        int visibleFrames,
        int dropFrames,
        int hitchSegments,
        int gaps,
        int packets,
        float maxPacketAge,
        long scanMs)
    {
        try
        {
            float p50 = 0;
            float p99 = 0;
            float frameMax = 0;
            float drawP99 = 0;
            float presentP99 = 0;
            float presentMax = 0;

            if (frames > 0)
            {
                Array.Sort(SnapshotFrames, 0, frames);
                p50 = Percentile(SnapshotFrames, frames, 0.50);
                p99 = Percentile(SnapshotFrames, frames, 0.99);
                frameMax = SnapshotFrames[frames - 1];

                Array.Sort(SnapshotDraw, 0, frames);
                drawP99 = Percentile(SnapshotDraw, frames, 0.99);

                Array.Sort(SnapshotPresent, 0, frames);
                presentP99 = Percentile(SnapshotPresent, frames, 0.99);
                presentMax = SnapshotPresent[frames - 1];

                _lastP50 = p50;
            }

            float gapP50 = 0;
            float gapP99 = 0;
            float gapMax = 0;
            if (gaps > 0)
            {
                Array.Sort(SnapshotGaps, 0, gaps);
                gapP50 = Percentile(SnapshotGaps, gaps, 0.50);
                gapP99 = Percentile(SnapshotGaps, gaps, 0.99);
                gapMax = SnapshotGaps[gaps - 1];
            }

            // Self.Refresh() 会枚举 ProcessThread，GPU 采样自身也会分配。
            // 必须先完成这些采样，再读取 GC 总量，避免把本秒开销推到下一秒的 alloc_kb。
            Self.Refresh();
            int threads = Self.Threads.Count;
            int handles = Self.HandleCount;
            double workingSetMb = Self.WorkingSet64 / 1024.0 / 1024.0;

            // 整机 GPU 只在后台线程、每 10 秒采一次，避免 PDH 开销卡住渲染线程。
            Func<double>? gpuSampler = _systemGpuSampler;
            if (gpuSampler is not null)
            {
                _samplerTick++;
                if (_samplerTick % SystemGpuSampleIntervalSec == 1)
                {
                    try
                    {
                        _systemGpu = (float)gpuSampler();
                    }
                    catch (Exception ex) when (IsExpectedIoFailure(ex))
                    {
                        LogFailure("整机 GPU 采样失败", ex);
                    }
                }
            }

            int gc0 = GC.CollectionCount(0);
            int gc1 = GC.CollectionCount(1);
            int gc2 = GC.CollectionCount(2);
            long pauseTicks = GC.GetTotalPauseDuration().Ticks;
            long allocBytes = GC.GetTotalAllocatedBytes(false);

            double pauseMs = (pauseTicks - _pauseTicks) / (double)TimeSpan.TicksPerMillisecond;
            double allocKb = (allocBytes - _allocBytes) / 1024.0;

            StringBuilder line = new(192);
            line.Append(TimeText()).Append(',')
                .Append(frames.ToString(Inv)).Append(',')
                .Append(visibleFrames.ToString(Inv)).Append(',')
                .Append(dropFrames.ToString(Inv)).Append(',')
                .Append(hitchSegments.ToString(Inv)).Append(',')
                .Append(p50.ToString("0.0", Inv)).Append(',')
                .Append(p99.ToString("0.0", Inv)).Append(',')
                .Append(frameMax.ToString("0.0", Inv)).Append(',')
                .Append(drawP99.ToString("0.0", Inv)).Append(',')
                .Append(presentP99.ToString("0.0", Inv)).Append(',')
                .Append(presentMax.ToString("0.0", Inv)).Append(',')
                .Append(_cpu.ToString("0.0", Inv)).Append(',')
                .Append(_gpu.ToString("0.0", Inv)).Append(',')
                .Append(_systemGpu.ToString("0.0", Inv)).Append(',')
                .Append(_vramMb.ToString("0", Inv)).Append(',')
                .Append(workingSetMb.ToString("0", Inv)).Append(',')
                .Append(threads.ToString(Inv)).Append(',')
                .Append(handles.ToString(Inv)).Append(',')
                .Append((gc0 - _gc0).ToString(Inv)).Append(',')
                .Append((gc1 - _gc1).ToString(Inv)).Append(',')
                .Append((gc2 - _gc2).ToString(Inv)).Append(',')
                .Append(pauseMs.ToString("0.0", Inv)).Append(',')
                .Append(allocKb.ToString("0", Inv)).Append(',')
                .Append(packets.ToString(Inv)).Append(',')
                .Append(gapP50.ToString("0.0", Inv)).Append(',')
                .Append(gapP99.ToString("0.0", Inv)).Append(',')
                .Append(gapMax.ToString("0.0", Inv)).Append(',')
                .Append(maxPacketAge.ToString("0.0", Inv)).Append(',')
                .Append(scanMs.ToString(Inv));

            Enqueue(line.ToString());

            _gc0 = gc0;
            _gc1 = gc1;
            _gc2 = gc2;
            _pauseTicks = pauseTicks;
            _allocBytes = allocBytes;
        }
        catch (Exception ex) when (IsExpectedIoFailure(ex))
        {
            LogFailure("性能行生成失败", ex);
        }
    }

    private static void ResetSecond()
    {
        _frameCount = 0;
        _visibleFrames = 0;
        _dropFrames = 0;
        _hitchSegments = 0;
        _gapCount = 0;
        _secondPackets = 0;
        _maxPacketAge = 0;
    }

    private static void WriteHitch(double total, double draw, double present)
    {
        StringBuilder line = new(160);
        line.Append("HITCH,").Append(TimeText()).Append(',')
            .Append(total.ToString("0.0", Inv)).Append(',')
            .Append(draw.ToString("0.0", Inv)).Append(',')
            .Append(present.ToString("0.0", Inv)).Append(",ring=");

        int count = Math.Min(12, FrameRingSize);
        for (int i = count; i > 0; i--)
        {
            int index = (_ringIndex - i + FrameRingSize) % FrameRingSize;
            line.Append(FrameRing[index].ToString("0.0", Inv));
            if (i > 1)
            {
                line.Append('|');
            }
        }

        Enqueue(line.ToString());
    }

    private static float Percentile(float[] values, int count, double percentile)
    {
        if (count <= 0)
        {
            return 0;
        }

        int index = (int)Math.Ceiling(percentile * count) - 1;
        if (index < 0)
        {
            index = 0;
        }

        if (index >= count)
        {
            index = count - 1;
        }

        return values[index];
    }

    private static string TimeText()
    {
        return DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", Inv);
    }

    private static void Enqueue(string line)
    {
        BlockingCollection<string>? queue;
        lock (WriterGate)
        {
            queue = _writerSession?.Queue;
        }

        if (queue is null)
        {
            return;
        }

        try
        {
            queue.TryAdd(line);
        }
        catch (ObjectDisposedException ex)
        {
            // 停止写线程时只可能在这里与队列释放竞争，不再写日志刷屏。
            LogFailure("性能记录入队失败", ex);
        }
    }

    // 调用方持有 WriterGate；启动与停止因此不会并发创建或关闭写会话。
    private static bool StartWriter()
    {
        if (_writerSession is not null)
        {
            return true;
        }

        WriterSession session = new(new BlockingCollection<string>(QueueCapacity));
        Thread thread = new(() => WriterLoop(session))
        {
            IsBackground = true,
            Name = "PerfRecorder",
        };

        session.WriterThread = thread;
        _writerSession = session;
        _writerStopping = false;
        thread.Start();
        return true;
    }

    // 调用方持有 WriterGate；Join 期间不释放锁，旧写线程的 finally 可先完成清理。
    private static void StopWriter()
    {
        WriterSession? session = _writerSession;
        _writerSession = null;
        _writerStopping = true;
        if (session is null)
        {
            return;
        }

        try
        {
            session.Queue.CompleteAdding();
        }
        catch (ObjectDisposedException ex)
        {
            LogFailure("性能记录队列已完成", ex);
        }

        // 唤醒正在指数退避等待的写线程，让它观察到会话已停止。
        Monitor.PulseAll(WriterGate);
        bool joined;
        try
        {
            joined = session.WriterThread?.Join(1000) ?? true;
        }
        catch (ThreadStateException ex)
        {
            LogFailure("性能写线程停止失败", ex);
            joined = false;
        }

        // 旧写线程超时后仍可能占用队列；不能 CloseWriter 干扰新会话，也不能 Dispose 队列。
        if (joined && session.WriterThread is null)
        {
            session.CloseWriter();
        }

        // 只有线程确实退出、不再访问队列后，才允许释放它。
        if (joined)
        {
            session.Queue.Dispose();
        }
    }

    private static void WriterLoop(WriterSession session)
    {
        try
        {
            while (TryEnsureWriter(session))
            {
                foreach (string line in session.Queue.GetConsumingEnumerable())
                {
                    WriteLine(session, line);
                }

                break;
            }
        }
        catch (ObjectDisposedException ex)
        {
            // 正常停止时 CompleteAdding 会让枚举结束；释放竞争仍保留限频诊断。
            LogFailure("性能写队列已释放", ex);
        }
        catch (Exception ex) when (IsExpectedIoFailure(ex))
        {
            LogFailure("性能写线程失败", ex);
        }
        finally
        {
            lock (WriterGate)
            {
                session.CloseWriter();
                if (ReferenceEquals(_writerSession, session))
                {
                    session.WriterThread = null;
                }
            }
        }
    }

    private static bool TryEnsureWriter(WriterSession session)
    {
        while (true)
        {
            lock (WriterGate)
            {
                if (!IsCurrentWriter(session))
                {
                    return false;
                }

                if (session.WriterReady)
                {
                    return true;
                }

                long now = Environment.TickCount64;
                if (session.NextOpenAttemptTick >= 0 && now < session.NextOpenAttemptTick)
                {
                    // 等待期间释放 WriterGate，停止操作可 Pulse 唤醒并安全退出。
                    long waitMs = Math.Min(1000, session.NextOpenAttemptTick - now);
                    Monitor.Wait(WriterGate, (int)waitMs);
                    continue;
                }

                if (OpenFile(session))
                {
                    return true;
                }

                // 失败后已设置下次重试时刻；回到循环通过 Monitor.Wait 等待，期间可被停止唤醒。
            }
        }
    }

    private static bool IsCurrentWriter(WriterSession session)
    {
        return ReferenceEquals(_writerSession, session)
            && (session.WriterThread is null || ReferenceEquals(session.WriterThread, Thread.CurrentThread));
    }

    private static bool OpenFile(WriterSession session)
    {
        lock (WriterGate)
        {
            if (!IsCurrentWriter(session))
            {
                return false;
            }

            try
            {
                string directory = PerfDirectoryPath;
                Directory.CreateDirectory(directory);
                PruneFiles(directory);

                string path = Path.Combine(
                    directory,
                    "perf-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", Inv) + ".csv");

                StreamWriter writer = new(path, false, new UTF8Encoding(false), 8192)
                {
                    AutoFlush = true,
                };
                session.Writer = writer;
                session.CurrentPath = path;
                session.WrittenBytes = 0;
                WriteHeader(session);
                session.WriterReady = true;
                session.NextOpenAttemptTick = -1;
                session.OpenRetryDelayMs = WriterOpenRetryBaseMs;
                _lastFailureText = null;
                return true;
            }
            catch (Exception ex) when (IsExpectedIoFailure(ex))
            {
                session.Writer?.Dispose();
                session.Writer = null;
                session.CurrentPath = null;
                session.WriterReady = false;
                session.NextOpenAttemptTick = Environment.TickCount64 + session.OpenRetryDelayMs;
                session.OpenRetryDelayMs = Math.Min(session.OpenRetryDelayMs * 2, WriterOpenRetryMaxMs);
                LogFailure("性能日志打开失败", ex);
                return false;
            }
        }
    }

    private static void WriteHeader(WriterSession session)
    {
        WriteRaw(session, "# Forza Fat Fish HUD perf log");
        WriteRaw(session, "# env=" + _environment);
        WriteRaw(session, "# columns: ts,frames,vis_frames,drop16,hitch_seg,frame_p50,frame_p99,frame_max,draw_p99,present_p99,present_max,cpu,gpu,sys_gpu,vram_mb,ws_mb,threads,handles,gc0,gc1,gc2,gc_pause_ms,alloc_kb,pkts,gap_p50,gap_p99,gap_max,pkt_age_ms,scan_ms");
    }

    private static void WriteRaw(WriterSession session, string line)
    {
        session.Writer?.WriteLine(line);
        session.WrittenBytes += line.Length + 2;
    }

    private static void WriteLine(WriterSession session, string line)
    {
        lock (WriterGate)
        {
            if (!IsCurrentWriter(session))
            {
                return;
            }

            if (!session.WriterReady)
            {
                // 正在退避：保留这一行，恢复后优先补写，而不是永久丢弃。
                if (session.Queue.TryAdd(line))
                {
                    return;
                }
            }

            try
            {
                if (session.Writer is null)
                {
                    return;
                }

                session.Writer.WriteLine(line);
                session.WrittenBytes += line.Length + 2;

                if (session.WrittenBytes >= MaxFileBytes)
                {
                    session.CloseWriter();
                    OpenFile(session);
                }
            }
            catch (Exception ex) when (IsExpectedIoFailure(ex))
            {
                session.CloseWriter();
                session.NextOpenAttemptTick = Environment.TickCount64 + session.OpenRetryDelayMs;
                session.OpenRetryDelayMs = Math.Min(session.OpenRetryDelayMs * 2, WriterOpenRetryMaxMs);
                LogFailure("性能日志写入失败", ex);
            }
        }
    }

    private static bool IsExpectedIoFailure(Exception exception)
    {
        return exception is IOException or UnauthorizedAccessException or ObjectDisposedException;
    }

    private static void LogFailure(string context, Exception exception)
    {
        long now = Environment.TickCount64;
        bool shouldLog;
        lock (WriterGate)
        {
            _lastFailureText = context + ": " + exception.GetType().Name + " - " + exception.Message;
            shouldLog = now - _lastFailureLogTick >= FailureLogIntervalMs;
            if (shouldLog)
            {
                _lastFailureLogTick = now;
            }
        }

        if (!shouldLog)
        {
            return;
        }

        // Diagnostics.WriteException 自身已保证写盘失败不影响调用方，无需在这里递归记录。
        Diagnostics.WriteException("[PerfRecorder] " + context, exception);
    }

    private static void PruneFiles(string directory)
    {
        try
        {
            DateTime threshold = DateTime.Now.AddDays(-RetainDays);
            foreach (string file in Directory.GetFiles(directory, "perf-*.csv"))
            {
                try
                {
                    if (File.GetLastWriteTime(file) < threshold)
                    {
                        File.Delete(file);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    LogFailure("过期性能日志清理失败", ex);
                }
            }

            string[] remaining = Directory.GetFiles(directory, "perf-*.csv");
            if (remaining.Length > MaxFiles)
            {
                Array.Sort(remaining, StringComparer.Ordinal);
                for (int i = 0; i < remaining.Length - MaxFiles; i++)
                {
                    try
                    {
                        File.Delete(remaining[i]);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        LogFailure("旧性能日志清理失败", ex);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogFailure("性能日志目录清理失败", ex);
        }
    }

    // 队列与写线程成对封装，避免旧写线程与重开会话共享可变的队列/线程字段。
    private sealed class WriterSession
    {
        public WriterSession(BlockingCollection<string> queue)
        {
            Queue = queue;
        }

        public BlockingCollection<string> Queue { get; }

        public StreamWriter? Writer { get; set; }

        public long WrittenBytes { get; set; }

        public Thread? WriterThread { get; set; }

        public string? CurrentPath { get; set; }

        public bool WriterReady { get; set; }

        public long NextOpenAttemptTick { get; set; } = -1;

        public int OpenRetryDelayMs { get; set; } = WriterOpenRetryBaseMs;

        public void CloseWriter()
        {
            try
            {
                Writer?.Dispose();
            }
            catch (IOException ex)
            {
                LogFailure("性能日志关闭失败", ex);
            }
            catch (ObjectDisposedException ex)
            {
                LogFailure("性能日志已关闭", ex);
            }

            Writer = null;
            CurrentPath = null;
            WriterReady = false;
        }
    }
}
