# 断油与换挡学习教训

> 触发场景：改 `ShiftPointLearner` 的断油检测、升挡采样、档内峰值、换挡提示逻辑。
> 上游规格见 AGENTS.md §8 摘要；单测在 `tools/selftest/LearnerTests.cs`。

## 打滑有「余波窗口」，滑移闸挡不住它

- 触发：以为把滑移闸加在 `ObserveCut` 入口就万事大吉
- 错误做法：只盯「打滑当时」的滑移值
- 正确做法：知道存在**转速未落、滑移已恢复**的 1~2 秒盲区。这段里 `TireCombinedSlip` 已回落到 0.4~0.8（过闸），但转速仍停在打滑时糊高的位置
- 验证：2026-12-01 04:35 那局（用户**故意打滑**测试修复），`04:38:10 记录 1->2 峰值=8850 滑移=0.42` 与 `04:38:24 峰值=8852 滑移=0.81` 两帧都是余波，滑移看起来完全干净，却把 `MaxWotRpm` 写到了 8852（98.4%）。同一局 `CutValues=0` 说明**断油样本确实被闸挡住了**——闸对断油有效，对 `MaxWotRpm` 无效
- 状态：active
- 最后复核：2026-12-01

## MaxWotRpm 偏高不等于红区坏掉

- 触发：看到 `MaxWotRpm` 接近满表就以为红区报废
- 错误做法：拿 `MaxWotRpm / maxRpm` 直接当红区
- 正确做法：红区走 `GetRedlineRatio`，`MaxWotRpm` 在自动挡路径里**只做上界钳制**（`ClampToMaxWot`）。中位数低于它时完全不参与计算
- 验证：实测 car 4232 `MaxWotRpm=8852 (98.4%)` 但升挡中位 8435 → 钳制未生效 → **红区 93.7%，正常**。误以为「96.5% 死锁」是算错了分母。它真正起作用的地方是**断油定稿峰值门槛** `peakRpm >= MaxWotRpm × 0.99`（`TryFinalizeCutLocked`），正常升挡 8435 够不到 → 红区没事但断油学不到
- 状态：active
- 最后复核：2026-12-18

## 升挡样本池 = 全局最近 10 次，不分档位

- 触发：想「优化」升挡样本的采样策略
- 错误做法：按档位设配额（旧 `MaxShiftSamplesPerGear = 5`）；或加「同档位 60 转内视为重复」去重；或做偏离检测/主导簇
- 正确做法：纯粹按时间滚动，新样本进来最老的自动挤掉
- 验证：实测 955 条样本里 1~3 档占 48.4%、7~10 档只占 15.9%，单场会话 9→10 档常只有 3 次 → 按档配额会让低档占满、红区跟着当前档位来回跳。60 转去重会把正常波动全丢掉（实车同档换挡点极差才 80 转）。偏离检测/主导簇已被用户明确否决
- 状态：active
- 最后复核：2026-12-01

## 红区 = 断油优先，绝不要拿升挡点当手动挡红区

- 触发：改 `GetRedlineRatio`
- 错误做法：用升挡中位数当红区
- 正确做法：断油点是否采用走 `ResolveCut` 仲裁 —— 可信断油 / 暂定高比例断油用 `Max − (Max−断油) × k`（断油/Max < 0.88 用 k=1.9，否则 1.7），升挡中位只在低于断油点时作下限护栏；暂定低比例（<0.88）不采用断油点，回退升挡中位 → MaxWot → 0.90；学不到断油才用最近 3 条升挡中位数；夹 0.50~0.98
- 验证：玩家照换挡提示（断油×0.98）换挡，升挡样本天然挤在断油下方，拿它当红区会让红区随驾驶习惯逐步变窄、第 4 颗换挡灯在断油前永不亮。实测 4221 升挡点首末差 +425 转，红区从 86.8% 一路爬到 92.4%，而断油公式稳在 90.0%
- 状态：active
- 最后复核：2026-12-18

## GetRedlineRatio 的契约是「占 maxRpm」，不是「占表盘量程」

