using System.Globalization;
using System.Text.Json;
using ForzaOverlay.Core.Configuration;
using ForzaOverlay.Core.Logging;
using ForzaOverlay.Core.Telemetry;

namespace ForzaOverlay.Core.Learning;

/// <summary>
/// 从遥测学习换挡相关数据：断油转速（WOT 锯齿平台）与直线升挡点。
/// 只依赖遥测，不读取游戏文件；学习结果按车/调校指纹缓存到 data/shift-learning.json。
/// </summary>
public sealed class ShiftPointLearner : IDisposable
{
    /// <summary>学不到断油点时使用的红区起点比例（占最大转速）。</summary>
    public const double FallbackRedlineRatio = 0.80;

    /// <summary>自动挡（无断油数据）时使用的红区起点比例，接近游戏红区（约 90%）。</summary>
    public const double AutoRedlineRatio = 0.90;

    /// <summary>红区宽度 = (最大转速 - 断油点) × 系数；断油点离上限远的车（老爷车）红区更宽。</summary>
    public const double RedlineWidthFactorHigh = 1.7;

    /// <summary>断油比例低于阈值（如老爷车）时使用的更宽系数。</summary>
    public const double RedlineWidthFactorLow = 1.9;

    private const double LowCutRatioThreshold = 0.88;

    /// <summary>
    /// 计算红区时取**最近**这么多条升挡样本。
    /// 用户方案（2026-11-21）：升挡数据持续采集、最新鲜，用最近 3 条重算就能覆盖掉旧的错误值，
    /// 不需要额外的「重新学习」流程，也不需要清理按钮。
    /// </summary>
    private const int RecentShiftSampleCount = 3;

    /// <summary>
    /// 至少要有这么多条升挡样本才敢用它当红区。
    /// 2 是下限（单条可能刚好是异常换挡），3 条才能凑出稳定中位数。
    /// </summary>
    private const int MinShiftSamplesForRedline = 2;

    /// <summary>换挡预警 = 断油点 × 该系数。</summary>
    public const double WarnFactor = 0.93;

    /// <summary>最佳换挡 = 断油点 × 该系数。</summary>
    public const double ShiftFactor = 0.98;

    /// <summary>写盘失败后的重试间隔；避免磁盘持续不可写时把 CPU 吃满。</summary>
    private const int SaveRetryDelayMs = 200;

    /// <summary>退出时等待落盘的上限；超过就放弃并保留失败快照，绝不挂住退出流程。</summary>
    private static readonly TimeSpan FlushTimeout = TimeSpan.FromSeconds(2);

    private const double WotThreshold = 0.85;
    private const double CutSawAmplitudeRpmHigh = 100.0;

    /// <summary>
    /// 低动力 / 低转车的**兜底**锯齿幅度。
    /// 断油开关的剧烈程度取决于该车的扭矩水平：小马力自然吸气车复油后转速回升很软，
    /// 锯齿常常只有 45~60 rpm，用 60 会把一整类车永久排除在外。
    /// 配合「转速平台 drift ≤ 40」与「falls ≥ 3」两道闸，45 不会把高转巡航放进来。
    /// </summary>
    private const double CutSawAmplitudeRpmMinimal = 45.0;
    private const double LowRpmEngineMax = 7500.0;
    private const double CutExtensionRpm = 40.0;
    private const double CutMinRpmRatio = 0.75;
    private const double CutOutlierTolerance = 0.02;
    private const double CutCandidateTolerance = 0.02;

    /// <summary>
    /// 断油平台期车速允许的上升量（km/h）。
    /// 断油只切断推力、不断惯性，低档短齿比的车一个断油周期内车速仍会明显上升：
    /// 1 档约 +2.6 km/h、2 档约 +1.7 km/h（按 1.2s 窗口估算），用 1.5 会把样本全丢掉。
    /// </summary>
    private const double CutSpeedRiseTolerance = 1.5;

    /// <summary>
    /// 低档（≤3）放宽后的车速容差。低档齿比短、惯性涨速最明显，给 5 km/h 的余量；
    /// 高档 WOT 涨速本来就小，仍用严格值，避免高转巡航被误判成断油。
    /// </summary>
    private const double CutSpeedRiseToleranceLowGear = 5.0;

    /// <summary>低于等于该档位时使用放宽的车速容差。</summary>
    private const int CutLowGearThreshold = 3;

    /// <summary>
    /// 断油平台期车速允许的**下降**量（km/h）。超过就判定为降档制动 / 拖档，不是断油。
    /// 断油是「推力中断但车还在走」，车速只会涨或持平；降档刹车时车速必然在掉。
    /// </summary>
    private const double CutSpeedDropTolerance = 2.0;

    /// <summary>
    /// 转速达到最大转速的这个比例时，视为**饱和值**，不参与断油学习。
    /// 实测（car 1124）：强行降档把转速拖到 8000（= EngineMaxRpm），
    /// 学出来的断油点 = 8000 − 40 = 7960，红区直接贴到 99%，整辆车报废。
    /// 真实断油通常发生在满表之前（游戏限速器会先切断），贴满表的一定是异常工况。
    /// </summary>
    private const double CutSaturationRatio = 0.99;
    private const double MaxWotTolerance = 0.99;

    // 自动挡红区**刻意不设下限**（2026-11-30 用户拍板）：
    //   ① 照搬参考仓库的 `_is_plausible()`（候选 ≥ max_wot × 0.99）是下限式校验，
    //      而我们的候选是**系统性偏低**的升挡点，照搬会把正确值全拒掉、永远回落到固定比例；
    //   ② 也考虑过借 `CutMinRpmRatio`(0.75) 兜底，但那本是断油窗口的**采样门槛**，
    //      与「红区合理下限」不是一回事 —— 实测 car 2993 升挡中位只有 74.6%，会被直接顶掉。
    //   ③ 现有 `Math.Clamp(..., 0.50, 0.98)` 已兜住最坏情况，不再叠加新的魔法数字。
    // B 只做**上界**钳制（换挡点不可能高于已跑到的最高 WOT 转速），见 GetRedlineRatio。
    private const double SteerHoldThreshold = 0.30;
    private const int SteerHoldLimitMs = 500;
    private const int CutRelearnDeviationCount = 5;
    private const double CutPlatformDriftRpm = 40.0;
    private const int CutWindowMs = 1200;
    private const int CutMinSamples = 20;
    private const int CutMinRises = 2;
    private const int CutMinFalls = 3;
    /// <summary>
    /// 1 档断油采样的**额外**滑移限制（比全档位阈值更严）。
    /// <para>
    /// 1 档齿比最密、扭矩放大最多，轮胎最容��空转，所以一直是单独收紧的
    /// （旧实现就是 <c>GearNumber == 1 &amp;&amp; slip &gt; 1.2</c>）。
    /// 2026-12-01 把断油滑移闸推广到全档位时，**千万不要把这条一起放宽到
    /// <see cref="ShiftSamplingSlip"/>(1.5)** —— 那是把 1 档的限制变松，实测
    /// `MaxWotRpm` 会爬到 98.4% 再次锁死红区。两条是「并集」关系，取更严的那个。
    /// </para>
    /// </summary>
    private const double CutSlipGearOne = 1.2;

    private const double ShiftSamplingThrottle = 0.80;
    private const double ShiftSamplingSteer = 0.35;
    private const double ShiftSamplingSlip = 1.5;
    private const int MaxCutSamples = 10;

    /// <summary>
    /// 计算红区时只取最近这么多个断油样本。
    /// 用全历史中位数会被陈旧样本锚死，学错了就永远纠正不过来（2026-11-21 用户反馈）。
    /// </summary>
    private const int RecentCutSampleCount = 3;

    /// <summary>
    /// 升挡样本池只保留**全局最近这么多次换挡**，不分档位。
    /// <para>
    /// **不要按档位设上限**（2026-11-28 用户拍板改掉旧的 `MaxShiftSamplesPerGear = 5`）：
    /// 一辆车跑起来后根本落不到低档 —— 实测 955 条历史样本里，1~3 档占 48.4%，
    /// 而 7~10 档只占 15.9%；单场会话里 9→10 档常常只有 3 次。
    /// 按档位配额会让低档位迅速占满、高档位长期只有 1~2 条，
    /// 而「最近 3 条」一旦被低档位样本占住，红区就跟着当前跑的档位来回跳。
    /// </para>
    /// <para>
    /// 改成全局按时间滚动：谁新谁留，自然反映「你最近怎么开」。
    /// 用户定的数字是 **10** —— 一场比赛换挡约 140 次，10 条 ≈ 最近的 7%，
    /// 既够稳定、又能在换调校后快速把旧样本挤掉。
    /// </para>
    /// </summary>
    private const int MaxShiftSamples = 10;

