# 遥测与红区学习教训

> 触发场景：改 `src/ForzaOverlay.Core/Learning/**`、`Telemetry/**`、`Visuals/**`，
> 或调整任何与红区、断油、换挡提示、档位判定相关的逻辑。
> 字段覆盖清单见 `docs/遥测字段覆盖表.md`；相关单测在 `tools/selftest/LearnerTests.cs`。

## 代码几乎不读遥测原始字段，全走派生属性

- 触发：统计「某字段有没有被用」、grep 字段名
- 错误做法：grep `packet.Speed`
- 正确做法：grep 派生属性名 —— `Speed`→`SpeedKmh`、`Accel`→`ThrottleNormalized`、`Gear`→`GearNumber`、`Boost`→`BoostBar`
- 验证：grep `packet.Speed` 会 **0 命中**；88 个字段里只有 31 个参与绘制
- 状态：active
- 最后复核：2026-12-01

## TireSlipRatio 与 TireCombinedSlip 是两个不同的量

- 触发：写滑移相关用例或判定
- 错误做法：拿 `TireSlipRatio`（偏移 84–96）
- 正确做法：只有 `TireCombinedSlip`（偏移 180–192）被使用
- 验证：看 `ShiftPointLearner.AverageSlip` 读的是哪一个
- 状态：active
- 最后复核：2026-12-01

## 档位有效值只有 1~10，11 是换挡中

- 触发：断油检测、升挡采样、最高档判断
- 错误做法：把 11 当有效档位；或用遥测区分「车库」与「停车」
- 正确做法：只接受 1~10，否则换挡慢的车永久学不到。`0`/`-1` 是空档/倒挡，`11` 是换挡中。`MaxGearSeen` 曾在 `Load` 时把存量的 11 归零
- 验证：`tools/selftest` 有两条 `MaxGearIgnores` 用例
- 状态：active
- 最后复核：2026-12-01

## 档位 11 的显示行为是「保持上一档」，单帧测不出

- 触发：验证 `Gear=11` 的显示
- 错误做法：只发一帧 11 就断言
- 正确做法：**先发 `9` 让它稳定、再发 `11`**，确认仍显示 `9`。7 条绘制路径（5 个 `*Scene.FormatGear` + `GearTextFormatter`）都返回 `_stableGearText`
- 验证：已在 `tools/verify` 落地（`gear-11` 用例用 `VerifyScenario.Warmup` 两步发帧）；`tools/snapshot` 做不了，因为它是单帧工具、每张图新建场景
- 状态：active
- 最后复核：2026-12-01

## EngineMaxRpm=0（菜单/车库）只能靠 verify 验

- 触发：验证进出菜单时的量程行为
- 错误做法：想给 `SnapshotCase` 加个 `MaxRpm` 字段去测（试过，白改）
- 正确做法：正确处理在 `HudScene.EffectiveMaxRpm()`（记住最后一次有效值）；必须用 `tools/verify` 走那个状态机
- 验证：snapshot 直接把值递给场景、不经过状态机，传 0 进去会按 0 重算整套刻度，与真机行为无关（与正常 8000 的图差 455 像素、整幅变化）
- 状态：active
- 最后复核：2026-12-01

## snapshot 的 --max-rpm 本来就能测量程自适应

- 触发：想验证红区或刻度随量程变化
- 错误做法：以为需要新加字段
- 正确做法：`--max-rpm 9500` 会画到刻度 10（`spanRpm` 向上取整到 10000），`--max-rpm 8000` 画到 8
- 验证：出图数刻度格数
- 状态：active
- 最后复核：2026-12-01

## 截图对比必须关掉红区校准

- 触发：做外观基线或截图对比
- 错误做法：让 `EnableRedlineCalibration` 保持开启
- 正确做法：配置里设 `EnableRedlineCalibration: false`。红区逻辑由单测覆盖，外观基线必须是确定值
- 验证：实测加一个 9 档 7200 转预热帧，`MaxWotRpm` 6000→7200、红区 0.75→0.90，`RpmColorScale` 的 `yellowStart = redline − 0.10` 从 0.65 跳到 0.80，把 75% 转速用例**从黄画成青** —— 输入一个字没改
- 状态：active
- 最后复核：2026-12-01

## snapshot 做不了依赖上一帧状态的用例

- 触发：要测 `_stableGearText` 之类的状态机行为
- 错误做法：用 `snapshot`
- 正确做法：`RenderOne` 每次 `using` 新建场景，状态永远是初值。这类必须用 `tools/verify` + `VerifyScenario.Warmup`
- 验证：量程为 0 的用例要预热成**非 8000** 才有区分度
- 状态：active
- 最后复核：2026-12-01

## BuildKey 不许含 EngineIdleRpm

- 触发：改车辆档案键 `ShiftPointLearner.BuildKey`
- 错误做法：把怠速也拼进键
- 正确做法：键只放静态属性 —— `CarOrdinal` / `CarClass` / `CarPerformanceIndex` / `EngineMaxRpm`（取整后稳定）/ `DrivetrainType` / `NumCylinders`
- 验证：怠速是**会漂移的实时读数**（冷车/进菜单读到 1011，开起来回落 800），拿它当键会让同一辆车分裂成两个档案、写入时来回切换，表现为「红区忽大忽小、玩久了变小」。实测 car 3886 同时存在 `...|9000|1011|...`（空）和 `...|9000|800|...`（有数据）
- 状态：active
- 最后复核：2026-12-01