- 触发：把 learner 返回值当单表盘的弧比例用
- 错误做法：直接用返回值
- 正确做法：`Math.Clamp((float)ratio * maxRpm, 0f, spanRpm) / spanRpm` —— 先换 rpm，再夹量程，最后除回比例。新写单表**照抄 `AltezzaScene.ResolveRedline`**
- 验证：单表盘弧/刻度按 `spanRpm`（千转向上取整，9500→10000）画，两者分母不同，直接用会抬高 `(span−max)/max`，9500 转车 = **4.3 个百分点**，表现为「红区起点偏右、红区带变窄」。ES / 极简弧环 / 漂移锁链都踩过，咬地鲨一直是对的
- 状态：active
- 最后复核：2026-12-01

## 饱和断油值读取时也要过滤

- 触发：读存量学习数据
- 错误做法：直接信 `profile.CutRpm`
- 正确做法：`TryReadCutRpm` 过滤掉 ≥99% Max 的值（`ResolveCut` 再按可信分级决定是否采用），回落升挡中位数
- 验证：存量脏值（car 1124 = 7960 = 99.5% max）套公式会得到 98% 的报废红区
- 状态：active
- 最后复核：2026-12-18

## HasLearnedCut 必须与 GetCutInfo 共用同一套判定

- 触发：新增任何「有没有学到断油」的查询
- 错误做法：各自读 `profile` 字段；或直接写 `profile.CutRpm > 0`
- 正确做法：`HasLearnedCut` 直接返回 `ResolveCut(packet).CutAdopted`，所有查询（`GetRedlineRatio` / `GetCutInfo` / `GetShiftHintRatios` / `HasLearnedCut`）走同一处
- 验证：旧实现漏了饱和过滤，对 7960 那种脏值 `HasLearnedCut` 说「学到了」而 `GetCutInfo` 说「没学到」，同一问题两个公开 API 给出相反答案。过滤条件一分散就会漏（当时采样侧和读取侧各有一道 0.99，而第三处没有）。`tools/selftest` 有两条用例从正反两个方向钉住
- 状态：automated
- 最后复核：2026-12-18

## 断油滑移闸覆盖全档位，且 1 档额外收紧

- 触发：改 `ShiftPointLearner.ObserveCut` 的滑移闸
- 错误做法：只挡 1 档（旧实现 `GearNumber == 1 && slip > 1.2`）；或推广到全档位时把 1 档的 1.2 一起放宽成 1.5
- 正确做法：全档位过 `slip > ShiftSamplingSlip(1.5)`，**并且** 1 档额外过 `CutSlipGearOne = 1.2`，两条取更严的那个
- 验证：只挡 1 档时，car 4232（自动挡）在 **3 档滑移 8.61 / 4 档 7.74** 的降档加速工况下把假断油 8830 学进来；放宽 1 档后 `MaxWotRpm` 又爬到 8852（98.4%）。`tools/selftest` 有专门用例，变异 3/3 全抓
- 状态：automated
- 最后复核：2026-12-01

## MaxWotRpm 被污染会让某辆车永久学不到断油

- 触发：排查「某车红区永远偏高/学不回来」
- 错误做法：以为是「老数据太多」
- 正确做法：先算两个门槛 —— 饱和过滤 `rpm >= maxRpm×0.99` 与定稿峰值门槛 `peakRpm >= MaxWotRpm×0.99`（`TryFinalizeCutLocked`）。**相等就是死锁**。出口：设置页「清空自学习数据」（`ShiftPointLearner.ClearAll()`）或直接删 json
- 验证：`MaxWotRpm` 被顶到 98.6% 后，自动挡（正常 8430 就升挡）的新样本 100% 被拒，红区冻在 96.5% 回不到 91.1%，且 `MaxWotRpm` 只增不减、落盘不可逆。坏档案只有 1 条 CutValues 即可复现
- 状态：active
- 最后复核：2026-12-18

## 清空自学习数据会把 MaxWotRpm 一起清掉