    /// <summary>
    /// 量程窗口长度（毫秒）。**2026-12-10 起量程不再「只升不降」**，改为「最近这么久的最大值」。
    /// <para>
    /// 起因（用户实测）：原厂发动机 11000，车库轰过油门 → 量程被钉在 11000；
    /// 之后**换成同缸数的 9000 发动机**，`BuildRpmIdentity`（CarOrdinal|NumCylinders）没变，
    /// 量程不给重置，于是 9000 每帧都到了程序里、却每帧都被 `raw > _stableMaxRpm` 挡掉。
    /// 红区分母一直是 11000，实际该是 9000 —— 8250/11000=75%，8250/9000=91.7%，差 16.7 个百分点，
    /// 自动挡（换挡点）和手动挡（断油公式）**两条路径一起错**。
    /// </para>
    /// <para>
    /// 为什么窗口能同时满足两个互相冲突的要求：
    /// ① 挡过渡帧低值 —— 游戏在换挡/减速瞬间会吐偏小的 `EngineMaxRpm`（9999.995 → 8999.x），
    ///   但那是 1~2 帧（几十~一百多毫秒）的事；3 秒窗口里有 30 个样本，最大值不受影响，
    ///   不会重演 12-02 的「减速时红区变大」；
    /// ② 能跟着换发动机走 —— 旧高值 3 秒后自然滑出窗口，新值接管。
    /// </para>
    /// <para>
    /// **为什么是 3 秒而不是更长**：`tools/verify` 一个进程里连续跑多个用例，
    /// 用例之间 `EngineMaxRpm` 会变（8000 / 9500 / 0）。窗口越长，跨用例残留越久，
    /// 会让「先喂 9500 再喂 8000」的用例拍到 9500 的刻度。3 秒是「挡得住单帧抖动」与
    /// 「换值后收敛够快」的折中。
    /// </para>
    /// </summary>
    private const int MaxRpmWindowMs = 3000;

    /// <summary>
    /// 量程采样要的**行驶闸**：速度低于此值不采信 `EngineMaxRpm`。
    /// <para>
    /// 车库/改装界面原地轰油门时 `IsRaceOn` 仍可能是 1，转速能拉到表底，
    /// 但那是「表底读数」不是「这辆车实际跑出来的量程」。
    /// 3 km/h 足以区分「停着」和「在走」，又不会误伤刚起步（起步时转速本来就低，不进窗口也无所谓）。
    /// </para>
    /// </summary>
    private const double MaxRpmSpeedGateKmh = 3.0;

    /// <summary>量程窗口的采样间隔：每 100ms 记一个样本，8 秒窗口最多 80 个，遍历成本可忽略。</summary>
    private const int MaxRpmSampleIntervalMs = 100;

    /// <summary>量程变化的日志节流（毫秒），避免窗口滑动时刷屏。</summary>
    private const int MaxRpmLogIntervalMs = 2000;

    private const int SaveIntervalMs = 5000;

    // 2026-11-28 移除：升挡样本的「偏离过滤」整套逻辑（ShiftOutlierTolerance /
    // ShiftOutlierMinSamples / ShiftRelearnDeviationCount）。
    // 用户拍板不做偏离检测、不做主导簇 —— 换调校常常只是改换挡逻辑、共用同一款发动机，
    // 换挡转速差得很小，判不出来；而且真换调校时也很可能是「转速差很小」那种，
    // 硬判反而会误伤。改成纯粹按时间滚动：新样本进来，最老的自动被挤掉，
    // 不需要任何「是否换调校」的判断。
    // ShiftPointProfile.ShiftDeviationCount 字段保留，只为兼容已落盘的旧 json。

    private sealed class GearShiftSample
    {
        public int Gear { get; set; }

        public double Rpm { get; set; }
    }

    private sealed class ShiftPointProfile
    {
        /// <summary>最近一次样本的中位数（便于查看/兼容旧数据）。</summary>
        public double? CutRpm { get; set; }

        public List<double> CutValues { get; set; } = [];

        public double? CutCandidate { get; set; }

        public int CutDeviationCount { get; set; }

        /// <summary>该车已见最高的 WOT 转速；断油点不可能低于它太多。</summary>
        public double MaxWotRpm { get; set; }

        /// <summary>该车已见最高档位；最高档不再提示升挡。</summary>
        public int MaxGearSeen { get; set; }

        /// <summary>
        /// 旧版本「升挡样本偏离计数」的残留字段，**已不再使用**。
        /// 2026-11-28 移除偏离过滤后它没有写入方了，但保留声明以免旧 json 反序列化时丢字段。
        /// </summary>
        public int ShiftDeviationCount { get; set; }

        public List<GearShiftSample> Shifts { get; set; } = [];
    }

    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

    private readonly string _storagePath;
    private readonly object _gate = new();
    private readonly Dictionary<string, ShiftPointProfile> _profiles = new(StringComparer.Ordinal);
    private readonly Queue<(double Rpm, double SpeedKmh, long Tick)> _cutWindow = new();

    private readonly object _saveGate = new();
    private Task _saveTask = Task.CompletedTask;
    private Dictionary<string, ShiftPointProfile>? _pendingSnapshot;
    private Dictionary<string, ShiftPointProfile>? _failedSnapshot;
    private bool _shutdownRequested;
    private bool _disposed;

    private long _lastSaveTick;
    private long _lastUpdateTick;
    private double _steerHoldMs;
    private string _activeKey = string.Empty;
    private int _lastGear = int.MinValue;
    private double _lastRpm;
    private double _lastThrottle;
    private double _lastSteer;
    private double _lastSlip;

    /// <summary>
    /// **当前档位内见过的最高转速**，升挡时作为样本取走（而不是 `_lastRpm`）。
    /// <para>
    /// 为什么不能用 `_lastRpm`（2026-11-30 定）：那是「进入换挡前最后一帧」的转速。
    /// 自动挡升挡是个**过程** —— 转速先掉、档位号后变，等我们检测到档位变化时，
    /// 转速已经掉了 350~630 转（实测 3960/2993），换挡越慢掉得越多，
    /// 表现为「档位少的车红区偏低」。
    /// </para>
    /// <para>
    /// 档内峰值**不依赖抓住换挡那一帧**：只要这一档里见过一次高转就记下，
    /// 多次拉转后自然逼近真峰值。硬证据是 `MaxWotRpm`（同样来自逐帧采样）能到 88.4~88.7%，
    /// 而升挡中位只有 74.6~84.9% —— 说明峰值帧**确实被收到过**，只是没被当成样本。
    /// </para>
    /// </summary>
    private int _peakGear;

    private double _gearPeakRpm;

    /// <summary>
    /// 最近 <see cref="SteerHistoryMs"/> 内的「转向绝对值峰值」。
    /// <para>
    /// 升档那一帧的转向**不可信**：自动挡在弯中会压住不升档，等回直线才升 ——
    /// 此刻 `SteerNormalized` 已经回正，只看着这一帧会把「弯中积压后补升」当成干净样本。
    /// （2026-11-28 用户实测描述，正是 3960 红区忽高忽低、越玩越小的怀疑来源。）
    /// </para>
    /// <para>
    /// 所以记录升档**之前**这段时间内转向到过的最大绝对值，用来事后把样本按工况分流。
    /// 这是一条纯诊断量：只写日志、不参与任何判断，拿到数据再决定算法怎么改。
    /// </para>
    /// </summary>
    private readonly Queue<(double AbsSteer, long Tick)> _steerHistory = new();

    /// <summary>转向历史窗口长度。1 秒足够覆盖「弯中压档 → 回正 → 升档」的间隔。</summary>
    private const int SteerHistoryMs = 1000;

    public ShiftPointLearner(string storageDirectory)
    {
        _storagePath = Path.Combine(storageDirectory, "shift-learning.json");
        Load();
    }

