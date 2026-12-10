namespace ForzaOverlay.Tools.Selftest;

using ForzaOverlay.Core.Learning;
using ForzaOverlay.Core.Telemetry;
using System.Diagnostics;
using System.Runtime.InteropServices;

/// <summary>
/// C1：<see cref="ShiftPointLearner"/> 的自检用例。
/// <para>
/// 这里钉的每一条，都是 AGENTS §8 里用真实故障换来的结论 —— 编译器查不出、只能靠跑。
/// 断言写死具体数值，将来谁改坏了公式，这里立刻红。
/// </para>
/// <para>
/// **不需要 InternalsVisibleTo**：<see cref="ShiftPointLearner"/> 与 <see cref="ForzaDataPacket"/>
/// 都是公开类型，脏数据靠手写 <c>shift-learning.json</c> 注入 —— 那正是线上真实故障的路径
/// （存量脏值落盘后再读回），比直接改 internal 字段更贴近现场。
/// </para>
/// </summary>
internal static class LearnerTests
{
    /// <summary>
    /// 用例的临时工作区，落在本工具自己的输出目录下。
    /// <para>
    /// **不要用 `Path.GetTempPath()`**：本机沙箱对 `%TEMP%` 是只读的，
    /// 全部用例会以 <c>UnauthorizedAccessException</c> 失败（实测 16/16 全红）。
    /// 也**不要用仓库的 `temp/`** —— 那是用户的备份区兼素材区，AGENTS §4.9 明令不要动。
    /// 放在 BaseDirectory 下最干净：跟着 bin 走，删 bin 就没了。
    /// </para>
    /// </summary>
    private static readonly string Root =
        Path.Combine(AppContext.BaseDirectory, "work");

    public static void RunAll()
    {
        Console.WriteLine("C1 单元自检：ShiftPointLearner");
        Console.WriteLine();

        Harness.Case("断油 formula：断油比例 ≥0.88 用系数 1.7", CutFormulaHighFactor);
        Harness.Case("断油 formula：断油比例 <0.88 用系数 1.9", CutFormulaLowFactor);
        Harness.Case("断油 formula：候选需两次命中才确认（第 21 帧）", CutConfirmedOnce);
        Harness.Case("换挡提示：预警 = 断油×0.93，最佳 = 断油×0.98", ShiftHintRatios);

        Harness.Case("零样本：红区回落 0.90（AutoRedlineRatio）", EmptyLearnerFallsBackToAuto);
        Harness.Case("自动挡：红区 = 升挡中位数 ÷ max", AutoUsesMedianShift);
        Harness.Case("升挡中位数：偶数条取中间两个的平均，不是上一个元素", MedianShiftEvenCount);

        Harness.Case("饱和脏值：cut=7960（99.5% max）GetCutInfo 视为没学到", SaturatedCutRejectedOnRead);
        Harness.Case("HasLearnedCut 与 GetCutInfo 结论必须一致（饱和脏值）", HasLearnedCutMatchesCutInfo);
        Harness.Case("HasLearnedCut 与 GetCutInfo 结论必须一致（学到干净值）", HasLearnedCutPositiveCase);
        Harness.Case("饱和脏值：MaxWotRpm=7999.995 不作数，回落 0.90", SaturatedMaxWotRejected);
        Harness.Case("死锁：MaxWotRpm 拖满表后完美锯齿也学不到", MaxWotDeathLock);
        Harness.Case("清档：ClearAll 后重新能学到", ClearAllThenRelearn);

        Harness.Case("MaxGearSeen：11（换挡中）不记入", MaxGearIgnoresEleven);
        Harness.Case("MaxGearSeen：0 / -1 不记入", MaxGearIgnoresNeutral);
        Harness.Case("MaxGearSeen：Load 时把存量的 11 归零", MaxGearLoadSanitizes);

        Harness.Case("BuildKey：不含 EngineIdleRpm，怠速漂移不分裂档案", BuildKeyIgnoresIdleRpm);
        Harness.Case("EngineMaxRpm=0：GetCutInfo 兜底 8000", CutInfoFallbackMaxRpm);

        Harness.Case("量程抖动：EngineMaxRpm 偶发变小，红区不得跟着变大", RedlineStableUnderMaxRpmJitter);
        Harness.Case("换车：CarOrdinal 变了要重置量程缓存", MaxRpmResetsOnCarChange);
        Harness.Case("换调校：PI 变了不得重置量程缓存（红区不能变大）", MaxRpmSurvivesTuneChange);

        Harness.Case("【闸门】低档车速爬升 +2.6 km/h 仍能学到断油", LowGearSpeedRiseStillLearns);
        Harness.Case("【闸门】低档车速爬升 8 km/h 超出放宽上限被拒", LowGearTooFastSpeedRiseRejected);
        Harness.Case("【闸门】高档车速爬升 +4 km/h 被判为高转巡航", HighGearSpeedRiseRejected);
        Harness.Case("【闸门】高档车速爬升 +1.0 km/h 在容差内能学到", HighGearSmallSpeedRiseAccepted);
        Harness.Case("【闸门】低转发动机 80 转小锯齿能学到", LowRpmEngineSmallAmplitudeLearns);
        Harness.Case("【闸门】上爬锯齿（半窗口 +200 转）不是平台", ClimbingSawtoothRejected);
        Harness.Case("【闸门】微爬锯齿（半窗口 +20 转）在平台容差内", SlightDriftStillAccepted);
        Harness.Case("【闸门】油门门槛 0.85：0.824 拒绝 / 0.882 通过", WotThresholdBoundary);
        Harness.Case("【闸门】断油采样滑移闸覆盖全档位：3 档 8.6 拒绝 / 0.4 通过", CutSlipGateCoversAllGears);
        Harness.Case("【闸门】1 档滑移闸比全档位更严：1.35 必须拒绝", CutSlipGateOneStricterThanGlobal);
        Harness.Case("【闸门】滑移 2.0 的升挡样本污染不了中位数", SlipGateSkipsShiftSample);
        Harness.Case("【闸门】转向 0.5 的升挡样本污染不了中位数", SteerGateSkipsShiftSample);
        Harness.Case("【闸门】油门 0.78 的升挡样本污染不了中位数", ThrottleGateSkipsShiftSample);
        Harness.Case("【闸门】滑移/转向/油门临界内时升挡样本必须采到", ShiftGatesAcceptCleanSamples);
        Harness.Case("【闸门】4 档超出放宽分支，走严格容差", AboveLowGearUsesStrictTolerance);
        Harness.Case("【闸门】升挡中位数只取最近 3 条", ShiftMedianUsesRecentThree);
        Harness.Case("【闸门】原地轰油门 50 秒内换 5 次量程（11000→6000）：什么都不许记录", StationaryRevvingRecordsNothing);

        Console.WriteLine();
        Console.WriteLine($"结果：{Harness.Passed} 通过 / {Harness.Failed} 失败（共 {Harness.Passed + Harness.Failed} 条）");
    }

    // ── 断油公式 ────────────────────────────────────────────────────────────

    private static void CutFormulaHighFactor()
    {
        // 8000 转、锯齿峰 7640 → 断油 7600（= 峰 − CutExtensionRpm 40）。
        // 7600/8000 = 0.95 ≥ 0.88 → 窄红区系数 1.7：8000 − (8000−7600)×1.7 = 7320 → 0.915
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            LearnSawtooth(learner, maxRpm: 8000f, gear: 4, highRpm: 7640, lowRpm: 7520, frames: 60);
            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 4);

            Harness.True("应该学到断油", learner.HasLearnedCut(probe));
            Harness.Equal("断油点", learner.GetCutInfo(probe).CutRpm, 7600, 0.5);
            Harness.Equal("红区比例", learner.GetRedlineRatio(probe), 7320.0 / 8000.0, 1e-6);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    private static void CutFormulaLowFactor()
    {
        // 锯齿峰 6840 → 断油 6800。/8000 = 0.85 < 0.88 → 宽红区系数 1.9：
        // 8000 − (8000−6800)×1.9 = 5720 → 0.715
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            LearnSawtooth(learner, maxRpm: 8000f, gear: 4, highRpm: 6840, lowRpm: 6720, frames: 60);
            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 4);

            Harness.True("应该学到断油", learner.HasLearnedCut(probe));
            Harness.Equal("断油点", learner.GetCutInfo(probe).CutRpm, 6800, 0.5);
            Harness.Equal("红区比例", learner.GetRedlineRatio(probe), 5720.0 / 8000.0, 1e-6);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    private static void CutConfirmedOnce()
    {
        // 单次检测只置候选，第二次落在 ±2% 内才确认 —— 避免换挡抖动被当成断油。
        // 帧数实测：第 20 帧填满窗口（CutMinSamples=20）**当帧**就出候选，
        // 第 21 帧第二次检测落在 ±2% 内 → 确认。差一帧就完全测不到这条机制。
        //
        // 别想着改成读 json 数样本条数：落盘靠 `SaveIntervalMs = 5000` 的 tick 驱动，
        // 而要凑够 5000ms 就得把帧间隔拉到 40ms×125 帧，那样远超 1200ms 的断油窗口，
        // 样本会被反复确认塞满 CutValues —— 黑盒看不到「只有 1 条」这个事实。
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            long tick = 1000;
            FeedSawtooth(learner, ref tick, maxRpm: 8000f, gear: 4, highRpm: 7640, lowRpm: 7520, frames: 20);

            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 4);
            Harness.False("第 20 帧刚填满窗口、只置候选，不该算学到", learner.HasLearnedCut(probe));