- 触发：清档后发现 `MaxWotRpm` 仍然很高，怀疑清得不干净
- 错误做法：去查清档逻辑
- 正确做法：`ClearAll()` 是**完整清空**，不止 `_profiles` —— 还要清 `_activeKey` / `_activeCarIdentity` / `_activeRpmIdentity` / `_cutRunRecorded` / `_maxRpmWindow` / `_stableMaxRpm` / `_lastMaxRpmSampleTick` / `_lastMaxRpmLogTick` / `_peakGear` / `_gearPeakRpm` / `_lastGear`，并调 `ResetCutStateLocked(int.MinValue)` 清回落与降档保护状态。**量程必须一起清**：档案键含 `EngineMaxRpm`，只清 profiles 会让键继续钉在旧量程（实测 `4120|3|700|11000|2|6`），新学到的 8250 一除就成 74.91%
- 验证：清空后 `data/shift-learning.json` 必须是 `{}`；对照模拟 S1/S6 从 **74.91% → 91.56%**。两处都对却仍「很高」，才是清档之后重新学脏的，转去查采样闸门
- 状态：active
- 最后复核：2026-12-18

## 车没在走时什么都不许记（原地轰油门不是样本）

- 触发：车库 / 停车状态踩油门顶限速器，或原地拨档；用户报「明明定死过，为什么又复现了」
- 错误做法：以为能靠 `IsRaceOn` 区分车库与停车 —— **车库也是 1**，分不出来。于是原地轰出来的断油与升挡被当真样本（模拟实测学到断油 8560、升挡中位 8490 / 94.33%）
- 正确做法：只用速度闸 `bool moving = packet.SpeedKmh >= MaxRpmSpeedGateKmh`（3 km/h）。不 moving 时：不建档案、不记 `MaxGearSeen`、不跑 `ObserveCut` / `ObserveUpshift`、调 `ResetCutStateLocked(int.MinValue)` 清回落状态（含降档保护）、把 `_gearPeakRpm` 归零；**保留**帧状态（`_lastGear` / `_lastThrottle`）与键的只读更新
- 验证：`tools/selftest` 的 `StationaryRevvingRecordsNothing`（按真实时间喂约 50 秒）断言断油「未学到」、`MaxWotRpm`=0、升挡中位「无」、`MaxGearSeen`=0、落盘 `{}`；把 `MaxRpmSpeedGateKmh` 改成 0 时 4 条断言全红
- 状态：automated
- 最后复核：2026-12-11

## 改调校 ≠ 换车，量程缓存不能被 PI 重置

- 触发：改 `BuildCarIdentity` / 量程缓存 `_stableMaxRpm` 的重置条件
- 错误做法：拿 `BuildCarIdentity`（含 `CarPerformanceIndex`）同时决定「换车」和「清量程缓存」
- 正确做法：**两件事用两个键**。`_stableMaxRpm` 的重置只用 `CarOrdinal + NumCylinders`（`BuildRpmIdentity`）；PI 是**调校**的产物，改齿比/减重/换轮胎都会让它变，而 `EngineMaxRpm` 是发动机静态规格、改调校不变
- 验证：用户实测「中间换了一次调教，跑到 10 档突然减速时红区变大了」。旧实现里 PI 变化 → `_stableMaxRpm = 0` → 同一帧采信过渡帧的偏小量程 7800（正常 8000）→ `cut/max` 与红区公式的分母同时变小 → 红区从 0.9150 跳到 0.9564（**+4.14 个百分点**）
- 状态：automated（`selftest` 的「换调校：PI 变了不得重置量程缓存」）
- 最后复核：2026-12-02

## 变异验证的三个坑（改 ShiftPointLearner 必看）

- 触发：给 `ShiftPointLearner` 写回归用例后做变异验证
- 错误做法 / 正确做法，按踩坑顺序：
  1. **用例走错路径**：没先喂锯齿学到断油，红区走的是「升挡中位 / `MaxWotRpm` / 0.90」分支，那条路径根本不用 `max` 当分母 → 用例假通过。**必须先 `FeedSawtooth` 造出真断油**，并断言 `HasLearnedCut` 为真
  2. **车辆参数没传进 helper**：`FeedSawtooth` 默认 `carOrdinal=100 / PI=900`，与断言的 1124/412 不是同一档案 → `HasLearnedCut` 永远为假。helper 要能把车辆参数透传下去
  3. **断言自己污染了状态**：`GetCutInfo(packet)` 内部调 `StableMaxRpm`，而它是**只升不降的写操作** —— 传一个 8000 的 packet 进去会把刚被污染的 7800 悄悄修回 8000，bug 就被掩盖了。**断言要用与被测路径相同的 packet**（都用偏小的 7800）