    /// <summary>每帧调用：更新断油检测与升挡采样。</summary>
    public void Update(in ForzaDataPacket packet, long tickMs)
    {
        if (!packet.RaceOn || packet.EngineMaxRpm <= 1f)
        {
            if (packet.GearNumber is >= 1 and <= 10)
            {
                _lastGear = packet.GearNumber;
            }

            return;
        }

        if (_lastUpdateTick > 0)
        {
            long delta = Math.Clamp(tickMs - _lastUpdateTick, 0, 100);
            if (Math.Abs(packet.SteerNormalized) > SteerHoldThreshold)
            {
                _steerHoldMs += delta;
            }
            else
            {
                _steerHoldMs = 0;
            }
        }

        _lastUpdateTick = tickMs;

        // 转向历史：只为诊断升档工况，不参与判断（见 _steerHistory 注释）。
        _steerHistory.Enqueue((Math.Abs(packet.SteerNormalized), tickMs));
        while (_steerHistory.Count > 0 && tickMs - _steerHistory.Peek().Tick > SteerHistoryMs)
        {
            _steerHistory.Dequeue();
        }

        // 行驶闸（2026-12-11 用户要求「原地轰油门什么都不记录」）：
        // 车没动就完全不学习 —— 不建档案、不记最高档、不记断油、不记升挡、不攒档内峰值。
        // 理由：原地顶在限速器上的锯齿（falls ≥ 3、车速恒定）与真断油在数据上**无法区分**，
        // 车库 / 停车又分不出来（`IsRaceOn` 在车库照样是 1，见 telemetry-redline.md），
        // 唯一能区分的是「车有没有在走」。量程窗口早就有同一道闸（MaxRpmSpeedGateKmh）。
        bool moving = packet.SpeedKmh >= MaxRpmSpeedGateKmh;

        string[] pendingLogs;
        Dictionary<string, ShiftPointProfile>? saveSnapshot = null;
        int logCount;
        string? maxRpmLog = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            pendingLogs = new string[5];
            logCount = 0;
            // ⚠️ 换车判定必须**先于** BuildKey，且**不能**靠档案键 —— 档案键里含量程，
            // 而量程又要靠这个判定来重置，互相依赖会死锁（2026-12-02 踩过）。
            // 这里只用不含量程的车辆身份字段。
            //
            // ⚠️⚠️ **量程缓存的重置条件必须比档案键更严**（2026-12-02 修，见下）：
            // 「换车身份」和「清量程」是**两件事**，不能用同一个键判断。
            string carIdentity = BuildCarIdentity(packet);
            if (!string.Equals(carIdentity, _activeCarIdentity, StringComparison.Ordinal))
            {
                _activeCarIdentity = carIdentity;
            }

            // 量程缓存只用「真正换了车/发动机」的字段判断，**不含 CarPerformanceIndex**。
            //
            // 为什么把 PI 排除掉：PI 是**调校**的产物，改齿比/减重/换轮胎都会让它变，
            // 而 `EngineMaxRpm` 是车辆（发动机）的静态规格，**改调校根本不会改变它**。
            // 原来两者共用 `BuildCarIdentity`，于是「中途换调校」被当成换车 →
            // `_stableMaxRpm = 0` → 立刻采信当帧 `EngineMaxRpm`。而游戏在换挡/减速/进菜单的
            // 过渡帧会吐出**偏小**的量程（实测同一辆车平时 9999.995、偶发 8999.x），
            // 一帧抖动就把量程钉小，而 `cut` 不变 → `cut/max` 变大 → **红区突然变大**。
            // 实测 car 1124：max 从 8000 掉到 7800，红区就从 80.3% 涨到 84.2%。
            // 用户实测反馈「中间换了一次调教，跑到 10 档突然减速时红区变大」正是这条。
            string rpmIdentity = BuildRpmIdentity(packet);
            if (!string.Equals(rpmIdentity, _activeRpmIdentity, StringComparison.Ordinal))
            {
                _activeRpmIdentity = rpmIdentity;

                // 换车 / 换发动机：量程窗口必须清空，否则会把上一辆车的量程套到新车上
                // （换的发动机量程更小时红区会算错）。
                // 2026-12-10：清窗口而不只是清缓存 —— 窗口里残留的旧高值同样会顶住新量程。
                _stableMaxRpm = 0;
                _maxRpmWindow.Clear();
                _lastMaxRpmSampleTick = long.MinValue;
                maxRpmLog = null;
            }

            // 量程窗口要**先**更新，下一行的 BuildKey 才用得上新的量程。
            // 日志不能在锁内写盘（会占住学习状态锁），交回锁外打印。
            string? windowLog = UpdateMaxRpmWindow(packet, tickMs);
            if (windowLog is not null)
            {
                maxRpmLog = windowLog;
            }

            string key = BuildKey(packet);
            if (!string.Equals(key, _activeKey, StringComparison.Ordinal))
            {
                _activeKey = key;
                _cutWindow.Clear();
            }

            if (!moving)
            {
                // 停着：把断油窗口清掉，否则起步后头 1.2 秒会和原地攒的样本混在一起。
                _cutWindow.Clear();
            }
            else
            {
                ShiftPointProfile profile = GetOrCreateProfile(key, StableMaxRpm(packet));

                // 最高档位每帧记录（不受 WOT/断油采样条件限制），换挡提示用它判断是否最高档。
                // 只接受 1~10 的有效前进档：11 是换挡中、0/-1 是空档/倒挡。
                // 曾漏掉这层判断，导致每辆车 MaxGearSeen 都被记成 11，换挡提示永不亮。
                // 原地拨档把同样不能记（否则车库里拨到 10 档，这辆车就永远不再提示升挡）。
                if (packet.GearNumber is >= 1 and <= 10 && packet.GearNumber > profile.MaxGearSeen)
                {
                    profile.MaxGearSeen = packet.GearNumber;
                }

                ObserveCut(packet, tickMs, profile, ref pendingLogs, ref logCount);
                ObserveUpshift(packet, profile, ref pendingLogs, ref logCount);
            }

            if (tickMs - _lastSaveTick > SaveIntervalMs)
            {
                _lastSaveTick = tickMs;
                // 深复制必须在 _gate 内完成，序列化和磁盘 I/O 交给锁外的后台工作线程。
                saveSnapshot = CloneProfilesLocked();
            }
        }

        if (saveSnapshot is not null)
        {
            QueueBackgroundSave(saveSnapshot);
        }

        // 诊断文件逐行开关并会等待自身锁，绝不能占用学习状态锁或渲染线程。
        for (int i = 0; i < logCount; i++)
        {
            string logMessage = pendingLogs[i];
            Task.Run(() => Diagnostics.Write(logMessage));
        }

        // 量程变化同样放到锁外写，日志本身不参与任何判定。
        if (maxRpmLog is not null)
        {
            string rpmLogMessage = maxRpmLog;
            Task.Run(() => Diagnostics.Write(rpmLogMessage));
        }