            FeedSawtooth(learner, ref tick, maxRpm: 8000f, gear: 4, highRpm: 7640, lowRpm: 7520, frames: 1);
            Harness.True("第 21 帧应完成确认", learner.HasLearnedCut(probe));
            Harness.Equal("确认值 = 两次检测的平均", learner.GetCutInfo(probe).CutRpm, 7600, 0.5);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    private static void ShiftHintRatios()
    {
        // 预警 = cut×0.93、最佳 = cut×0.98，都除以 max
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            LearnSawtooth(learner, maxRpm: 8000f, gear: 4, highRpm: 7640, lowRpm: 7520, frames: 60);
            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 4);

            (double warn, double best) = learner.GetShiftHintRatios(probe);
            Harness.Equal("预警比例（7600×0.93÷8000）", warn, 7600.0 * 0.93 / 8000.0, 1e-6);
            Harness.Equal("最佳比例（7600×0.98÷8000）", best, 7600.0 * 0.98 / 8000.0, 1e-6);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    // ── 自动挡回落 ──────────────────────────────────────────────────────────

    private static void EmptyLearnerFallsBackToAuto()
    {
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 4);
            Harness.False("空学习器不该有断油", learner.HasLearnedCut(probe));
            Harness.Equal("红区应回落 AutoRedlineRatio", learner.GetRedlineRatio(probe), ShiftPointLearner.AutoRedlineRatio);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    private static void AutoUsesMedianShift()
    {
        // 两次升挡：4→5 时档内峰值 7000，5→6 时 7400。
        // 学不到断油 → 红区 = 升挡中位数 7200 ÷ 8000 = 0.90
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            long tick = 1000;
            FeedGearRamp(learner, ref tick, maxRpm: 8000f, gear: 4, fromRpm: 6000f, toRpm: 7000f, frames: 10);
            FeedFrame(learner, ref tick, maxRpm: 8000f, gear: 5, rpm: 6800f);
            FeedGearRamp(learner, ref tick, maxRpm: 8000f, gear: 5, fromRpm: 7000f, toRpm: 7400f, frames: 10);
            FeedFrame(learner, ref tick, maxRpm: 8000f, gear: 6, rpm: 7200f);

            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 6);
            Harness.False("不该有断油（没喂锯齿）", learner.HasLearnedCut(probe));
            Harness.Equal("升挡中位数", learner.GetShiftPointRpm(probe) ?? 0, 7200, 1.0);
            Harness.Equal("红区 = 中位数 ÷ max", learner.GetRedlineRatio(probe), 0.90, 1e-6);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    /// <summary>
    /// 量程抖动：游戏在换挡 / 减速过渡帧吐出偏小的 <c>EngineMaxRpm</c>（9999.995 → 8999.x），
    /// 红区**不得**跟着变大。
    /// <para>
    /// 这是 2026-12-02 用户实机报的「减速时红区突然变大」的根因回归用例。
    /// 旧实现有两个洞：
    /// ① <c>GetRedlineRatio</c> 直接用当前帧 <c>EngineMaxRpm</c> 当分母，比分母变小 → 比例变大；
    /// ② <c>BuildKey</c> 里的 <c>Math.Round(EngineMaxRpm)</c> 让键从 <c>|10000|</c> 变成
    ///    <c>|8999|</c>，查不到档案 → 回退 <see cref="ShiftPointLearner.AutoRedlineRatio"/> = 0.90。
    /// </para>
    /// <para>
    /// 断言口径：正常帧学到 8450 升挡中位（红区 8450/10000 = 0.845），
    /// 抖到 8999 后红区仍须是 0.845，**不能**跳到 0.90。
    /// </para>
    /// </summary>
    private static void RedlineStableUnderMaxRpmJitter()
    {
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            long tick = 1000;

            // 一辆 10000 量程的车，反复在 8450 附近升挡（模拟自动挡）。
            for (byte gear = 4; gear <= 7; gear++)
            {
                FeedGearRamp(learner, ref tick, maxRpm: 10000f, gear: gear, fromRpm: 7000f, toRpm: 8450f, frames: 8);
                FeedFrame(learner, ref tick, maxRpm: 10000f, gear: (byte)(gear + 1), rpm: 8200f);
            }

            ForzaDataPacket healthy = MakePacket(maxRpm: 10000f, gear: 8);
            double healthyRatio = learner.GetRedlineRatio(healthy);
            Harness.Equal("健康帧红区 = 8450/10000", healthyRatio, 0.845, 0.01);

            // 过渡帧：量程掉到 8999.x（用户实测的抖动值），其余不变。
            FeedFrame(learner, ref tick, maxRpm: 8999f, gear: 8, rpm: 8300f);
            ForzaDataPacket jitter = MakePacket(maxRpm: 8999f, gear: 8);
            double jitterRatio = learner.GetRedlineRatio(jitter);

            // 核心断言：抖一帧之后红区不能变大（变大就是用户看到的现象）。
            Harness.True(
                $"抖动帧红区({jitterRatio:F3}) 不应大于健康帧({healthyRatio:F3})",
                jitterRatio <= healthyRatio + 1e-6);

            // 也不能掉进「查不到档案 → 回退 0.90」那个坑。
            Harness.True(
                $"抖动帧不应回退到 AutoRedlineRatio({ShiftPointLearner.AutoRedlineRatio})",
                Math.Abs(jitterRatio - ShiftPointLearner.AutoRedlineRatio) > 1e-6);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    /// <summary>
    /// 换车（CarOrdinal 变）要重置「只升不降」的量程缓存，
    /// 否则大车换小车会把旧车的量程套到新车、红区算错。
    /// </summary>
    private static void MaxRpmResetsOnCarChange()
    {
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            long tick = 1000;

            // 先喂一台 10000 量程的车（carOrdinal=100），让它把缓存顶到 10000。
            ForzaDataPacket carA = MakePacket(maxRpm: 10000f, gear: 4, rpm: 9000f, carOrdinal: 100);
            learner.Update(in carA, tick);

            // 换到另一台 8000 量程的车（carOrdinal=200）。
            ForzaDataPacket newCar = MakePacket(maxRpm: 8000f, gear: 4, rpm: 6000f, carOrdinal: 200);
            learner.Update(in newCar, tick += 16);

            // 换车后 GetCutInfo 的 maxRpm 必须回到新车的 8000，而不是旧车的 10000。
            (double _, double maxRpm, bool _) = learner.GetCutInfo(newCar);
            Harness.Equal("换车后量程应取新车的 8000", maxRpm, 8000, 1.0);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    /// <summary>
    /// **换调校**（只改 PI，车和发动机没变）**不得**重置量程缓存。
    /// <para>
    /// 2026-12-02 用户实机报「中间换了一次调教，跑到 10 档突然减速时红区变大了」。
    /// 根因：<c>BuildCarIdentity</c> 里含 `CarPerformanceIndex`，改调校会让 PI 变化，
    /// 被当成「换车」→ `_stableMaxRpm = 0` → 立刻采信当帧 `EngineMaxRpm`。
    /// 而游戏在换挡/减速过渡帧会吐偏小量程，一帧就把量程钉小，
    /// `cut` 不变而 `max` 变小 → `cut/max` 变大 → 红区变大。
    /// </para>
    /// <para>
    /// 修法：量程重置改用 <c>BuildRpmIdentity</c>（只含 CarOrdinal + 缸数，不含 PI）。
    /// </para>
    /// <para>
    /// 断言口径：一台 8000 量程车学到断油后，把 PI 从 412 改到 500 并喂一帧
    /// 偏小的 7800 量程，红区必须**保持原值不变**（旧实现会从 80.3% 跳到 84.2%）。
    /// </para>
    /// </summary>
    private static void MaxRpmSurvivesTuneChange()
    {
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            // ⚠️ 本用例**只测缺陷 1（量程重置误判）**，必须把缺陷 3（PI 换档案）隔离掉，
            //    否则两者纠缠、断言会测到档案切换而不是量程重置。
            //    做法：PI **保持不变**，只让 `EngineMaxRpm` 出现过渡帧抖动 ——
            //    这正是真实的触发条件：换调校那帧 PI 变了，但量程本身没变，
            //    而游戏同时吐了一帧偏小的 `EngineMaxRpm`。
            //
            // 先用可验证的参数学到断油：锯齿峰 7640 → 断油 7600。
            // 7600/8000 = 0.95 > 0.88 → 窄系数 1.7 → 红区 = 8000−400×1.7 = 7320 → 0.9150。
            long tick = 1000;
            FeedSawtooth(learner, ref tick, maxRpm: 8000f, gear: 4, highRpm: 7640, lowRpm: 7520,
                frames: 60, carOrdinal: 1124, carPerformanceIndex: 500);
            long t2 = tick;

            ForzaDataPacket before = MakePacket(
                maxRpm: 8000f, gear: 4, rpm: 7000f, carOrdinal: 1124, carPerformanceIndex: 500);
            Harness.True("用例前提：必须已学到断油", learner.HasLearnedCut(before));

            double baseline = learner.GetRedlineRatio(before);
            Harness.Equal("基准红区 = (8000-(8000-7600)×1.7)/8000", baseline, 0.9150, 0.01);

            // **核心回归**：PI 变化的那一帧，`EngineMaxRpm` 同时是偏小值 7800。
            //
            // 这是真实故障的**同一帧**：换调校瞬间，游戏既刷新了 PI，又处于
            // 过渡帧（量程读数偏小）。旧实现两件事撞在一起 ——
            // identity 因 PI 变化而变 → `_stableMaxRpm = 0` → 同一帧立刻
            // 把偏小的 7800 当成真值吃进去 → 量程被永久钉小。
            //
            // ⚠️ 变异验证踩过的坑：如果「identity 变化帧」和「偏小量程帧」分成两帧喂，
            //    缓存会在中间那帧用正常 8000 重建，bug 就复现不出来，用例会假通过。
            //    **必须让两件事落在同一帧。**
            ForzaDataPacket tuneJitter = MakePacket(
                maxRpm: 7800f, gear: 4, rpm: 7000f, carOrdinal: 1124, carPerformanceIndex: 412);
            learner.Update(in tuneJitter, t2);

            // 过渡帧喂完后，量程缓存必须仍是 8000（PI 在 412 与 500 之间来回不算换车）。
            // ⚠️ 这里**必须直接查 GetRedlineRatio 用到的 max**，不能先调一个带 8000 的
            //    GetCutInfo —— `StableMaxRpm` 是「只升不降」的**写操作**，
            //    传一个 8000 的 packet 进去会把 7800 悄悄修回 8000，从而掩盖 bug。
            //    这是变异验证时踩到的第三个坑。
            ForzaDataPacket postProbe = MakePacket(
                maxRpm: 7800f, gear: 4, rpm: 7000f, carOrdinal: 1124, carPerformanceIndex: 500);
            {
                (double _, double mPost, bool _) = learner.GetCutInfo(postProbe);
                Harness.Equal("过渡帧后量程仍应是 8000（不得被 7800 钉小）", mPost, 8000, 1.0);
            }

            // 断言用的是**新档案**（PI=500）—— 它的断油数据是 60 帧锯齿学出来的，
            // 若量程被 7800 污染，红区 = (7800-(7800-7600)×1.7)/7800 ≈ 0.9564，
            // 正确值仍是 0.9150。
            ForzaDataPacket afterProbe = MakePacket(
                maxRpm: 7800f, gear: 4, rpm: 7000f, carOrdinal: 1124, carPerformanceIndex: 500);
            double afterJitter = learner.GetRedlineRatio(afterProbe);
            Harness.Equal("PI 变化帧的偏小量程不得把量程钉小", afterJitter, baseline, 0.005);

            // 换车必须仍能重置（别把这层功能改坏）。
            ForzaDataPacket otherCar = MakePacket(
                maxRpm: 10000f, gear: 4, rpm: 9000f, carOrdinal: 9999, carPerformanceIndex: 500);
            learner.Update(in otherCar, t2 += 16);
            (double _, double otherMax, bool _) = learner.GetCutInfo(otherCar);
            Harness.Equal("真换车后量程仍应重置到新车的 10000", otherMax, 10000, 1.0);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    private static void MedianShiftEvenCount()
    {        // 2 条样本时 Median 必须取中间两个的平均（7200）。
        // 旧实现写的是 values[values.Length / 2]，偶数条会取到 7400 —— 这里就是那道闸。
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            long tick = 1000;
            FeedGearRamp(learner, ref tick, maxRpm: 8000f, gear: 4, fromRpm: 6000f, toRpm: 7000f, frames: 10);
            FeedFrame(learner, ref tick, maxRpm: 8000f, gear: 5, rpm: 6800f);
            FeedGearRamp(learner, ref tick, maxRpm: 8000f, gear: 5, fromRpm: 7000f, toRpm: 7400f, frames: 10);
            FeedFrame(learner, ref tick, maxRpm: 8000f, gear: 6, rpm: 7200f);

            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 6);
            double? median = learner.GetShiftPointRpm(probe);

            Harness.True("应该有 2 条升挡样本", median.HasValue);
            Harness.Equal("偶数条中位数应为 (7000+7400)/2", median ?? 0, 7200, 1e-6);
            Harness.False("不能是 7400（旧的 values[len/2] 取法）", Math.Abs((median ?? 0) - 7400) < 1);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    // ── 存量脏值 ────────────────────────────────────────────────────────────

    private static void SaturatedCutRejectedOnRead()
    {
        // car 1124 的真实脏值：断油 7960 = 99.5% × 8000。套公式会得到 98% 的报废红区。
        // 读时视为「没学到」，回落自动挡路径。
        ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            WriteDirtyProfile(dir, cutValues: [7960], cutRpm: 7960, maxWotRpm: 0, maxGearSeen: 0);
            ShiftPointLearner reloaded = new(dir);
            learner.Dispose();
            learner = reloaded;

            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 4);

            // 绘制路径用的就是这两个：GetCutInfo / GetRedlineRatio（见 HudScene、ShiftTreePanel）。
            Harness.False("GetCutInfo.Learned 应为假", learner.GetCutInfo(probe).Learned);
            Harness.Equal("红区回落 0.90", learner.GetRedlineRatio(probe), ShiftPointLearner.AutoRedlineRatio);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    /// <summary>
    /// `HasLearnedCut` 与 `GetCutInfo` 对同一个问题的回答必须一致。
    /// <para>
    /// **这条用例抓到过一个真缺陷（2026-12-01 已修）**：旧 `HasLearnedCut` 只看 `CutRpm > 0`，
    /// 没套 `CutSaturationRatio` 饱和过滤，于是对 car 1124 那种 7960（= 99.5% max）的存量脏值，
    /// 它说「学到了」而 `GetCutInfo` 说「没学到」—— 同一个问题两个公开 API 给出相反答案。
    /// 当时没有生产调用方，所以没造成可见故障，但它是登记过的公开 API。
    /// </para>
    /// <para>
    /// 修法：`HasLearnedCut` 直接返回 `GetCutRpmInfo(packet).Learned`，两个入口共用同一套过滤。
    /// **不要改回直接读 `profile.CutRpm`** —— 那正是缺陷本身。
    /// </para>
    /// </summary>
    private static void HasLearnedCutMatchesCutInfo()
    {
        ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            WriteDirtyProfile(dir, cutValues: [7960], cutRpm: 7960, maxWotRpm: 0, maxGearSeen: 0);
            ShiftPointLearner reloaded = new(dir);
            learner.Dispose();
            learner = reloaded;

            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 4);

            bool hasLearned = learner.HasLearnedCut(probe);
            bool cutInfoLearned = learner.GetCutInfo(probe).Learned;

            Harness.False("饱和脏值：HasLearnedCut 应说「没学到」", hasLearned);
            Harness.False("饱和脏值：GetCutInfo 应说「没学到」", cutInfoLearned);
            Harness.True("两个 API 的结论必须一致", hasLearned == cutInfoLearned);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    /// <summary>
    /// 学到干净断油时，两个 API 也必须一致地说「学到了」——
    /// 防止修缺陷时把 `HasLearnedCut` 改成一味返回 false。
    /// </summary>
    private static void HasLearnedCutPositiveCase()
    {
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            LearnSawtooth(learner, maxRpm: 8000f, gear: 4, highRpm: 7640, lowRpm: 7520, frames: 60);
            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 4);

            Harness.True("学到干净断油后 HasLearnedCut 应为真", learner.HasLearnedCut(probe));
            Harness.True("GetCutInfo 也应为真", learner.GetCutInfo(probe).Learned);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    private static void SaturatedMaxWotRejected()
    {
        // MaxWotRpm 被强行降档拖到 7999.995（= EngineMaxRpm）。
        // 它不是有效上界，也不该被当成「全油门跑到过的地方」。
        ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            WriteDirtyProfile(dir, cutValues: [], cutRpm: null, maxWotRpm: 7999.995, maxGearSeen: 0);
            ShiftPointLearner reloaded = new(dir);
            learner.Dispose();
            learner = reloaded;

            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 4);
            Harness.Equal("MaxWotRpm 原值仍可读", learner.GetMaxWotRpm(probe), 7999.995, 1e-3);
            Harness.Equal("但红区不能用它，回落 0.90", learner.GetRedlineRatio(probe), ShiftPointLearner.AutoRedlineRatio);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    private static void MaxWotDeathLock()
    {
        // 两道 0.99 门槛在此处数值相等：
        //   采样侧 `rpm >= max×0.99`（7920）丢窗口且不更新 MaxWotRpm；
        //   候选门槛 `windowMax >= MaxWotRpm×0.99`（7919.995）。
        // MaxWotRpm 卡在 7999.995 时，任何真实锯齿（7640）都过不了第二道闸 —— 样本 100% 被拒，
        // 且 MaxWotRpm 只增不减，永久落盘。唯一的出口是清档，代码里没有别的路。
        ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            WriteDirtyProfile(dir, cutValues: [], cutRpm: null, maxWotRpm: 7999.995, maxGearSeen: 0);
            ShiftPointLearner reloaded = new(dir);
            learner.Dispose();
            learner = reloaded;

            LearnSawtooth(learner, maxRpm: 8000f, gear: 4, highRpm: 7640, lowRpm: 7520, frames: 200);

            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 4);
            Harness.False("死锁下 200 帧完美锯齿也学不到断油", learner.HasLearnedCut(probe));
            Harness.Equal("MaxWotRpm 只增不减，仍是脏值", learner.GetMaxWotRpm(probe), 7999.995, 1e-3);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    private static void ClearAllThenRelearn()
    {
        // 清档是死锁的唯一出口，清完必须能重新学到。
        ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            WriteDirtyProfile(dir, cutValues: [], cutRpm: null, maxWotRpm: 7999.995, maxGearSeen: 0);
            ShiftPointLearner reloaded = new(dir);
            learner.Dispose();
            learner = reloaded;

            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 4);
            Harness.False("清档前学不到", learner.HasLearnedCut(probe));

            learner.ClearAll();
            Harness.Equal("清档后 MaxWotRpm 归零", learner.GetMaxWotRpm(probe), 0);

            LearnSawtooth(learner, maxRpm: 8000f, gear: 4, highRpm: 7640, lowRpm: 7520, frames: 60);
            Harness.True("清档后应该能学到", learner.HasLearnedCut(probe));
            Harness.Equal("学到的是干净值", learner.GetCutInfo(probe).CutRpm, 7600, 0.5);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    // ── 档位边界 ────────────────────────────────────────────────────────────

    private static void MaxGearIgnoresEleven()
    {
        // 11 是「换挡中」，不是档位。曾漏掉这层判断，12 辆车全记成 MaxGearSeen = 11。
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            long tick = 1000;
            FeedFrame(learner, ref tick, maxRpm: 8000f, gear: 7, rpm: 6000f);
            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 7);
            Harness.Equal("先记到 7", learner.GetMaxGearSeen(probe), 7);

            for (int i = 0; i < 10; i++)
            {
                FeedFrame(learner, ref tick, maxRpm: 8000f, gear: 11, rpm: 6000f);
            }

            Harness.Equal("11 不该把最高档顶上去", learner.GetMaxGearSeen(probe), 7);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    private static void MaxGearIgnoresNeutral()
    {
        // 0 → GearNumber -1（倒挡/空挡），同样不是前进档。
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            long tick = 1000;
            for (int i = 0; i < 5; i++)
            {
                FeedFrame(learner, ref tick, maxRpm: 8000f, gear: 0, rpm: 3000f);
            }

            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 0);
            Harness.Equal("空挡/倒挡不该记入最高档", learner.GetMaxGearSeen(probe), 0);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    private static void MaxGearLoadSanitizes()
    {
        // 存量数据里已经写坏的 11，Load 时顺手归零 —— 否则老车永久停在 11，换挡提示永远走不到正常分支。
        ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            WriteDirtyProfile(dir, cutValues: [], cutRpm: null, maxWotRpm: 0, maxGearSeen: 11);
            ShiftPointLearner reloaded = new(dir);
            learner.Dispose();
            learner = reloaded;

            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 4);
            Harness.Equal("Load 时越界值应归零", learner.GetMaxGearSeen(probe), 0);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    // ── 档案键 ──────────────────────────────────────────────────────────────

    private static void BuildKeyIgnoresIdleRpm()
    {
        // 怠速是会漂移的实时读数（冷车/进菜单读到 1011，开起来回落到 800）。
        // 拿它当键会让同一辆车分裂成两个档案，表现为「红区忽大忽小、玩久了变小」。
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            long tick = 1000;
            FeedFrame(learner, ref tick, maxRpm: 8000f, gear: 7, rpm: 6000f, idleRpm: 1011f);

            ForzaDataPacket cold = MakePacket(maxRpm: 8000f, gear: 7, idleRpm: 1011f);
            Harness.Equal("冷车怠速下记到 7", learner.GetMaxGearSeen(cold), 7);

            // 同一个车，怠速回落到 800 —— 档案键不该变
            FeedFrame(learner, ref tick, maxRpm: 8000f, gear: 3, rpm: 4000f, idleRpm: 800f);

            ForzaDataPacket warm = MakePacket(maxRpm: 8000f, gear: 3, idleRpm: 800f);
            Harness.Equal("怠速漂移不该分裂档案（最高档仍应是 7）", learner.GetMaxGearSeen(warm), 7);

            // 换一辆车（CarOrdinal 变）就该是新档案
            ForzaDataPacket other = MakePacket(maxRpm: 8000f, gear: 3, idleRpm: 800f, carOrdinal: 999);
            Harness.Equal("换车应该是新档案", learner.GetMaxGearSeen(other), 0);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    private static void CutInfoFallbackMaxRpm()
    {
        // 菜单/车库/暂停时游戏不发 EngineMaxRpm（为 0），GetCutInfo 的 max 要兜底 8000。
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            ForzaDataPacket menu = MakePacket(maxRpm: 0f, gear: 0);
            (double cutRpm, double maxRpm, bool learned) = learner.GetCutInfo(menu);

            Harness.Equal("maxRpm 兜底 8000", maxRpm, 8000);
            Harness.Equal("断油兜底 = 8000 × 0.80", cutRpm, 8000 * ShiftPointLearner.FallbackRedlineRatio, 1e-6);
            Harness.False("菜单态不该有学习结果", learned);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    // ── 辅助 ────────────────────────────────────────────────────────────────

    private static ShiftPointLearner NewLearner(out string directory)
    {
        directory = Path.Combine(Root, Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);
        return new ShiftPointLearner(directory);
    }

    private static void Cleanup(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // 临时目录删不掉不影响判定，系统会自己清。
        }
    }

    private static void FeedFrame(
        ShiftPointLearner learner,
        ref long tick,
        float maxRpm,
        byte gear,
        float rpm,
        float idleRpm = 800f,
        float speedKmh = 180f,
        int carOrdinal = 100,
        int carPerformanceIndex = 900)
    {
        ForzaDataPacket packet = MakePacket(
            maxRpm, gear, rpm, idleRpm, speedKmh, carOrdinal, carPerformanceIndex: carPerformanceIndex);
        learner.Update(in packet, tick);
        tick += 30;
    }

    /// <summary>按给定区间线性拉转，每帧都过「档内峰值」闸（WOT + 不打滑）。</summary>
    private static void FeedGearRamp(
        ShiftPointLearner learner,
        ref long tick,
        float maxRpm,
        byte gear,
        float fromRpm,
        float toRpm,
        int frames)
    {
        for (int i = 0; i < frames; i++)
        {
            float rpm = fromRpm + ((toRpm - fromRpm) * i / Math.Max(1, frames - 1));
            FeedFrame(learner, ref tick, maxRpm, gear, rpm);
        }
    }

    /// <summary>
    /// 喂一段断油锯齿：转速在 highRpm / lowRpm 之间来回跳，车速恒定。
    /// <para>
    /// 要同时满足 <see cref="ShiftPointLearner"/> 那边的全部闸门才学得到：
    /// 窗口 ≥20 帧、起伏 ≥2 次、回落 ≥3 次、锯齿幅度 ≥100、车速不涨、
    /// 前后半段峰值差 ≤40、且窗口峰值不低于已见 MaxWotRpm×0.99。
    /// </para>
    /// </summary>
    private static void LearnSawtooth(
        ShiftPointLearner learner,
        float maxRpm,
        byte gear,
        int highRpm,
        int lowRpm,
        int frames)
    {
        long tick = 1000;
        FeedSawtooth(learner, ref tick, maxRpm, gear, highRpm, lowRpm, frames);
    }

    /// <summary>可接着已有 tick 继续喂锯齿（续帧用例需要，不能重置 tick）。</summary>
    private static void FeedSawtooth(
        ShiftPointLearner learner,
        ref long tick,
        float maxRpm,
        byte gear,
        int highRpm,
        int lowRpm,
        int frames,
        int carOrdinal = 100,
        int carPerformanceIndex = 900)
    {
        for (int i = 0; i < frames; i++)
        {
            int rpm = i % 2 == 0 ? highRpm : lowRpm;
            FeedFrame(learner, ref tick, maxRpm, gear, rpm,
                carOrdinal: carOrdinal, carPerformanceIndex: carPerformanceIndex);
        }
    }

    private static ForzaDataPacket MakePacket(
        float maxRpm,
        byte gear,
        float rpm = 0f,
        float idleRpm = 800f,
        float speedKmh = 180f,
        int carOrdinal = 100,
        byte accel = 255,
        float slip = 0f,
        sbyte steer = 0,
        int carPerformanceIndex = 900)
    {
        return new ForzaDataPacket
        {
            IsRaceOn = 1,
            EngineMaxRpm = maxRpm,
            EngineIdleRpm = idleRpm,
            CurrentEngineRpm = rpm,
            CarOrdinal = carOrdinal,
            CarClass = 3,
            CarPerformanceIndex = carPerformanceIndex,
            DrivetrainType = 1,
            NumCylinders = 6,

            Accel = accel,
            Brake = 0,
            Clutch = 0,
            HandBrake = 0,
            Steer = steer,
            Gear = gear,
            Speed = speedKmh / ForzaDataPacket.MetersPerSecondToKmh,

            // 四轮同值：AverageSlip 取四轮绝对值的平均，所以传一个数就等于整体滑移量。
            TireCombinedSlipFrontLeft = slip,
            TireCombinedSlipFrontRight = slip,
            TireCombinedSlipRearLeft = slip,
            TireCombinedSlipRearRight = slip,
        };
    }

    /// <summary>
    /// 喂一段「带工况」的断油锯齿。相比 <see cref="FeedSawtooth"/> 多了能改闸门输入的旋钮：
    /// 油门字节、滑移、转向、以及**每帧车速增量**。
    /// <para>
    /// 车速增量是保护 `CutSpeedRiseToleranceLowGear` / `CutSpeedRiseTolerance` 的唯一手段：
    /// 默认写法（车速恒定）下，把这两条容差改成任何值都不会改变结果 —— 实测 11 个闸门变异全部存活，
    /// 就是因为原来的用例喂的车速一动不动。
    /// </para>
    /// </summary>
    private static void FeedSawtoothEx(
        ShiftPointLearner learner,
        ref long tick,
        float maxRpm,
        byte gear,
        int highRpm,
        int lowRpm,
        int frames,
        byte accel = 255,
        float slip = 0f,
        sbyte steer = 0,
        float speedStartKmh = 180f,
        float speedRisePerFrameKmh = 0f)
    {
        for (int i = 0; i < frames; i++)
        {
            int rpm = i % 2 == 0 ? highRpm : lowRpm;
            float speed = speedStartKmh + (speedRisePerFrameKmh * i);
            ForzaDataPacket packet = MakePacket(
                maxRpm, gear, rpm, idleRpm: 800f, speedKmh: speed,
                carOrdinal: 100, accel: accel, slip: slip, steer: steer);
            learner.Update(in packet, tick);
            tick += 30;
        }
    }

    // ── 闸门边界（2026-12-01 补：这些常量改坏时原用例全部静默存活）────────────────

    /// <summary>
    /// **低档放宽车速容差**（`CutSpeedRiseToleranceLowGear = 5.0`）。
    /// <para>
    /// AGENTS §8：断油只切推力、不断惯性，1 档一个断油周期车速仍会涨约 **2.6 km/h**。
    /// 容差曾是 1.5，结果低档低动力车**永远学不到断油**。改成 ≤3 档 5 km/h 才修好。
    /// </para>
    /// <para>
    /// ⚠️ **速率必须落在 1.5～5.0 之间，落到 1.5 以下就测不出东西**（第一版踩过）：
    /// 判定在半窗口（10 帧）上比较，所以实际爬升 = `10 × 每帧增量`。
    /// 第一版用 0.13 → 只爬 1.3 km/h，**连严格容差都过得去**，于是
    /// `CutLowGearThreshold` 改成 0（全部走严格分支）时这条用例照样绿 —— 空断言。
    /// 现用 0.3 → 半窗口爬 3.0 km/h：严格分支 1.5 会拒、放宽分支 5.0 会过，这才夹得住。
    /// </para>
    /// </summary>
    private static void LowGearSpeedRiseStillLearns()
    {
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            long tick = 1000;
            FeedSawtoothEx(learner, ref tick, maxRpm: 6000f, gear: 1,
                highRpm: 5740, lowRpm: 5620, frames: 60, speedRisePerFrameKmh: 0.3f);

            ForzaDataPacket probe = MakePacket(maxRpm: 6000f, gear: 1);
            Harness.True("1 档 + 3.0 km/h 半窗口爬升应该学得到断油（容差 5 km/h）", learner.HasLearnedCut(probe));
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    /// <summary>
    /// **高档严格车速容差**（`CutSpeedRiseTolerance = 1.5`）。
    /// <para>
    /// 高档 WOT 涨速本来就小，所以收紧到 1.5 —— 否则「高转巡航」会被当成断油。
    /// 每帧 +0.2（20 帧 ≈ +4.0 km/h）超过 1.5，必须**学不到**。
    /// </para>
    /// <para>
    /// 这条和上一条成对：一个测「放宽够不够」，一个测「收紧有没有失效」。
    /// 谁把 `CutLowGearThreshold` 调大、或让高档也走放宽分支，这条会红。
    /// </para>
    /// </summary>
    private static void HighGearSpeedRiseRejected()
    {
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            long tick = 1000;
            // 半窗口（10 帧）爬 10 × 0.2 = 2.0 km/h，超过 1.5
            FeedSawtoothEx(learner, ref tick, maxRpm: 8000f, gear: 6,
                highRpm: 7640, lowRpm: 7520, frames: 60, speedRisePerFrameKmh: 0.2f);

            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 6);
            Harness.False("6 档 + 2.0 km/h 爬升不该算断油（高转巡航会混进来）", learner.HasLearnedCut(probe));
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    /// <summary>
    /// **低转发动机的锯齿幅度下限**（`CutSawAmplitudeRpmMinimal = 45`）。
    /// <para>
    /// AGENTS §8：小马力自然吸气车复油后转速回升很软，锯齿常常只有 45~60 转。
    /// 原来用 100，会把一整类低转车永久排除在外。
    /// </para>
    /// <para>
    /// 用例：`maxRpm = 7000`（&lt; 7500 → 走 45 转分支）、锯齿 80 转。
    /// 80 既大于 45 又小于 100 —— 谁把 `LowRpmEngineMax` 或 `CutSawAmplitudeRpmMinimal` 改坏，这条红。
    /// </para>
    /// </summary>
    private static void LowRpmEngineSmallAmplitudeLearns()
    {
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            long tick = 1000;
            FeedSawtoothEx(learner, ref tick, maxRpm: 7000f, gear: 4,
                highRpm: 6600, lowRpm: 6520, frames: 60);

            ForzaDataPacket probe = MakePacket(maxRpm: 7000f, gear: 4);
            Harness.True("7000 转车 80 转锯齿应该学得到（小幅度分支 45）", learner.HasLearnedCut(probe));
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    /// <summary>
    /// **油门门槛与手柄死区**（`WotThreshold = 0.85`）。
    /// <para>
    /// 手柄扳机有死区，踩到底读到的往往不足 1.0，所以门槛是 0.85 而不是 0.99。
    /// 用例从两侧夹：Accel=210（0.824）必须**学不到**，Accel=225（0.882）必须学到。
    /// 0.85 夹在两者之间 —— 调到 0.99 会让 0.882 那条失败，调到 0.80 会让 0.824 那条失败。
    /// </para>
    /// </summary>
    private static void WotThresholdBoundary()
    {
        using ShiftPointLearner below = NewLearner(out string dir1);
        try
        {
            long tick = 1000;
            FeedSawtoothEx(below, ref tick, maxRpm: 8000f, gear: 4,
                highRpm: 7640, lowRpm: 7520, frames: 60, accel: 210);

            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 4);
            Harness.False("油门 0.824 低于门槛 0.85，不该学到", below.HasLearnedCut(probe));
        }
        finally
        {
            below?.Dispose();
            Cleanup(dir1);
        }

        using ShiftPointLearner above = NewLearner(out string dir2);
        try
        {
            long tick = 1000;
            FeedSawtoothEx(above, ref tick, maxRpm: 8000f, gear: 4,
                highRpm: 7640, lowRpm: 7520, frames: 60, accel: 225);

            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 4);
            Harness.True("油门 0.882 高于门槛 0.85，应该学到", above.HasLearnedCut(probe));
        }
        finally
        {
            above?.Dispose();
            Cleanup(dir2);
        }
    }

    /// <summary>
    /// **升挡样本的滑移闸**（`ShiftSamplingSlip = 1.5`）。
    /// <para>
    /// 用户拍板「打滑还加速那是争分夺秒的比赛，我们不记录」—— 打滑糊出来的高转不是真实转速。
    /// </para>
    /// <para>
    /// ⚠️ **不能只喂脏样本、断言 `GetShiftPointRpm` 为 null**（第一版就这么写，是假通过）：
    /// <see cref="ShiftPointLearner.GetShiftPointRpm"/> 要求至少 **2 条**样本才返回非 null
    /// （`MinShiftSamplesForRedline = 2`），只喂 1 次升挡时无论闸门是否生效都是 null，断言必然成立。
    /// 实测把 `ShiftSamplingSlip` 改成 0.01 这条照样绿 —— 那就是空断言。
    /// </para>
    /// <para>
    /// 正确做法：**先建立干净基线（7000），再喂高转脏样本（7800）**，然后看基线有没有被污染。
    /// 闸门生效 → 中位仍是 7000；闸门失效 → 脏样本进来，中位被拉向 7800。
    /// </para>
    /// </summary>
    private static void SlipGateSkipsShiftSample()
    {
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            long tick = 1000;

            // 基线：3 次干净升挡，峰值 7000
            FeedShiftCycles(learner, ref tick, maxRpm: 8000f, startGear: 2, count: 3, peakRpm: 7000);

            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 5);
            Harness.Equal("基线中位数应为 7000", learner.GetShiftPointRpm(probe) ?? 0, 7000, 1.0);

            // 脏样本：3 次打滑升挡，峰值 7800。闸门生效时它们必须一条都进不来。
            FeedShiftCycles(learner, ref tick, maxRpm: 8000f, startGear: 6, count: 3, peakRpm: 7800, slip: 2.0f);

            Harness.Equal(
                "滑移 2.0 的样本不该污染中位数（仍应是 7000）",
                learner.GetShiftPointRpm(probe) ?? 0, 7000, 1.0);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    /// <summary>
    /// **断油采样的滑移闸必须覆盖全档位**（2026-12-01 新增，对应 car 4232 实机事故）。
    /// <para>
    /// 事故现场（`run-20261201-040842.log`）：自动挡车在 **3 档滑移 8.61 / 4 档 7.74** 的
    /// 降档加速工况下，被学进假断油 8830（真升挡点是 8430）。旧实现只挡 `GearNumber == 1`，
    /// 这道闸对 3 档打滑完全无效。
    /// </para>
    /// <para>
    /// 后果不是「红区偏一点」而是**永久锁死**：`MaxWotRpm` 被顶到 8871（98.6%），
    /// 候选门槛 `windowMax >= MaxWotRpm × 0.99 = 8782`，而自动挡正常 8430 就升挡、够不到 8782，
    /// 于是新样本 100% 被拒，红区冻在 96.5% 到不了 91.1%。
    /// </para>
    /// <para>
    /// **成对写**：下面先验「3 档 + 滑移 8.6 被拒」，再验「3 档 + 滑移 0.4 该学到的确实学到」。
    /// 只写前一条会是空断言 —— 若闸门被改成 `AverageSlip > 999`（全放行），
    /// 后一条仍绿、前一条才红；反过来把闸门改成 `> 0.01`（全拒绝），后一条会红。
    /// 两条一起才锁得住「1.5 这个位置」。
    /// </para>
    /// </summary>
    private static void CutSlipGateCoversAllGears()
    {
        // ① 脏：3 档打滑 8.6，必须学不到（真断油不会在打滑时发生）
        using ShiftPointLearner dirty = NewLearner(out string dir1);
        try
        {
            long tick = 1000;
            FeedSawtoothEx(dirty, ref tick, maxRpm: 9000f, gear: 3,
                highRpm: 8870, lowRpm: 8750, frames: 60, slip: 8.6f);

            ForzaDataPacket probe = MakePacket(maxRpm: 9000f, gear: 3);
            Harness.False(
                "3 档滑移 8.6 的锯齿不该被当成断油（旧实现只挡 1 档，导致红区永久锁死）",
                dirty.HasLearnedCut(probe));
        }
        finally
        {
            dirty?.Dispose();
            Cleanup(dir1);
        }

        // ② 干净对照：同样的 3 档锯齿，滑移 0.4 必须学到。
        //    没有这一条，闸门被改成「全拒绝」时上一条照样绿 —— 那就是空断言。
        using ShiftPointLearner clean = NewLearner(out string dir2);
        try
        {
            long tick = 1000;
            FeedSawtoothEx(clean, ref tick, maxRpm: 9000f, gear: 3,
                highRpm: 8870, lowRpm: 8750, frames: 60, slip: 0.4f);

            ForzaDataPacket probe = MakePacket(maxRpm: 9000f, gear: 3);
            Harness.True(
                "3 档滑移仅 0.4 时同样的锯齿应该学得到断油",
                clean.HasLearnedCut(probe));
        }
        finally
        {
            clean?.Dispose();
            Cleanup(dir2);
        }
    }

    /// <summary>
    /// **1 档的滑移闸必须比全档位阈值更严**（2026-12-01 补，这是我自己踩出来的回归）。
    /// <para>
    /// 事故经过：把断油滑移闸从「只挡 1 档、阈值 1.2」推广到「全档位、阈值 1.5」时，
    /// 我直接替换成了 `slip > ShiftSamplingSlip`，**等于把 1 档从 1.2 放宽到 1.5**。
    /// 结果档位 1 反而比以前更容易采信脏样本，实测 `MaxWotRpm` 又爬到 8852（98.4%）。
    /// 正确写法是两条并列取并集：全档位 1.5 **且** 1 档额外 1.2。
    /// </para>
    /// <para>
    /// 用例取 **1.35**，正好夹在 1.2 与 1.5 之间：
    /// 只要 1 档那条单独收紧的闸失效（被放宽成 1.5），1.35 就会被放行、这条立刻红。
    /// 同时下面再验 1.1（&lt; 1.2）必须能学到，防止把闸门改成「1 档全拒绝」也照样绿。
    /// </para>
    /// </summary>
    private static void CutSlipGateOneStricterThanGlobal()
    {
        // ① 1 档滑移 1.35：严格阈值 1.2 会拒，宽阈值 1.5 会放 —— 必须是「拒」
        using ShiftPointLearner strict = NewLearner(out string dir1);
        try
        {
            long tick = 1000;
            FeedSawtoothEx(strict, ref tick, maxRpm: 9000f, gear: 1,
                highRpm: 8870, lowRpm: 8750, frames: 60, slip: 1.35f);

            ForzaDataPacket probe = MakePacket(maxRpm: 9000f, gear: 1);
            Harness.False(
                "1 档滑移 1.35 应被严格阈值 1.2 拒绝（放宽到 1.5 就会漏进来）",
                strict.HasLearnedCut(probe));
        }
        finally
        {
            strict?.Dispose();
            Cleanup(dir1);
        }

        // ② 1 档滑移 1.1：在 1.2 以内，必须能学到 —— 否则闸门被改成全拒也是绿的
        using ShiftPointLearner ok = NewLearner(out string dir2);
        try
        {
            long tick = 1000;
            FeedSawtoothEx(ok, ref tick, maxRpm: 9000f, gear: 1,
                highRpm: 8870, lowRpm: 8750, frames: 60, slip: 1.1f);

            ForzaDataPacket probe = MakePacket(maxRpm: 9000f, gear: 1);
            Harness.True("1 档滑移 1.1 在严格阈值内，应该学得到", ok.HasLearnedCut(probe));
        }
        finally
        {
            ok?.Dispose();
            Cleanup(dir2);
        }
    }

    /// <summary>
    /// **升挡样本的转向闸**（`ShiftSamplingSteer = 0.35`）。
    /// <para>
    /// 弯中压档后补升的那一帧转向已回正，样本会污染换挡点。
    /// 结构与滑移那条相同：先建基线，再喂「转向 0.5」的脏样本，验证基线没被拉走。
    /// </para>
    /// </summary>
    private static void SteerGateSkipsShiftSample()
    {
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            long tick = 1000;

            FeedShiftCycles(learner, ref tick, maxRpm: 8000f, startGear: 2, count: 3, peakRpm: 7000);

            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 5);
            Harness.Equal("基线中位数应为 7000", learner.GetShiftPointRpm(probe) ?? 0, 7000, 1.0);

            // Steer 是 sbyte：0.5 × 127 ≈ 64
            FeedShiftCycles(learner, ref tick, maxRpm: 8000f, startGear: 6, count: 3, peakRpm: 7800, steer: 64);

            Harness.Equal(
                "转向 0.5 的样本不该污染中位数（仍应是 7000）",
                learner.GetShiftPointRpm(probe) ?? 0, 7000, 1.0);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    /// <summary>
    /// **升挡样本的油门闸**（`ShiftSamplingThrottle = 0.80`）。
    /// <para>
    /// 与滑移/转向同一结构。0.78（Accel=199）低于门槛 → 脏样本进不来。
    /// 注意这条闸门与 `WotThreshold`(0.85) 是**两个不同的门槛**：
    /// 0.85 管「断油窗口要不要收」，0.80 管「升挡样本要不要收」，别搞混。
    /// </para>
    /// </summary>
    private static void ThrottleGateSkipsShiftSample()
    {
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            long tick = 1000;

            FeedShiftCycles(learner, ref tick, maxRpm: 8000f, startGear: 2, count: 3, peakRpm: 7000);

            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 5);
            Harness.Equal("基线中位数应为 7000", learner.GetShiftPointRpm(probe) ?? 0, 7000, 1.0);

            // Accel 199 / 255 = 0.78 < 0.80
            FeedShiftCycles(learner, ref tick, maxRpm: 8000f, startGear: 6, count: 3, peakRpm: 7800, accel: 199);

            Harness.Equal(
                "油门 0.78 的样本不该污染中位数（仍应是 7000）",
                learner.GetShiftPointRpm(probe) ?? 0, 7000, 1.0);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    /// <summary>
    /// **低档放宽也有上限**（`CutSpeedRiseToleranceLowGear = 5.0` 的松侧）。
    /// <para>
    /// <see cref="LowGearSpeedRiseStillLearns"/> 只证明「≤5 能过」，抓不住把它放宽到 50 的变异。
    /// 这是最后一条缺口（实测 21 个变异里唯一存活的）。这条补上：1 档半窗口爬 8 km/h
    /// **必须被拒** —— 否则真·加速工况会被当成断油。
    /// </para>
    /// <para>
    /// 速率 0.8/帧 → 半窗口（10 帧）爬 8.0 km/h，超过 5.0 但低于 50。
    /// </para>
    /// </summary>
    private static void LowGearTooFastSpeedRiseRejected()
    {
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            long tick = 1000;
            FeedSawtoothEx(learner, ref tick, maxRpm: 6000f, gear: 1,
                highRpm: 5740, lowRpm: 5620, frames: 60, speedRisePerFrameKmh: 0.8f);

            ForzaDataPacket probe = MakePacket(maxRpm: 6000f, gear: 1);
            Harness.False("1 档半窗口爬 8 km/h 超过放宽上限 5，不该算断油", learner.HasLearnedCut(probe));
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    /// <summary>
    /// **三道升挡闸门的「临界内仍通过」侧**，与三条污染用例成对。
    /// <para>
    /// 只有「脏样本进不来」的用例时，把闸门改**严**（如 `ShiftSamplingSlip` 1.5→0.01）
    /// 会让所有样本都进不来，中位数仍是基线 7000 —— 用例照样绿。
    /// 必须有「干净样本必须进得来」的反向用例，才夹得住。
    /// </para>
    /// <para>
    /// 这里滑移 1.0（&lt;1.5）、转向 0.2（&lt;0.35）、油门 0.90（&gt;0.80）都在临界内，
    /// 升挡样本必须被采到，中位数被拉到 7800 而不是留在 7000。
    /// </para>
    /// </summary>
    private static void ShiftGatesAcceptCleanSamples()
    {
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            long tick = 1000;

            FeedShiftCycles(learner, ref tick, maxRpm: 8000f, startGear: 2, count: 3, peakRpm: 7000);

            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 5);
            Harness.Equal("基线中位数应为 7000", learner.GetShiftPointRpm(probe) ?? 0, 7000, 1.0);

            // 干净样本：滑移 1.0 / 转向 0.2（sbyte 25）/ 油门 230（0.90）
            FeedShiftCycles(learner, ref tick, maxRpm: 8000f, startGear: 6, count: 3, peakRpm: 7800,
                accel: 230, slip: 1.0f, steer: 25);

            double? median = learner.GetShiftPointRpm(probe);
            Harness.True("干净样本应该被采到", median.HasValue);
            Harness.Equal(
                "滑移 1.0 / 转向 0.2 / 油门 0.90 都在临界内，中位数应被拉到 7800",
                median ?? 0, 7800, 1.0);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    /// <summary>
    /// **低档放宽分支的关闭侧**（`CutLowGearThreshold = 3`）。
    /// <para>
    /// 与 <see cref="LowGearSpeedRiseStillLearns"/> 成对：那条验「≤3 档必须走放宽」，
    /// 这条验「&gt;3 档必须走严格」。
    /// 谁把 `CutLowGearThreshold` 改成 10（高档也放宽），这条立刻红。
    /// </para>
    /// <para>
    /// 用 4 档（&gt; 3）+ 半窗口爬 3.0 km/h：严格容差 1.5 会拒。
    /// </para>
    /// </summary>
    private static void AboveLowGearUsesStrictTolerance()
    {
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            long tick = 1000;
            FeedSawtoothEx(learner, ref tick, maxRpm: 8000f, gear: 4,
                highRpm: 7640, lowRpm: 7520, frames: 60, speedRisePerFrameKmh: 0.3f);

            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 4);
            Harness.False("4 档已超出放宽分支（>3），半窗口爬 3.0 km/h 应被拒", learner.HasLearnedCut(probe));
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    /// <summary>
    /// **转速平台判据拒掉上爬锯齿**（`CutPlatformDriftRpm = 40`）。
    /// <para>
    /// 真正的断油是锯齿：两半段的峰值都贴着限速器，后半段不再明显更高。
    /// 高转巡航时转速还在爬，后半段峰值会明显超过前半段，必须拒掉。
    /// </para>
    /// <para>
    /// ⚠️ **必须做「整体持续上爬」的锯齿**，不能做「前半段平台、后半段抬高」——
    /// 第一版写成两段阶梯，结果第 20 帧窗口里全是前半段（平台），当场就判定通过了。
    /// 正确做法：每一帧的基准转速都在涨，让**任何** 20 帧窗口都能看出爬升。
    /// 这里每帧基准 +20 转、锯齿 120 转，半窗口（10 帧）峰值差约 200 转，远超 40。
    /// </para>
    /// </summary>
    private static void ClimbingSawtoothRejected()
    {
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            long tick = 1000;
            for (int i = 0; i < 60; i++)
            {
                int baseRpm = 7000 + (i * 20);
                int rpm = i % 2 == 0 ? baseRpm + 120 : baseRpm;
                FeedFrameEx(learner, ref tick, maxRpm: 8000f, gear: 4, rpm: rpm);
            }

            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 4);
            Harness.False("整体持续上爬不是转速平台，不该学成断油", learner.HasLearnedCut(probe));
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    /// <summary>
    /// **转速平台判据的「容差内仍通过」侧**（`CutPlatformDriftRpm = 40`）。
    /// <para>
    /// 与 <see cref="ClimbingSawtoothRejected"/> 成对，把 40 从两侧夹死：
    /// 上一条测「爬 200 必须拒」，这条测「微爬 20 必须过」。
    /// 只测一侧时，把阈值改**小**（如 40→2，更严格）的变异会存活 —— 实测确实存活过。
    /// </para>
    /// <para>
    /// 这里每帧基准 +2 转，半窗口（10 帧）峰值差约 20 转，&lt; 40，应当通过。
    /// </para>
    /// </summary>
    private static void SlightDriftStillAccepted()
    {
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            long tick = 1000;
            for (int i = 0; i < 60; i++)
            {
                int baseRpm = 7400 + (i * 2);
                int rpm = i % 2 == 0 ? baseRpm + 120 : baseRpm;
                FeedFrameEx(learner, ref tick, maxRpm: 8000f, gear: 4, rpm: rpm);
            }

            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 4);
            Harness.True("半窗口峰值差约 20 转，在 40 容差内，应该学到", learner.HasLearnedCut(probe));
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    /// <summary>
    /// **高档车速容差的「刚好通过」侧**（`CutSpeedRiseTolerance = 1.5`）。
    /// <para>
    /// 上面 <see cref="HighGearSpeedRiseRejected"/> 测的是「+4 km/h 必须拒」，
    /// 这条测的是「+1.0 km/h 必须过」—— 两条一起把 1.5 夹死。
    /// 只测一侧的话，把容差改成 0.1 这种「过严」的变异会存活（实测确实存活过）。
    /// </para>
    /// </summary>
    private static void HighGearSmallSpeedRiseAccepted()
    {
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            long tick = 1000;
            // 半窗口（10 帧）爬 10 × 0.1 = 1.0 km/h，低于 1.5
            FeedSawtoothEx(learner, ref tick, maxRpm: 8000f, gear: 6,
                highRpm: 7640, lowRpm: 7520, frames: 60, speedRisePerFrameKmh: 0.1f);

            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 6);
            Harness.True("高档 +1.0 km/h 在容差 1.5 内，应该学到", learner.HasLearnedCut(probe));
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    /// <summary>
    /// **升挡样本取「最近 3 条」**（`RecentShiftSampleCount = 3`）。
    /// <para>
    /// 用户 2026-11-22 拍板：只认时间上最新的 3 条，新样本进来旧的学习值自然淘汰，
    /// 学错了也能被纠正 —— 不需要额外的「重新学习」流程。
    /// </para>
    /// <para>
    /// 用例：先喂 4 条高转样本（7800 附近），再喂 4 条低转样本（7000 附近）。
    /// 「最近 3 条」全是低转 → 中位数必须落在 7000 附近而不是被 7800 锚住。
    /// 谁把 `RecentShiftSampleCount` 改大（例如 10）或干脆取全历史，这条立刻红。
    /// </para>
    /// </summary>
    private static void ShiftMedianUsesRecentThree()
    {
        using ShiftPointLearner learner = NewLearner(out string dir);
        try
        {
            long tick = 1000;

            // 前 4 次升挡：峰值 7800
            FeedShiftCycles(learner, ref tick, maxRpm: 8000f, startGear: 2, count: 4, peakRpm: 7800);

            // 后 4 次升挡：峰值 7000
            FeedShiftCycles(learner, ref tick, maxRpm: 8000f, startGear: 6, count: 4, peakRpm: 7000);

            ForzaDataPacket probe = MakePacket(maxRpm: 8000f, gear: 9);
            double? median = learner.GetShiftPointRpm(probe);

            Harness.True("应该有升挡样本", median.HasValue);
            Harness.Equal("中位数必须落在最近的 7000 附近，不能被旧的 7800 锚住", median ?? 0, 7000, 1.0);
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    /// <summary>
    /// **原地轰油门不许记任何东西**（2026-12-11 用户要求「原地什么都不记录」）。
    /// <para>
    /// 场景按用户口述写死：**速度恒为 0**（原地 / 车库），50 秒内把 `EngineMaxRpm`
    /// 改 5 次、从高到低（11000 → 10000 → 9000 → 8000 → 7000 → 6000），
    /// 每段都在限速器附近来回锯齿。
    /// </para>
    /// <para>
    /// 这条钉四件事，任何一件破了都立刻红：
    /// ① 断油 / `MaxWotRpm` 不能被原地锯齿骗到（原地锯齿与真断油在数据上无法区分，
    ///    只能靠「车有没有在走」这一刀）；
    /// ② `MaxGearSeen`、升挡样本一个都不许记；
    /// ③ 连档案条目都不许建，落盘 json 必须是空的 `{}`；
    /// ④ 结尾的控制组：同一辆车开起来必须立刻恢复学习 —— 防的是「闸门写反、把真学习也关死」。
    /// </para>
    /// <para>
    /// ⏱ **这条用例按真实时间跑，约 56 秒**（3300 帧 × 17 ms），是全套里唯一的慢用例。
    /// 2026-12-11 用户明确表态「我宁愿多等 50 秒，也不愿意看到一个假结果」，所以不再压缩时间轴：
    /// `tickMs` 传的是 `Stopwatch` 的真实流逝毫秒，帧距 17 ms 也与真机 60 Hz 同密度。
    /// </para>
    /// </summary>
    private static void StationaryRevvingRecordsNothing()
    {
        using ShiftPointLearner learner = NewLearner(out string dir);
        // 用户 2026-12-11 明确要求：这条**按真实时间跑**（约 56 秒），宁可多等也不接受压缩时间轴的「假结果」。
        // 计时器精度先提到 1 ms，否则 Thread.Sleep(1) 在本机要睡 15.3 ms、Sleep(17) 睡 29.6 ms，
        // 帧距会变成 33 Hz（每窗帧数从 72 掉到 40），反而失真。
        using MillisecondTimer timer = new();
        try
        {
            Stopwatch clock = Stopwatch.StartNew();
            long frame = 0;
            float[] maxRpms = [11000f, 10000f, 9000f, 8000f, 7000f, 6000f];

            // 6 段 × 500 帧 × 17 ms ≈ 51 s —— 就是用户说的「50 秒内改 5 次量程」。
            // tick 传的是**真实流逝毫秒**（clock.ElapsedMilliseconds），与线上 `frame.ReceivedTickMs` 同源。
            foreach (float maxRpm in maxRpms)
            {
                for (int i = 0; i < 500; i++)
                {
                    frame++;
                    WaitUntilMs(clock, frame * 17);
                    float rpm = i % 2 == 0 ? maxRpm * 0.95f : maxRpm * 0.90f;
                    ForzaDataPacket packet = MakePacket(
                        maxRpm, gear: 1, rpm, speedKmh: 0f, carOrdinal: 4120);
                    learner.Update(in packet, clock.ElapsedMilliseconds);
                }
            }

            ForzaDataPacket probe = MakePacket(maxRpms[^1], gear: 1, speedKmh: 0f, carOrdinal: 4120);

            Harness.False("原地锯齿不许学出断油", learner.HasLearnedCut(probe));
            Harness.Equal("MaxWotRpm 必须保持 0", learner.GetMaxWotRpm(probe), 0, 1e-6);
            Harness.False("原地轰油门不许产生升挡样本", learner.GetShiftPointRpm(probe).HasValue);
            Harness.Equal("MaxGearSeen 必须保持 0", learner.GetMaxGearSeen(probe), 0);
            Harness.Equal("红区保持 0.90 兜底", learner.GetRedlineRatio(probe), ShiftPointLearner.AutoRedlineRatio, 1e-9);

            learner.Flush();
            string path = Path.Combine(dir, "shift-learning.json");
            Harness.True("落盘文件应当存在", File.Exists(path));
            string json = File.Exists(path) ? File.ReadAllText(path).Trim() : "(缺失)";
            Harness.True($"原地 50 秒后磁盘必须是空档案，实际：{json}", json == "{}");

            // 控制组：同一辆车开起来（速度 60），同一个 6000 量程，必须立刻恢复学习。
            // 同样真实 17 ms 帧距，300 帧 ≈ 5.1 s。
            for (int i = 0; i < 300; i++)
            {
                frame++;
                WaitUntilMs(clock, frame * 17);
                int rpm = i % 2 == 0 ? 5700 : 5600;
                ForzaDataPacket packet = MakePacket(
                    maxRpm: 6000f, gear: 1, rpm, speedKmh: 60f, carOrdinal: 4120);
                learner.Update(in packet, clock.ElapsedMilliseconds);
            }

            ForzaDataPacket movingProbe = MakePacket(maxRpm: 6000f, gear: 1, speedKmh: 60f, carOrdinal: 4120);
            Harness.True("行驶闸不能把正常行驶也关死", learner.HasLearnedCut(movingProbe));
        }
        finally
        {
            learner?.Dispose();
            Cleanup(dir);
        }
    }

    /// <summary>
    /// 等到 <see cref="Stopwatch"/> 走到目标毫秒。计时器精度已被
    /// <see cref="MillisecondTimer"/> 提到 1 ms，最后 2 ms 用自旋补齐。
    /// </summary>
    private static void WaitUntilMs(Stopwatch clock, long targetMs)
    {
        while (true)
        {
            long remaining = targetMs - clock.ElapsedMilliseconds;
            if (remaining <= 0)
            {
                return;
            }

            if (remaining > 2)
            {
                Thread.Sleep(1);
            }
            else
            {
                Thread.SpinWait(200);
            }
        }
    }

    /// <summary>
    /// 把本测试进程的系统计时器精度提到 1 ms（`timeBeginPeriod(1)`），退出时还原。
    /// <para>
    /// 不提升的话本机实测 `Thread.Sleep(1)` = **15.3 ms**、`Sleep(17)` = **29.6 ms**，
    /// 真实时间用例会被系统调度量化成 33 Hz，帧密度又跟真机（60 Hz）对不上。
    /// </para>
    /// </summary>
    private sealed class MillisecondTimer : IDisposable
    {
        private bool _raised;

        public MillisecondTimer()
        {
            _raised = TimeBeginPeriod(1) == 0;
        }

        public void Dispose()
        {
            if (_raised)
            {
                _ = TimeEndPeriod(1);
                _raised = false;
            }
        }

        [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        private static extern uint TimeBeginPeriod(uint milliseconds);

        [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
        private static extern uint TimeEndPeriod(uint milliseconds);
    }

    // ── 辅助（闸门用例专用）────────────────────────────────────────────────

    private static void FeedFrameEx(
        ShiftPointLearner learner,
        ref long tick,
        float maxRpm,
        byte gear,
        float rpm,
        byte accel = 255,
        float slip = 0f,
        sbyte steer = 0,
        float speedKmh = 180f)
    {
        ForzaDataPacket packet = MakePacket(
            maxRpm, gear, rpm, idleRpm: 800f, speedKmh: speedKmh,
            carOrdinal: 100, accel: accel, slip: slip, steer: steer);
        learner.Update(in packet, tick);
        tick += 30;
    }

    /// <summary>带滑移/转向拉转，用来构造「该不该采升挡样本」的输入。</summary>
    private static void FeedGearRampEx(
        ShiftPointLearner learner,
        ref long tick,
        float maxRpm,
        byte gear,
        float fromRpm,
        float toRpm,
        int frames,
        byte accel = 255,
        float slip = 0f,
        sbyte steer = 0)
    {
        for (int i = 0; i < frames; i++)
        {
            float rpm = fromRpm + ((toRpm - fromRpm) * i / Math.Max(1, frames - 1));
            FeedFrameEx(learner, ref tick, maxRpm, gear, rpm, accel, slip, steer);
        }
    }

    /// <summary>
    /// 连续做 <paramref name="count"/> 次升挡，每次把档内峰值拉到 <paramref name="peakRpm"/>。
    /// 每次升挡 = 在本档拉转若干帧、再发一帧下一档（触发 ObserveUpshift）。
    /// </summary>
    private static void FeedShiftCycles(
        ShiftPointLearner learner,
        ref long tick,
        float maxRpm,
        byte startGear,
        int count,
        int peakRpm,
        byte accel = 255,
        float slip = 0f,
        sbyte steer = 0)
    {
        byte gear = startGear;
        for (int i = 0; i < count; i++)
        {
            // 本档从低转拉到峰值。末帧就是峰值帧，ObserveUpshift 会取走 _gearPeakRpm。
            FeedGearRampEx(learner, ref tick, maxRpm, gear,
                fromRpm: peakRpm - 800, toRpm: peakRpm, frames: 8, accel: accel, slip: slip, steer: steer);
            gear++;
            FeedFrameEx(learner, ref tick, maxRpm, gear, rpm: peakRpm - 400, accel: accel, slip: slip, steer: steer);
        }
    }

    /// <summary>
    /// 手写一份 shift-learning.json，键与 <c>BuildKey</c> 的拼法一致。
    /// 用来复现「存量脏值落盘后再读回」这条真实故障路径。
    /// </summary>
    private static void WriteDirtyProfile(
        string directory,
        double[] cutValues,
        double? cutRpm,
        double maxWotRpm,
        int maxGearSeen)
    {
        // BuildKey = CarOrdinal|CarClass|CarPerformanceIndex|round(EngineMaxRpm)|DrivetrainType|NumCylinders
        const string Key = "100|3|900|8000|1|6";
        string cutList = string.Join(",", cutValues.Select(v => v.ToString("R", System.Globalization.CultureInfo.InvariantCulture)));
        string cutRpmText = cutRpm.HasValue
            ? cutRpm.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture)
            : "null";

        string json = $$"""
        {
          "{{Key}}": {
            "EngineMaxRpm": 8000,
            "CutRpm": {{cutRpmText}},
            "CutValues": [{{cutList}}],
            "CutCandidate": null,
            "CutDeviationCount": 0,
            "MaxWotRpm": {{maxWotRpm.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}},
            "MaxGearSeen": {{maxGearSeen}},
            "ShiftDeviationCount": 0,
            "Shifts": []
          }
        }
        """;

        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "shift-learning.json"), json);
    }
}