- 验证：三项都踩过，前两次用例显示 `[OK]` 但变异后仍 `[OK]`（空过）；第三次改对后，变异版本精确失败在 0.9564
- 状态：active
- 最后复核：2026-12-02

## 增量编译可能没重编 Core，用例结果不可信

- 触发：改了 `ForzaOverlay.Core` 的 `.cs` 后跑 `selftest`，结果与源码预期不符
- 错误做法：直接相信 `dotnet build tools\selftest` 的输出（它只保证 selftest 自身是最新的）
- 正确做法：可疑时用 `dotnet build <proj> -t:Rebuild` 强制重建，并核对 `ForzaOverlay.Core.dll` 的 `LastWriteTime` 晚于源文件
- 验证：2026-12-02 修量程重置时，源码 22:11:27 已改好，而 DLL 仍是 22:16 的旧构建，导致「修复没生效」的假象排查了近十轮
- 状态：active
- 最后复核：2026-12-02

## 讲学习数据前必须重新读文件，别看旧快照

- 触发：要向用户报告「你的车断油学不到 / 红区异常」之类结论
- 错误做法：拿几十分钟前读过的 `data/shift-learning.json` 内容当现状（2026-12-02 我就这么干了：20:10 读到 `CutRpm: null`，到 20:52 还拿它当结论，而文件在 20:40 已更新成 `CutRpm: 9161.38`，用户直接反问「我没说学不到啊」）
- 正确做法：**每次讲结论前重新读文件，并核对 `LastWriteTime`**。游戏跑一圈就会改写它，几分钟前的快照就可能失效
- 验证：同一次排查里，20:10 的 `CutRpm=null / CutValues=[]` 与 20:40 的 `CutRpm=9161.38 / CutValues=[9161.38]` 是两个完全不同的状态
- 状态：active
- 最后复核：2026-12-02

## 别拿升挡中位数去比断油定稿门槛

- 触发：判断「某车断油能不能学到」
- 错误做法：用升挡中位数（如 8450）去比 `MaxWotRpm × 0.99`（如 9086），得出「够不到」
- 正确做法：**断油样本来自踩断油时的转速，不是升挡转速**，两者在真车上本来就不同。要看断油是否学到，直接看 `CutValues` 有没有有效样本（`> 0` 且 `< max × 0.99`）
- 验证：2026-12-02 我按升挡 8450 < 9086 判定「学不到」，而实际 `CutRpm=9161.38` 早已学到且未被 0.99 饱和过滤挡掉 —— 这是本条与「MaxWotRpm 偏高不等于红区坏掉」相通的误判
- 状态：active
- 最后复核：2026-12-02

## 断油判定是回落签名状态机（2026-12-18 起）

- 触发：改 `ObserveCut` / `TryFinalizeCutLocked` / `SubmitCutLocked`
- 错误做法：恢复旧 20 帧窗口、V 形触碰链或候选二次确认；或整段重写 `ObserveCut` 时不逐条核对旧闸门
- 正确做法：资格帧峰值 → 回落 ≥1 幅度（`Math.Round(maxRpm) < 7500` 用 45，否则 100）触发 → 回升 ≥1 幅度 / 升挡帧 / 触发后 500ms 超时定稿，写入峰值 − 40，单次命中直接写入；触发帧深掉 >3×幅度、车速骤降 >2 km/h、车速上涨超限（≤3 档 5 km/h / 其余 1.5 km/h，相对峰值帧）整段作废；降档保护到下一次升挡（不更新 MaxWotRpm / 不产证据 / 不记 `_gearPeakRpm`），结束保护的那次升挡帧不记升挡样本（`_justEndedDownshiftHold`）；`TryFinalizeCutLocked` 保留 `cut < max×0.75` 防御下限
- 验证：`tools/selftest` 的回落/降档/车速容差用例；2026-12-18 全套 87 通过 / 0 失败
- 状态：automated
- 最后复核：2026-12-18