        // 只记录有效前进档（1~10）；0/-1（空档/倒挡）和 11（换挡中）都不算。
        int gear = packet.GearNumber;
        if (gear >= 1 && gear <= 10)
        {
            if (gear != _lastGear)
            {
                Diagnostics.Write($"[档位] {_lastGear} -> {gear} 转速={packet.CurrentEngineRpm:F0} 油门={packet.ThrottleNormalized:F2} 滑移={AverageSlip(packet):F2}");
            }

            // 档内峰值必须**在 ObserveUpshift 之后**维护：换挡那一帧先由 ObserveUpshift 取走旧档峰值，
            // 这里再清零，否则新档的低转会顶掉旧档的真实峰值。
            // 档位变了（升/降都算）→ 本帧不采样，避免「降档瞬间被拖到限速器」那种脏峰值入库。
            if (gear != _peakGear)
            {
                _peakGear = gear;
                _gearPeakRpm = 0;
            }
            else if (!moving)
            {
                // 停着不攒峰值：原地轰到 8500 的峰值不能变成起步后第一次升挡的样本。
                _gearPeakRpm = 0;
            }
            else if (packet.CurrentEngineRpm > _gearPeakRpm && IsPeakSampleEligible(packet))
            {
                _gearPeakRpm = packet.CurrentEngineRpm;
            }

            _lastGear = gear;
            _lastRpm = packet.CurrentEngineRpm;
            _lastThrottle = packet.ThrottleNormalized;
            _lastSteer = packet.SteerNormalized;
            _lastSlip = AverageSlip(packet);
        }

    }

    /// <summary>
    /// 档内峰值是否采信。**打滑路段整段丢弃**（2026-11-30 用户拍板）：
    /// 打滑时轮胎空转会把转速糊高，那个峰值不是这台车真实能到的转速；
    /// 代价是打滑路段的升挡点学不到 —— 用户原话「打滑还加速那是争分夺秒的比赛，我们不记录」。
    /// 口径与升挡样本门槛（`ShiftSamplingThrottle` / `ShiftSamplingSlip`）保持一致。
    /// </summary>
    private static bool IsPeakSampleEligible(in ForzaDataPacket packet)
    {
        return packet.ThrottleNormalized >= ShiftSamplingThrottle
            && AverageSlip(packet) <= ShiftSamplingSlip;
    }

    /// <summary>红区起点占最大转速的比例，供绘制红线区起点。</summary>
    /// <remarks>
    /// <para>
    /// **断油优先**（2026-11-22 定）：能学到断油点的是手动挡，红区由断油**往前推**，
    /// 红区 = Max − (Max−断油) × k，k 按断油点离上限的距离分档（越近红区越窄）。
    /// 这个值只跟断油点走，采集再多也不会漂。
    /// </para>
    /// <para>
    /// **不能拿升挡点当红区**（2026-11-21 试过，2026-11-22 用户实机发现回退）：
    /// 手动挡玩家是照着换挡提示换挡的，而提示点 = 断油 × 0.98，
    /// 于是升挡样本天然挤在断油点下方，拿它当红区等于把红区顶到断油附近 ——
    /// 红区带被压窄，而且升挡点会随驾驶习惯一路走高，表现为「红区逐步变窄」。
    /// 实测 4221 升挡点首末差 +425 转，红区从 86.8% 一路爬到 92.4%，而断油公式稳在 90.0%。
    /// </para>
    /// <para>
    /// 自动挡才用升挡中位数：游戏在红区前就自动升档，永远碰不到限速器，学不到断油。
    /// </para>
    /// </remarks>
    public double GetRedlineRatio(in ForzaDataPacket packet)
    {
        double max = StableMaxRpm(packet);
        (double cut, bool learned) = GetCutRpmInfo(packet);

        if (!learned)
        {
            // 自动挡：断油学不到，只能看游戏在哪里换挡；换挡点之后才是红区。
            double? shiftRpm = GetMedianShiftRpm(packet);
            if (shiftRpm is double autoShift && autoShift > 0)
            {
                return Math.Clamp(ClampToMaxWot(packet, autoShift) / max, 0.50, 0.98);
            }

            // 一条样本都没有时的兜底：用「全油门跑到过的最高转速」。
            // 它不依赖采样时机，比固定 0.90 更贴近这台车实际能到的地方。
            double maxWot = ValidMaxWotRpm(packet);
            if (maxWot > 0)
            {
                return Math.Clamp(maxWot / max, 0.50, 0.98);
            }

            return AutoRedlineRatio;
        }

        double margin = Math.Max(0, max - cut);
        double cutRatio = cut / max;
        double factor = cutRatio < LowCutRatioThreshold ? RedlineWidthFactorLow : RedlineWidthFactorHigh;
        double redline = max - (margin * factor);

        return Math.Clamp(redline / max, 0.50, 0.98);
    }

    /// <summary>
    /// 有效的 `MaxWotRpm`；触到满表（饱和）时视为脏值返回 0。
    /// <para>
    /// 实测 car 1124 的 `MaxWotRpm` 被强行降档拖到 7999.995（= EngineMaxRpm），
    /// 这种值拿去当红区或当上界会把红区钉死在满表，必须先挡掉。
    /// </para>
    /// </summary>
    /// <summary>
    /// 稳定的「最大转速」（量程）取值：**纯读缓存**，由 <see cref="UpdateMaxRpmWindow"/> 维护。
    /// <para>
    /// **2026-12-10 改**：原来是「只升不降」的懒更新，副作用是量程被一次偏大的读数钉死后
    /// 永远降不回来（用户实测：车库轰油门读到 11000，换成同缸数的 9000 发动机后仍是 11000，
    /// 红区分母错到 8250/11000=75% 而实际应为 91.7%）。
    /// 现在改为「最近 <see cref="MaxRpmWindowMs"/> 内的最大值」，见 <see cref="UpdateMaxRpmWindow"/>。
    /// </para>
    /// <para>
    /// 缓存还没有值时（刚启动第一帧）用当前帧兜底；当前帧也无效时用 8000。
    /// </para>
    /// </summary>
    private double StableMaxRpm(in ForzaDataPacket packet)
    {
        lock (_gate)
        {
            if (_stableMaxRpm > 1)
            {
                return _stableMaxRpm;
            }

            // 窗口还没攒到样本（起步 / 刚换车）：用当前帧兜底，但不写缓存、不污染窗口。
            double raw = packet.EngineMaxRpm;
            return raw > 1 ? raw : 8000;
        }
    }

    /// <summary>
    /// 只维护量程窗口，不学习任何红区/换挡数据。
    /// <para>
    /// 给渲染层用：**红区校正关闭时 <see cref="Update"/> 不会被调用**，
    /// 但表盘刻度和红区分母仍然要跟着换发动机后的新量程走，所以需要这条独立入口。
    /// </para>
    /// <para>
    /// 与 <see cref="Update"/> 内部的调用是**幂等**的：窗口有 100ms 采样间隔，
    /// 同一 tick 重复进来会被直接挡掉，不会重复入队。
    /// </para>
    /// </summary>
    public void TrackMaxRpm(in ForzaDataPacket packet, long tickMs)
    {
        string? log;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            log = UpdateMaxRpmWindow(packet, tickMs);
        }

        if (log is not null)
        {
            string message = log;
            Task.Run(() => Diagnostics.Write(message));
        }
    }

    /// <summary>
    /// 维护量程窗口：只采信**行驶中**的 `EngineMaxRpm`，取最近 <see cref="MaxRpmWindowMs"/> 的最大值。
    /// <para>
    /// 调用点必须在学习状态锁**内**；日志通过返回值交给调用方在锁外打印。
    /// </para>
    /// </summary>
    /// <returns>需要写日志时就返回日志文本，否则 null。</returns>
    private string? UpdateMaxRpmWindow(in ForzaDataPacket packet, long tickMs)
    {
        double raw = packet.EngineMaxRpm;

        // 菜单 / 车库不吐有效量程。
        if (raw <= 1)
        {
            return null;
        }

        // 行驶闸：停着轰油门（速度 0）读到的是表底读数，不是这辆车实际跑出来的量程。
        if (packet.SpeedKmh < MaxRpmSpeedGateKmh)
        {
            return null;
        }

        // 采样降频：每 100ms 一个样本就够，60fps 下不必每帧都塞。
        if (_lastMaxRpmSampleTick != long.MinValue
            && tickMs - _lastMaxRpmSampleTick < MaxRpmSampleIntervalMs)
        {
            return null;
        }

        _lastMaxRpmSampleTick = tickMs;
        _maxRpmWindow.Enqueue((tickMs, raw));

        while (_maxRpmWindow.Count > 0 && tickMs - _maxRpmWindow.Peek().Tick > MaxRpmWindowMs)
        {
            _maxRpmWindow.Dequeue();
        }

        double windowMax = 0;
        foreach ((long _, double value) in _maxRpmWindow)
        {
            if (value > windowMax)
            {
                windowMax = value;
            }
        }

        if (windowMax <= 1)
        {
            return null;
        }

        // 变化超过 1% 才采纳，避免窗口滑动时的浮点抖动反复改写。
        bool firstValue = _stableMaxRpm <= 1;
        if (!firstValue && Math.Abs(windowMax - _stableMaxRpm) <= _stableMaxRpm * 0.01)
        {
            return null;
        }

        double previous = _stableMaxRpm;
        _stableMaxRpm = windowMax;

        // 节流：窗口滑动可能连续变化，2 秒最多打一条。
        if (!firstValue
            && _lastMaxRpmLogTick != long.MinValue
            && tickMs - _lastMaxRpmLogTick < MaxRpmLogIntervalMs)
        {
            return null;
        }

        _lastMaxRpmLogTick = tickMs;
        return firstValue
            ? $"[量程] EngineMaxRpm 初始 {windowMax:F0}（近 {MaxRpmWindowMs / 1000} 秒窗口最大值）"
            : $"[量程] EngineMaxRpm {previous:F0} → {windowMax:F0}（近 {MaxRpmWindowMs / 1000} 秒窗口最大值）";
    }

    /// <summary>
    /// 记住的最大转速。初值 0 表示「还没见过有效值」。
    /// <para>
    /// 与 <c>HudScene._maxRpm</c> 是**两份独立的缓存**：那是渲染层的兜底，
    /// 这里是 Core 层的，因为 learner 的公开 API 只收 <see cref="ForzaDataPacket"/>，
    /// 拿不到界面层已经算好的有效值。
    /// </para>
    /// </summary>
    private double _stableMaxRpm;

    /// <summary>量程窗口：最近 <see cref="MaxRpmWindowMs"/> 内、行驶中见过的 (tick, EngineMaxRpm)。</summary>
    private readonly Queue<(long Tick, double Rpm)> _maxRpmWindow = new();

    private long _lastMaxRpmSampleTick = long.MinValue;
    private long _lastMaxRpmLogTick = long.MinValue;

    /// <summary>
    /// 当前量程（最近窗口内的最大值），供渲染层画刻度/红区用。
    /// <para>
    /// **渲染层必须用这一个值**，不要自己再维护一份「只升不降」的缓存 ——
    /// 两份不一致时，learner 按 9000 算出 91.7% 的红区会被画到 11000 的刻度盘上。
    /// </para>
    /// </summary>
    public double CurrentMaxRpm
    {
        get
        {
            lock (_gate)
            {
                return _stableMaxRpm > 1 ? _stableMaxRpm : 8000;
            }
        }
    }

    private double ValidMaxWotRpm(in ForzaDataPacket packet)
    {
        double max = StableMaxRpm(packet);

        lock (_gate)
        {
            if (!_profiles.TryGetValue(BuildKey(packet), out ShiftPointProfile? profile))
            {
                return 0;
            }

            double maxWot = profile.MaxWotRpm;
            return maxWot > 0 && maxWot < max * CutSaturationRatio ? maxWot : 0;
        }
    }

    /// <summary>
    /// B 的**上界**钳制：升挡点不可能高于这台车全油门实际跑到过的最高转速。
    /// <para>
    /// 注意方向 —— 参考仓库的 `_is_plausible()` 是**下限**校验，不能照搬（理由是候选系统性偏低，
    /// 见 <see cref="SteerHoldThreshold"/> 上面的说明）。这里只往**低**处挡，不会误伤正确值。
    /// </para>
    /// <para>
    /// 对 3960/2993 这类「偏低」的车它**不会触发**（8068 &lt; 8424、3880 &lt; 4598），
    /// 真正起作用的是 A（档内峰值）；B 专门对付将来可能出现的「样本偏高」脏值。
    /// </para>
    /// </summary>
    private double ClampToMaxWot(in ForzaDataPacket packet, double shiftRpm)
    {
        double maxWot = ValidMaxWotRpm(packet);
        return maxWot > 0 && shiftRpm > maxWot ? maxWot : shiftRpm;
    }

    /// <summary>(预警、最佳换挡) 的转速比例，供换挡提示。</summary>
    public (double Warn, double Best) GetShiftHintRatios(in ForzaDataPacket packet)
    {
        (double cut, _) = GetCutRpmInfo(packet);
        double max = StableMaxRpm(packet);
        return (
            Math.Clamp(cut * WarnFactor / max, 0.30, 1.0),
            Math.Clamp(cut * ShiftFactor / max, 0.30, 1.0));
    }

    /// <summary>该车已见最高的 WOT 转速；自动挡用它作为断油估计。</summary>
    public double GetMaxWotRpm(in ForzaDataPacket packet)
    {
        lock (_gate)
        {
            return _profiles.TryGetValue(BuildKey(packet), out ShiftPointProfile? profile)
                ? profile.MaxWotRpm
                : 0;
        }
    }

    /// <summary>
    /// 当前车辆是否已学到断油点。
    /// <para>
    /// **必须走 <see cref="GetCutRpmInfo"/> 的判定，不能只看 `CutRpm > 0`**（2026-12-01 修）。
    /// 旧实现直接读 `profile.CutRpm`，漏掉了饱和过滤 —— 对 car 1124 那种 7960（= 99.5% max）
    /// 的存量脏值，它说「学到了」而 <see cref="GetCutInfo"/> 说「没学到」，
    /// 同一个问题两个公开 API 给出**相反答案**。谁拿它做判断都会踩坑。
    /// </para>
    /// </summary>
    public bool HasLearnedCut(in ForzaDataPacket packet)
    {
        return GetCutRpmInfo(packet).Learned;
    }

    /// <summary>
    /// 断油值取**最近 3 个样本**的中位数，而不是全部历史的中位数。
    /// 理由（2026-11-21 用户提出）：旧的学习值一旦学错，用全历史中位数会被陈旧样本永久锚住，
    /// 新样本再准也纠正不过来。只取最近 3 个，旧值会随新样本自然淘汰，等于给了自动纠错能力。
    /// </summary>
    /// <remarks>
    /// **饱和样本在读的时候也要挡**（2026-11-22）：采样侧已经有 <see cref="CutSaturationRatio"/> 那道闸，
    /// 但存量数据里还留着修复之前学进去的脏值 —— 实测 car 1124 的断油 = 7960 = 99.5% max，
    /// 是当年强行降档把转速拖到限速器学的。这种值拿去套公式会得到 98% 的红区，整辆车报废。
    /// 读时视为「没学到」，让它回落到升挡中位数，不用让用户手工清档。
    /// </remarks>
    private (double Rpm, bool Learned) GetCutRpmInfo(in ForzaDataPacket packet)
    {
        double max = StableMaxRpm(packet);
        double saturation = max * CutSaturationRatio;

        lock (_gate)
        {
            if (_profiles.TryGetValue(BuildKey(packet), out ShiftPointProfile? profile))
            {
                if (profile.CutValues.Count > 0)
                {
                    int take = Math.Min(RecentCutSampleCount, profile.CutValues.Count);
                    List<double> recent = profile.CutValues
                        .GetRange(profile.CutValues.Count - take, take)
                        .Where(value => value > 0 && value < saturation)
                        .ToList();

                    if (recent.Count > 0)
                    {
                        return (Median(recent), true);
                    }
                }

                // 兼容旧版本数据（只有单一 CutRpm，没有样本列表）。
                // 同样是饱和脏值就当作没学到。
                if (profile.CutRpm is double legacy && legacy > 0 && legacy < saturation)
                {
                    return (legacy, true);
                }
            }
        }

        return (max * FallbackRedlineRatio, false);
    }

    /// <summary>清空全部车辆的学习结果（内存 + 磁盘 + 量程缓存），**不留任何残留**。</summary>
    /// <remarks>
    /// <para>
    /// 给设置页的「清空自学习数据」用（2026-11-26 用户提出）。
    /// 有些脏值会让某辆车**永久**学不到新断油点 —— 实测 car 1124 的 `MaxWotRpm` 被强行降档
    /// 拖到满表后，与 0.99 饱和过滤正好卡成「窗口最大转速永远差一丝」的死锁，代码里没有出口，
    /// 只能清档重学。与其在代码里猜哪个值脏了，不如把清档能力交给用户。
    /// </para>
    /// <para>
    /// ⚠️ **只清 `_profiles` 不算清空**（2026-12-11 用户要求「完整删除所有、不许有残留」）。
    /// 量程缓存（`_stableMaxRpm` + 窗口 + 采样节流 tick）和车辆身份都**不进 json**，
    /// 却直接决定新档案的**键**：清空后第一帧若还沿用旧量程 11000，
    /// 新档案照样叫 `4120|3|700|11000|2|6`，学到的 8250 一除就是 74.9% —— 用户看到的
    /// 就是「清了空，红区还是错的」（1.2.4 与 1.2.5 实测同样如此，见 temp/_cmp124 的对照模拟）。
    /// 档内峰值同样是残留：不清掉的话，清空后第一次升挡会拿清空前的转速当样本入库。
    /// </para>
    /// </remarks>
    public void ClearAll()
    {
        lock (_gate)
        {
            _profiles.Clear();
            _activeKey = string.Empty;
            _activeCarIdentity = null;
            _activeRpmIdentity = null;
            _cutWindow.Clear();

            // 量程：缓存、窗口、采样节流全部归零，让清空后的第一帧重新从当帧读数起算。
            _maxRpmWindow.Clear();
            _stableMaxRpm = 0;
            _lastMaxRpmSampleTick = long.MinValue;
            _lastMaxRpmLogTick = long.MinValue;

            // 档内峰值与「上一帧档位」：都属于学习的中间态。
            // `_peakGear = 0` 让下一帧按当前档位重采；`_lastGear` 归零则保证清空后的下一帧
            // 不可能被判成「升了一档」（真升挡只会发生在清空之后），不会把清空前的帧值当样本。
            _peakGear = 0;
            _gearPeakRpm = 0;
            _lastGear = int.MinValue;

            RequestSaveLocked();
        }

        Flush();
    }

    /// <summary>没有学习器实例时（GPU 覆盖层启动失败）直接清磁盘，避免提示与实际不符。</summary>
    public static void ClearStorage(string storageDirectory)
    {
        string path = Path.Combine(storageDirectory, "shift-learning.json");
        try
        {
            Directory.CreateDirectory(storageDirectory);
            Dictionary<string, ShiftPointProfile> empty = new(StringComparer.Ordinal);
            AtomicFileWriter.WriteAllText(path, JsonSerializer.Serialize(empty, SerializerOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Diagnostics.Write("换挡学习数据清空失败: " + ex.Message);
        }
    }

    private static double Median(List<double> values)
    {
        double[] sorted = values.OrderBy(value => value).ToArray();
        int middle = sorted.Length / 2;
        return sorted.Length % 2 == 1
            ? sorted[middle]
            : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    /// <summary>
    /// 当前车辆的「典型升挡转速」。**只在学不到断油时**（自动挡）才拿来当红区。
    /// <para>
    /// 取**最近 3 条**升挡样本的中位数。这是 2026-11-22 用户拍板的取法：
    /// 不做档位过滤（曾提议排除 ≤3 档的早换样本，被否），也不按高转分组 ——
    /// 只认时间上最新的 3 条，新样本一进来旧的学习值自然淘汰，学错了也能被纠正。
    /// </para>
    /// <para>
    /// 曾试过「取最高 3 条」，会专挑偶发的超转样本，已被否决，不要改回去。
    /// 手动挡不要拿这个值当红区，原因见 <see cref="GetRedlineRatio"/>。
    /// </para>
    /// </summary>
    private double? GetMedianShiftRpm(in ForzaDataPacket packet)
    {
        lock (_gate)
        {
            if (_profiles.TryGetValue(BuildKey(packet), out ShiftPointProfile? profile))
            {
                double[] sorted = profile.Shifts
                    .Where(sample => sample.Gear > 1 && sample.Rpm > 0)
                    .TakeLast(RecentShiftSampleCount)
                    .Select(sample => sample.Rpm)
                    .OrderBy(rpm => rpm)
                    .ToArray();

                if (sorted.Length >= MinShiftSamplesForRedline)
                {
                    // 2026-11-30 修：原本写的是 `values[values.Length / 2]`，
                    // 偶数条时取的是**上一个元素**而不是中间两个的平均值 —— 样本 1→2 条时取值会跳变。
                    // 改走统一的 Median()，与断油点同一个口径。
                    return Median(sorted.ToList());
                }
            }
        }

        return null;
    }

    /// <summary>断油点与最大转速；用于换挡提示灯组计算。</summary>
    public (double CutRpm, double MaxRpm, bool Learned) GetCutInfo(in ForzaDataPacket packet)
    {
        double max = StableMaxRpm(packet);
        (double cut, bool learned) = GetCutRpmInfo(packet);
        return (cut, max, learned);
    }

    /// <summary>该车已学到的最高档位；0 表示还没学到。</summary>
    public int GetMaxGearSeen(in ForzaDataPacket packet)
    {
        lock (_gate)
        {
            return _profiles.TryGetValue(BuildKey(packet), out ShiftPointProfile? profile)
                ? profile.MaxGearSeen
                : 0;
        }
    }

    /// <summary>换挡点中位数（排除 1 档），供后续换挡提示使用。</summary>
    public double? GetShiftPointRpm(in ForzaDataPacket packet)
    {
        return GetMedianShiftRpm(packet);
    }

    private ShiftPointProfile GetOrCreateProfile(string key, double engineMaxRpm)
    {
        if (!_profiles.TryGetValue(key, out ShiftPointProfile? profile))
        {
            // ⚠️ 传进来的必须是**稳定化后**的量程（调用方已传 `StableMaxRpm`），
            // 不能是当帧 `packet.EngineMaxRpm` —— 过渡帧的偏小值会被永久写进档案。
            profile = new ShiftPointProfile();
            _profiles[key] = profile;
        }

        return profile;
    }

    private void ObserveCut(
        in ForzaDataPacket packet,
        long tickMs,
        ShiftPointProfile profile,
        ref string[] pendingLogs,
        ref int logCount)
    {
        bool wot = packet.ThrottleNormalized >= WotThreshold && packet.BrakeNormalized <= 0.05;
        double maxRpm = StableMaxRpm(packet);
        double rpm = packet.CurrentEngineRpm;

        // 降档立刻清窗：高速降档刹车的瞬间，转速会被档位拖到限速器，
        // 锯齿特征和断油几乎一样，会污染学习结果（2026-11-21 用户实测发现）。
        if (_lastGear >= 1 && packet.GearNumber >= 1 && packet.GearNumber < _lastGear)
        {
            _cutWindow.Clear();
            return;
        }

        if (!wot
            || packet.GearNumber is < 1 or > 10
            || packet.ClutchNormalized > 0.5
            || rpm < maxRpm * CutMinRpmRatio)
        {
            _cutWindow.Clear();
            return;
        }

        // 转速贴满表 = 饱和，不是真断油：
        //   - 强行降档把转速拖到限速器
        //   - 腾空 / 撞墙等异常让转速爆表
        //   - 游戏数值本身到顶
        // 这类样本学进去会让断油点 = Max - 40，红区直接贴到满表（2026-11-21 实测 car 1124）。
        if (rpm >= maxRpm * CutSaturationRatio)
        {
            _cutWindow.Clear();
            return;
        }

        // 打滑时轮胎空转会把转速糊高，锯齿特征和真断油几乎一样，不能当作可用样本。
        // **全档位生效，且 1 档额外收紧**（2026-12-01 修）：
        //   ① 旧实现只挡 1 档（`GearNumber == 1 && slip > 1.2`），而实测 car 4232（自动挡）
        //      是在 **3 档滑移 8.61 / 4 档 7.74** 的降档加速工况下学进假断油 8830 的，
        //      那道闸对 2 档以上完全无效 → 已改成全档位。
        //   ② ⚠️ **改的时候不能把 1 档的 1.2 一起放宽到 1.5**：1 档齿比最密，轮胎最容易空转，
        //      原先单给它的是更严的 1.2。直接换成 `slip > ShiftSamplingSlip(1.5)` 等于**放宽了**
        //      1 档，实测（2026-12-01 04:35 那局）`MaxWotRpm` 又爬到 8852（98.4%）。
        //      现在两条并列：全档位 1.5 是**新增**下限，1 档 1.2 是**保留**的旧限制。
        double slip = AverageSlip(packet);
        if (slip > ShiftSamplingSlip
            || (packet.GearNumber == 1 && slip > CutSlipGearOne))
        {
            _cutWindow.Clear();
            return;
        }

        // 持续转弯（方向盘按住超过 0.5 秒）不是直线加速，丢弃窗口；
        // 直线上的短促修正不受影响。
        if (_steerHoldMs > SteerHoldLimitMs)
        {
            _cutWindow.Clear();
            return;
        }

        if (rpm > profile.MaxWotRpm)
        {
            profile.MaxWotRpm = rpm;
        }

        while (_cutWindow.Count > 0 && tickMs - _cutWindow.Peek().Tick > CutWindowMs)
        {
            _cutWindow.Dequeue();
        }

        _cutWindow.Enqueue((rpm, packet.SpeedKmh, tickMs));
        if (_cutWindow.Count < CutMinSamples)
        {
            return;
        }

        (double Rpm, double SpeedKmh, long Tick)[] samples = _cutWindow.ToArray();
        double windowMax = double.MinValue;
        double windowMin = double.MaxValue;
        int rises = 0;
        int falls = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            windowMax = Math.Max(windowMax, samples[i].Rpm);
            windowMin = Math.Min(windowMin, samples[i].Rpm);
            if (i > 0)
            {
                if (samples[i].Rpm > samples[i - 1].Rpm)
                {
                    rises++;
                }
                else if (samples[i].Rpm < samples[i - 1].Rpm)
                {
                    falls++;
                }
            }
        }

        // 真实断油是锯齿：峰值不再上升且反复回落；普通加速只有上升、没有回落。
        // 阈值随排量/动力水平分三档 —— 小马力车复油后转速回升很软，锯齿常常只有 45~60 rpm。
        // 防误判主要靠下面的「转速平台 drift ≤ 40」和 falls ≥ 3，幅度阈值只负责挡掉完全没起伏的匀速。
        double amplitude = maxRpm < LowRpmEngineMax
            ? CutSawAmplitudeRpmMinimal
            : CutSawAmplitudeRpmHigh;
        if (rises < CutMinRises || falls < CutMinFalls || windowMax - windowMin < amplitude)
        {
            return;
        }

        int half = samples.Length / 2;
        double firstSpeedSum = 0;
        double secondSpeedSum = 0;
        double firstHalfMax = double.MinValue;
        double secondHalfMax = double.MinValue;
        for (int i = 0; i < samples.Length; i++)
        {
            if (i < half)
            {
                firstSpeedSum += samples[i].SpeedKmh;
                firstHalfMax = Math.Max(firstHalfMax, samples[i].Rpm);
            }
            else
            {
                secondSpeedSum += samples[i].SpeedKmh;
                secondHalfMax = Math.Max(secondHalfMax, samples[i].Rpm);
            }
        }

        // 断油平台时动力中断；但**车速仍可能上升**——断油只切断推力，惯性还在，
        // 低档短齿比的车尤其明显（1 档一个断油周期约 +2.6 km/h）。
        // 所以低档放宽到 5 km/h，高档维持 1.5：真正用来防「高转巡航」的是下面的转速平台判定。
        double speedRiseLimit = packet.GearNumber <= CutLowGearThreshold
            ? CutSpeedRiseToleranceLowGear
            : CutSpeedRiseTolerance;
        double firstSpeedAvg = firstSpeedSum / half;
        double secondSpeedAvg = secondSpeedSum / (samples.Length - half);
        double speedDelta = secondSpeedAvg - firstSpeedAvg;

        if (speedDelta > speedRiseLimit)
        {
            return;
        }

        // 车速明显下降 → 这是降档制动 / 拖档，不是断油（断油时车速只涨不跌）。
        if (speedDelta < -CutSpeedDropTolerance)
        {
            return;
        }

        // 转速平台（主判据）：断油时两半段的峰值都贴着限速器，差值很小；
        // 高转巡航 / 上坡 WOT 时转速还在爬，这条会失败。
        // 后半段仍明显高于前半段 → 还在加速，不是平台。
        if (secondHalfMax - firstHalfMax > CutPlatformDriftRpm)
        {
            return;
        }

        // 断油点不可能明显低于该车已跑到的最高 WOT 转速；
        // 高转巡航/转向时转速停在较低区间，不满足这条会被拒绝。
        if (profile.MaxWotRpm > 0 && windowMax < profile.MaxWotRpm * MaxWotTolerance)
        {
            return;
        }

        // 只接受「当前帧仍在断油峰值附近」的样本。
        // 门槛必须跟着实际锯齿幅度走：高动力车锯齿 100 rpm，谷底时 |rpm - windowMax| 就有 100，
        // 用固定的 80（CutExtensionRpm*2）会把谷底那一半样本全丢掉。
        if (Math.Abs(rpm - windowMax) > amplitude * 1.5)
        {
            return;
        }

        double cut = windowMax - CutExtensionRpm;
        double? median = profile.CutValues.Count > 0 ? Median(profile.CutValues) : null;

        if (median is null)
        {
            // 单次检测先作为候选，第二次落在 ±2% 内才确认，避免换挡抖动被当成断油。
            if (profile.CutCandidate is double candidate
                && Math.Abs(cut - candidate) <= candidate * CutCandidateTolerance)
            {
                double confirmed = (candidate + cut) / 2;
                profile.CutValues.Add(confirmed);
                profile.CutRpm = confirmed;
                profile.CutCandidate = null;
                profile.CutDeviationCount = 0;
                _cutWindow.Clear();
                pendingLogs[logCount++] = $"确认断油点: {confirmed:F0} RPM";
            }
            else
            {
                profile.CutCandidate = cut;
            }

            return;
        }

        if (Math.Abs(cut - median.Value) > median.Value * CutOutlierTolerance)
        {
            // 连续多次偏离旧值 → 旧学习值可能错误（误检/换调校），重新学习。
            profile.CutDeviationCount++;
            if (profile.CutDeviationCount >= CutRelearnDeviationCount)
            {
                profile.CutValues.Clear();
                profile.CutValues.Add(cut);
                profile.CutRpm = cut;
                profile.CutCandidate = null;
                profile.CutDeviationCount = 0;
                _cutWindow.Clear();
                pendingLogs[logCount++] = $"断油点重新学习: {cut:F0} RPM";
            }

            return;
        }

        profile.CutDeviationCount = 0;
        profile.CutValues.Add(cut);
        if (profile.CutValues.Count > MaxCutSamples)
        {
            profile.CutValues.RemoveAt(0);
        }

        // 与 GetCutRpmInfo 保持一致：只用最近 3 个样本，旧值自然淘汰
        int take = Math.Min(RecentCutSampleCount, profile.CutValues.Count);
        profile.CutRpm = Median(profile.CutValues.GetRange(profile.CutValues.Count - take, take));
        _cutWindow.Clear();
        pendingLogs[logCount++] = $"学习断油点: {cut:F0} RPM（近 {take} 样本中位 {profile.CutRpm:F0}，累计 {profile.CutValues.Count}）";
    }

    private void ObserveUpshift(
        in ForzaDataPacket packet,
        ShiftPointProfile profile,
        ref string[] pendingLogs,
        ref int logCount)
    {
        int gear = packet.GearNumber;

        // 换挡瞬间可能出现 0/-1（空档/倒挡）或 11（换挡中），都不算升挡。
        if (gear < 1 || gear > 10)
        {
            return;
        }

        bool upshift = _lastGear >= 1 && gear == _lastGear + 1;
        if (!upshift)
        {
            return;
        }

        // 取**本档位内见过的最高转速**，而不是 `_lastRpm`（上一帧）。
        // `_lastRpm` 是「换挡前最后一帧」，自动挡掉转过程中档位号才变，用它天然偏低 350~630 转。
        // 峰值没采到时（例如这一档全程打滑）才退回 `_lastRpm`，保证不会丢样本。
        double sampledRpm = _gearPeakRpm > 0 ? _gearPeakRpm : _lastRpm;

        bool cleanSample = _lastThrottle >= ShiftSamplingThrottle
            && Math.Abs(_lastSteer) <= ShiftSamplingSteer
            && _lastSlip <= ShiftSamplingSlip
            && sampledRpm > 0;
        if (!cleanSample)
        {
            pendingLogs[logCount++] =
                $"[换挡学习] 跳过 {_lastGear}->{gear}: 油门={_lastThrottle:F2} 转向={_lastSteer:F2} 滑移={_lastSlip:F2} 峰值={_gearPeakRpm:F0} 转速={_lastRpm:F0}";
            return;
        }

        // 诊断：把升档前一秒内转向到过的峰值一并写出来。
        // 升档那一帧转向已回正时，靠这个字段才能看出「这次是弯中压档后补升」。
        double peakSteer = 0;
        foreach ((double AbsSteer, long Tick) entry in _steerHistory)
        {
            if (entry.AbsSteer > peakSteer)
            {
                peakSteer = entry.AbsSteer;
            }
        }

        pendingLogs[logCount++] =
            $"[换挡学习] 记录 {_lastGear}->{gear}: 峰值={sampledRpm:F0} 帧值={_lastRpm:F0} 转向={_lastSteer:F2} 转向峰={peakSteer:F2} 油门={_lastThrottle:F2} 滑移={_lastSlip:F2}";
        AddShiftSample(profile, _lastGear, sampledRpm);
    }

    /// <summary>
    /// 升挡样本入库，带**数据自洽性**过滤。
    /// <para>
    /// 只靠「档位变化方向」挡不住脏样本：car 1124 实测 `5→3`（跨档降档）把转速拖到 6982，
    /// 34 ms 后 `3→4` 完美符合「升一档」，用的还是降档瞬间的转速。
    /// 但**不能用时长门槛**去挡 —— 10 速箱 1 秒连升 4~5 档属正常，每档只停 200~250 ms。
    /// </para>
    /// <para>
    /// 所以改为看「新样本离已有主群多远」：正常车升挡点极差 &lt;2%，
    /// 偏 3% 以上的基本都是假的。连续 5 次偏离才认定是真换调校，此时清空重建。
    /// </para>
    /// </summary>
    private static void AddShiftSample(ShiftPointProfile profile, int gear, double rpm)
    {
        // 1 档容易打滑，换挡点不可靠，不参与统计。
        if (gear <= 1)
        {
            return;
        }

        // 只保留全局最近 MaxShiftSamples 次换挡，不分档位 —— 直接入队、满了踢最老的。
        // 2026-11-28 删掉两道会让样本永远进不来的闸：
        //   ① `MaxShiftSamplesPerGear = 5` 的按档配额（低档位占满后高档位再无位置）；
        //   ② 「同档位 60 转内视为重复」—— 实车同档换挡点极差才 80 转左右，
        //      这条把正常波动全当成重复丢掉，导致每档永远只有 1 条，
        //      所谓「每档 5 条」从未生效，「最近 3 条」实际是「3 个档位各 1 条」。
        profile.Shifts.Add(new GearShiftSample { Gear = gear, Rpm = rpm });
        while (profile.Shifts.Count > MaxShiftSamples)
        {
            profile.Shifts.RemoveAt(0);
        }
    }

    private static double AverageSlip(in ForzaDataPacket packet)
    {
        double sum = Math.Abs(packet.TireCombinedSlipFrontLeft)
            + Math.Abs(packet.TireCombinedSlipFrontRight)
            + Math.Abs(packet.TireCombinedSlipRearLeft)
            + Math.Abs(packet.TireCombinedSlipRearRight);
        return sum / 4.0;
    }

    /// <summary>
    /// 车辆身份（**不含量程**），用于「是否换车了」的判断。
    /// <para>
    /// ⚠️ 为什么不能用 <see cref="BuildKey"/> 兼任：档案键里含 `EngineMaxRpm`，
    /// 而量程缓存的重置又依赖这个判定 —— 两者互相依赖会形成死锁
    /// （键跟着缓存变、缓存等着键变，换车后永远重置不掉）。
    /// 这里只用不含量程的静态字段，把两件事拆开。
    /// </para>
    /// <para>
    /// ⚠️ **本方法含 `CarPerformanceIndex`，不能拿来决定要不要清量程缓存** ——
    /// 改调校会让 PI 变化，但 `EngineMaxRpm` 不会变。清量程请用
    /// <see cref="BuildRpmIdentity"/>。
    /// </para>
    /// </summary>
    private static string BuildCarIdentity(in ForzaDataPacket packet)
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{packet.CarOrdinal}|{packet.CarClass}|{packet.CarPerformanceIndex}|{packet.DrivetrainType}|{packet.NumCylinders}");
    }

    /// <summary>上一次的车辆身份，用于检测换车。</summary>
    private string? _activeCarIdentity;

    /// <summary>
    /// **量程缓存**的重置判据（2026-12-02 新增）。
    /// <para>
    /// 只含「决定了发动机最大转速」的字段：车辆序号 + 缸数。
    /// **刻意不含 `CarPerformanceIndex`（PI）**：PI 是调校的产物，
    /// 改齿比 / 减重 / 换轮胎都会让它变，但 `EngineMaxRpm` 是发动机的静态规格，
    /// 改调校不会改变它。把 PI 混进来会把「换调校」误判成「换发动机」，
    /// 导致量程缓存被清空并重新采信过渡帧的偏小值 —— 红区随之突然变大。
    /// </para>
    /// <para>
    /// 也不含 `CarClass`：它跟 PI 是同源的档位划分，会随调校一起变。
    /// </para>
    /// </summary>
    private static string BuildRpmIdentity(in ForzaDataPacket packet)
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{packet.CarOrdinal}|{packet.NumCylinders}");
    }

    /// <summary>上一次的「量程身份」，用于决定要不要重置量程缓存。</summary>
    private string? _activeRpmIdentity;

    /// <summary>
    /// 车辆档案键。**不含 `EngineIdleRpm`**（2026-11-28 修）。
    /// <para>
    /// 怠速是**会漂移的实时读数**，不是车辆身份：冷车启动 / 进出菜单 / 换车瞬间会读到
    /// 1011 之类的高值，开起来才回落到 800。拿它当键会导致**同一辆车分裂成两个档案** ——
    /// 实测 car 3886 同时存在 `...|9000|1011|...`（空档案）和 `...|9000|800|...`（有数据），
    /// 写入时在两者之间来回切换，谁都不完整，表现为「红区忽大忽小、玩久了变小」。
    /// </para>
    /// <para>
    /// 其它字段都是静态属性：`CarOrdinal` 是车辆 ID，`CarClass` / `CarPerformanceIndex` /
    /// `DrivetrainType` / `NumCylinders` 是车型属性。
    /// </para>
    /// <para>
    /// ⚠️ **`EngineMaxRpm` 用稳定化后的值，不用当前帧**（2026-12-02 修，这是第二个坑）。
    /// 光把它 `Math.Round` 不够：游戏过渡帧吐出的 8999 量化到千是 **9000**，
    /// 与正常帧的 10000 **仍是两个键**，照样切空档案 → 红区回退 0.90。
    /// 必须走 <see cref="StableMaxRpm"/>（只升不降的缓存），抖动帧才会与正常帧落到同一个键。
    /// </para>
    /// <para>
    /// 换发动机仍能区分：`StableMaxRpm` 在 <see cref="Update"/> 检测到档案键变化时会重置，
    /// 届时新车的新量程会被重新接受，`Math.Round(x/1000)*1000` 再把它归整到千。
    /// </para>
    /// </summary>
    private string BuildKey(in ForzaDataPacket packet)
    {
        // 用稳定化的量程（只升不降的缓存），挡住过渡帧的偏小值 —— 这是抖动的根因。
        double stableRpm = StableMaxRpm(packet);

        // 再量化到千：真换发动机时（9000 ↔ 10000）仍能区分，同时容掉 ±500 的测量噪声。
        double roundedRpm = Math.Round(stableRpm / 1000.0) * 1000.0;

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{packet.CarOrdinal}|{packet.CarClass}|{packet.CarPerformanceIndex}|{roundedRpm}|{packet.DrivetrainType}|{packet.NumCylinders}");
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_storagePath))
            {
                return;
            }

            LoadFile(_storagePath);
            Diagnostics.Write($"换挡学习数据已加载: {_profiles.Count} 辆车");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            Diagnostics.Write("换挡学习数据加载失败，将尝试备份恢复: " + ex.Message);
            string? corruptPath = AtomicFileWriter.BackupCorruptFile(_storagePath);
            if (corruptPath is not null)
            {
                Diagnostics.Write("损坏的学习数据已备份: " + corruptPath);
            }

            string backupPath = _storagePath + ".bak";
            if (!File.Exists(backupPath))
            {
                return;
            }

            try
            {
                _profiles.Clear();
                LoadFile(backupPath);
                Diagnostics.Write($"换挡学习数据已从备份恢复: {_profiles.Count} 辆车");
            }
            catch (Exception backupException) when (backupException is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                _profiles.Clear();
                string? corruptBackup = AtomicFileWriter.BackupCorruptFile(backupPath);
                Diagnostics.Write("学习数据备份也无法读取，回落空档案: " + backupException.Message
                    + (corruptBackup is null ? string.Empty : "；损坏备份已另存: " + corruptBackup));
            }
        }
    }

    private void LoadFile(string path)
    {
        Dictionary<string, ShiftPointProfile>? data =
            JsonSerializer.Deserialize<Dictionary<string, ShiftPointProfile>>(File.ReadAllText(path), SerializerOptions)
            ?? throw new InvalidDataException("学习数据 JSON 字面量为 null");
        Dictionary<string, ShiftPointProfile> loaded = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, ShiftPointProfile> pair in data)
        {
            // 旧版本曾把「换挡中」的 11 也记进最高档，存量数据要顺手清掉，
            // 否则老车永远停在 11，换挡提示的判断永远走不到正常分支。
            if (pair.Value.MaxGearSeen is < 1 or > 10)
            {
                pair.Value.MaxGearSeen = 0;
            }

            loaded[pair.Key] = pair.Value;
        }

        _profiles.Clear();
        foreach (KeyValuePair<string, ShiftPointProfile> pair in loaded)
        {
            _profiles[pair.Key] = pair.Value;
        }
    }

    /// <summary>
    /// 调用方已在状态锁内深复制不可变快照；这里只入队，序列化、写盘都在后台线程完成。
    /// 只保留最新待保存版本；保存失败时快照不清除，下次定时保存、<see cref="Flush"/> 或退出都会重试。
    /// </summary>
    private void QueueBackgroundSave(Dictionary<string, ShiftPointProfile> snapshot)
    {
        lock (_saveGate)
        {
            _pendingSnapshot = snapshot;
            if (_saveTask.IsCompleted)
            {
                _saveTask = Task.Run(ProcessSaveQueue);
            }
        }
    }

    private void RequestSaveLocked()
    {
        QueueBackgroundSave(CloneProfilesLocked());
    }

    private Dictionary<string, ShiftPointProfile> CloneProfilesLocked()
    {
        Dictionary<string, ShiftPointProfile> snapshot = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, ShiftPointProfile> pair in _profiles)
        {
            ShiftPointProfile source = pair.Value;
            snapshot[pair.Key] = new ShiftPointProfile
            {
                CutRpm = source.CutRpm,
                CutValues = [.. source.CutValues],
                CutCandidate = source.CutCandidate,
                CutDeviationCount = source.CutDeviationCount,
                MaxWotRpm = source.MaxWotRpm,
                MaxGearSeen = source.MaxGearSeen,
                ShiftDeviationCount = source.ShiftDeviationCount,
                Shifts = source.Shifts.Select(sample => new GearShiftSample
                {
                    Gear = sample.Gear,
                    Rpm = sample.Rpm,
                }).ToList(),
            };
        }

        return snapshot;
    }

    private void ProcessSaveQueue()
    {
        // 单飞保存期间只保留最新快照；失败快照必须留到下一次成功，不能丢。
        while (true)
        {
            Dictionary<string, ShiftPointProfile>? snapshot;
            lock (_saveGate)
            {
                if (_pendingSnapshot is not null)
                {
                    snapshot = _pendingSnapshot;
                    _pendingSnapshot = null;
                }
                else
                {
                    snapshot = _failedSnapshot;
                }

                if (snapshot is null)
                {
                    return;
                }
            }

            string json;
            try
            {
                // 快照已与状态树脱离；全量 JSON 序列化也只在这个后台工作线程上执行。
                json = JsonSerializer.Serialize(snapshot, SerializerOptions);
                AtomicFileWriter.WriteAllText(_storagePath, json);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                // 失败版本单独保留：即使后续又有更新快照，也不会因互相覆盖而丢失。
                Diagnostics.Write("换挡学习数据保存失败（将重试）: " + ex.Message);
                bool giveUp;
                lock (_saveGate)
                {
                    _failedSnapshot = snapshot;

                    // 退出路径**绝不允许**无界重试：磁盘只读/被占用时写盘必然一直失败，
                    // 而 Dispose 会同步等这个 Task，紧了循环就把退出挂死。
                    // 交给 Flush 拿一个明确的「未保存」，由调用方记日志。
                    giveUp = _shutdownRequested || _disposed;

                    // 正常期间：没有更新的快照就停下等下一次触发，不再原地空转。
                    if (!giveUp && _pendingSnapshot is null)
                    {
                        return;
                    }
                }

                if (giveUp)
                {
                    return;
                }

                // 退避后再试，避免写盘持续失败时把 CPU 吃满。
                Thread.Sleep(SaveRetryDelayMs);
                continue;
            }

            lock (_saveGate)
            {
                if (ReferenceEquals(snapshot, _failedSnapshot))
                {
                    _failedSnapshot = null;
                }

                if (_pendingSnapshot is not null)
                {
                    continue;
                }

                // 成功后才允许关闭；等待中的 Flush 返回即代表这份快照已原子落盘。
                if (!_shutdownRequested)
                {
                    return;
                }

                return;
            }
        }
    }

    /// <summary>等待当前及后续重试保存完成；调用线程不得持有 <see cref="_gate"/>。</summary>
    public bool Flush()
    {
        Task task;
        lock (_saveGate)
        {
            task = _saveTask;
        }

        // 有上限地等：写盘卡住（网络盘掉线、杀软长时间占用）时不能把调用方一起拖死。
        // 超时只是「这次没等到」，失败快照仍保留在内存与调用方手里，不影响数据正确性。
        bool completed;
        try
        {
            completed = task.Wait(FlushTimeout);
        }
        catch (AggregateException)
        {
            // 后台保存线程以未预期异常结束；Wait 会把它包成 AggregateException，
            // 这里转成「没成功」而不是把包装异常丢给调用方（调用方的 catch 认原类型）。
            Diagnostics.Write("换挡学习数据保存线程异常结束，本次视为未落盘。");
            return false;
        }

        if (!completed)
        {
            Diagnostics.Write($"换挡学习数据落盘超过 {FlushTimeout.TotalSeconds:0} 秒未完成，本次不再等待。");
            return false;
        }

        lock (_saveGate)
        {
            return _pendingSnapshot is null && _failedSnapshot is null;
        }
    }

    public void Dispose()
    {
        lock (_saveGate)
        {
            if (_disposed || _shutdownRequested)
            {
                return;
            }

            _shutdownRequested = true;
        }

        bool flushed = Flush();
        if (!flushed)
        {
            Diagnostics.Write("退出时换挡学习数据仍未保存成功；失败快照已保留，下次启动可重试。");
        }

        lock (_gate)
        {
            _disposed = true;
        }

        GC.SuppressFinalize(this);
    }
}
