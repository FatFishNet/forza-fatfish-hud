# verify/baseline — 外观基准图

`tools/verify` 的截图基准。**下一阶段「快照判定线」直接读这里做对比。**

## 这是什么

12 种仪表样式 + 7 种按键可视化样式 × 各自用例的**裁剪图**，只保留 HUD 视口区域（`x=28 y=51 w=1264 h=681`），
去掉桌面壁纸、任务栏、终端窗口等无关像素。

| 样式 | 张数 | 用例 |
|---|---|---|
| classic | 9 | 公共集 + `classic-rows` + `vacuum` |
| festival | 9 | 公共集 + `ghost-speed` + `vacuum` |
| shifttree | 8 | 公共集 + `leds` |
| nfs19 | 10 | 公共集 + `boost-gauge` + `boost-over` + `vacuum` |
| altezza | 9 | 公共集 + `three-gauges` + `vacuum` |
| ring | 9 | 同上 |
| driftchain | 9 | 同上 |
| neon | 10 | 同上 + `backdrop-busy` |
| rally | 11 | 同上 + `boost-vacuum` / `boost-positive` |
| touge | 11 | 同上 + `boost-vacuum` / `boost-positive` |
| timeattack | 9 | 同上（无增压小表，故不含 boost 用例） |
| gridarray | 9 | 同上（增压只显示数字、无小表，故不含 boost 用例） |
| keyviz-neon | 2 | `touge-keyviz-pressed` / `touge-keyviz-steer-left` |
| keyviz-warmgray | 2 | 同上 |
| keyviz-rose | 2 | 同上 |
| keyviz-apricot | 2 | 同上 |
| keyviz-nailong | 2 | 同上 |
| keyviz-bigfish | 2 | 同上 |
| keyviz-retro | 2 | 同上 |

公共集：`cruise` / `full-rpm` / `zero` / `gear-11` / `reverse` / `menu-maxrpm-zero` / `hot-tires`。
（`vacuum` 不在公共集里 —— 只有**真的画增压表**的样式才发负压，见下。）

合计 **127 张**。

### 按键可视化样式为什么各占一个目录

7 个按键样式都在 `--style touge` 下出图，文件名同为 `touge-keyviz-pressed.png` /
`touge-keyviz-steer-left.png`。若都塞进 `baseline/touge/`，7 份同名文件会互相覆盖；
而且不开按键的普通 touge 验证（没有这 2 张）会被判定线判「缺失」。所以按键样式各占
`baseline/keyviz-<样式>/`，文件名仍保持 verify 的原始名字。判定时用目录名过滤：

```bash
python tools/judge.py temp/verify-keyviz-warmgray --style keyviz-warmgray
```

候选目录按扁平布局找 `touge-keyviz-pressed.png`，因此 `verify -o temp/verify-keyviz-*`
的原始输出可以直接喂给 judge，无需整理成子目录。

## 为什么真空用例只给部分样式

`vacuum` 只在 nfs19 / altezza / classic / festival(GHOST) 这几个**有增压显示**的样式上发，
其余样式（shifttree / ring / driftchain / neon）根本不渲染增压 —— 给它们发负压值
不会改变任何一个像素，只会多存一张和 `cruise` 逐字节相同的图。

> **neon 连正压也不画**：东京霓虹在原型阶段就移除了增压小表（见
> `docs/东京霓虹规格.md` §6），所以它两个增压用例一个都没有。
> **rally 是唯一同时发真空与正压的样式**（`boost-vacuum` −0.5bar / `boost-positive` +1.5bar），
> 因为它的指针式增压小表量程横跨 −1.0 ~ 3.0，真空段和正压段是两套不同的几何。

## ⚠️ 负压值必须落在量程内

`Nfs19Scene` 的增压指针是 `value = bar / 2.0` 再乘 120°。取 ±3bar 时：

| 用例 | bar | value | 旋转角 |
|---|---|---|---|
| 满压（旧） | +3.0 | +1.50 | **+180°** |
| 真空（旧） | −3.0 | −1.50 | **−180°** |

`+180°` 与 `−180°` 是同一个旋转，两用例画出**逐字节相同**的图（实测 SHA256 一致，
`e4bbed63…`）。所以现在改成：满压取 +2.0（量程上限）、超量程单独一个 `boost-over`（+3.0）、
真空取 −0.5。四个角度 342° / 30° / 90° / 240° 互不相同，用例才有区分度。

**以后加增压用例时，先确认目标角度不落在对跖点上。**

## 两个「靠上一帧状态」的用例

`gear-11` 和 `menu-maxrpm-zero` 都**不能单帧发**，必须先发一帧预售值（`VerifyScenario.Warmup`），
否则测的是场景初值、证明不了任何东西。

### `gear-11`：先 9 再 11

所有绘制路径收到 `Gear = 11`（换挡中）都返回**上一档的稳定文本**，单帧直接发 11 只会读到
场景初值 `"N"`。所以先预热 9 档，再发 11，**期望图上显示 9**。

### `menu-maxrpm-zero`：先 9500 再 0

游戏在菜单/车库/暂停时不发量程（`EngineMaxRpm = 0`），正确处理是沿用最后一次有效值。

⚠️ **预热值必须不是 8000**：兜底值恰好也是 8000，若预热 8000 再发 0，
「沿用上次」与「退回兜底」画出来完全一样，用例等于没测。
这里用 **9500** —— 沿用时量程是 0~10（span 向上取整到 10000），兜底时会退回 0~8（span 8000），
读刻度终点一眼可辨。

## ⚠️ 红区校准必须在基准里关掉

`verify` 写的 `config.json` 里 `EnableRedlineCalibration` **必须是 `false`**。

开着的话红区是**学习出来的**，而所有用例共用同一个 HUD 实例、学习数据会在用例之间累积。
实测教训（2026-11-30）：加了一个 9 档 7200 转的预热帧后，`MaxWotRpm` 从 6000 涨到 7200，
红区 `0.75 → 0.90`，`classic` 转速条的 `yellowStart = redline − 0.10` 从 0.65 跳到 0.80，
把一个 75% 转速的用例**从黄画成青** —— 用例输入一个字没改，颜色却变了。

关掉后 `shift-learning.json` 不再生成，两次独立运行逐图一致（实测 28/28）。
红区绘制本身由 `ShiftPointLearner` 的单元测试覆盖，不该靠截图。

## 为什么是裁剪图而不是全屏

全屏 1920×1080 合计 **45.6 MB**，裁剪后 **3.11 MB**（-93%）。
而且全屏图里含桌面壁纸、任务栏、终端窗口，**这些每次都不同**，
拿它做基准会把无关变化算进差异里。所以**不要拿原始截图做逐字节比较** ——
那必然全不同，要比较就得先裁到视口（判定线会自动裁）。

## 怎么重新生成

```powershell
# 1. 先跑一遍（**跑之前关掉桌宠和其他置顶窗口**，详见 tools/README.md）
dotnet run --project tools/verify -- `
    --exe src/ForzaOverlay.App/bin/Debug/net8.0-windows/ForzaFatFishHUD.exe `
    --style ring --hold 40 -o temp/verify-ring

# 2. 裁到视口后覆盖 baseline
python tools/verify/make_baseline.py temp/verify-all tools/verify/baseline
```

## ⚠️ 什么时候才该更新基准

**只在「这次改动是有意的视觉变化」时更新。** 判定线报警时的处理步骤：

1. 先用 `tools/diff.py` 看差异在哪、有多大
2. 确认这个变化是**你想要的**（改了字体 / 调了颜色 / 挪了位置）
3. 才重新生成基准并连同代码一起提交

**如果差异不是你预期的，那是 bug，不要更新基准去迁就它。**
这条和「测试挂了就改断言」是同一个错误。

## 已知会让像素变化的因素

这些变化**不代表代码有 bug**，判定线需要容忍：

| 因素 | 影响 |
|---|---|
| 字体加载失败 | 回退系统字体栈，字形全变（`snapshot` 与本工具都会） |
| 屏幕缩放 / DPI | 视口尺寸变，裁剪区域随之变 |
| 系统版本 / 显卡驱动 | 抗锯齿与文字渲染的细微差异 |
| 计时相关动画 | 呼吸辉光、指针缓动处于不同相位 |

最后一条最麻烦：`ring` / `driftchain` 有呼吸辉光，`deltaSeconds` 不同相位亮度就不同。
所以判定线**不能用像素差率**（AGENTS §13 也写着「配色用主色分析，不要用像素差率」），
要按主色 + 几何量（红区起点位置、指针角度）来判。

### 呼吸辉光实际有多大（实测，用于标定容差）

两次真机运行、同名用例、逐 16×16 分格比墨迹占比：

| 样式 | 最大单格差 | 说明 |
|---|---|---|
| **ring** | **0.071**（p99 = 0.088） | 环外辉光涨落，墨迹整块跨过 `lum>40` |
| driftchain | 0.001 | 辉光弱，几乎无影响 |
| classic / shifttree | ≤ 0.004 | 无辉光 |

所以 `judge.py` 给 `ring` 单独放宽到 `cell_ink = 0.09`（`STYLE_TOLERANCE_OVERRIDES`），
**不是全局放宽** —— 其余样式保持 0.05，否则会漏报真实改动。

上限的依据：一次真实的用例值改动（真空 −3bar → −0.5bar）造成的分格差是 **0.115**，
取 0.09 仍能把它和辉光相位分开。再放宽就会漏。

## 生成环境

```
2026-12-03 16:4x（仪表样式）/ 2026-12-20（按键样式）  1920×1080  100% 缩放  Windows 11
HUD 视口 x=28 y=51 w=1264 h=681（模拟窗口固定在左上 20,20，1280×720）
127 张 / 19 样式（12 仪表 + 7 按键）/ 5.0 MB；判定线自检 127/127 通过
```

基准是**分批长出来的**，每一批只重拍自己那几个样式，其余样式原封不动继续可用：

| 批次 | 累计张数 | 说明 |
|---|---|---|
| 初版（2026-11-30） | 67 | 8 样式，用例集尚未收齐 |
| 补 `menu-maxrpm-zero` 等公共用例 | 82 | 加 Rally King 之前的稳定态，备份在 `temp/baseline-backup-20261202/` |
| 加 Rally King（2026-12-02） | 93 | 新增 rally 11 张 |
| 刻度重排 + 峠道 JDM（2026-12-02 晚） | **104** | rally 11 + neon 10 重拍（刻度数字 0..9 → 0..N）、新增 touge 11；旧 rally/neon 备份在 `temp/baseline-backup-20261202-touge/` |
| Rally King 红区/位置修复（2026-12-02 夜） | **104** | 仅重拍 rally 11 张：红区段改为跟学习红区走（原写死末 5 段，比红区早约 340 转点亮）、默认位置左下 → 右下（X 0.03→0.70 / Y 0.66→0.64）。其余 10 样式代码未动，基线原封未动继续可用。旧 rally 11 张备份在 `temp/baseline-backup-20261202-redfix/` |
| 峠道 JDM 刻度格数修复（2026-12-02 深夜） | **104** | 仅重拍 touge 11 张：`TickCount` 写死 18 → 改 `千转数 × 2`（与数字 `top` 同源）。10000 量程从「18 格 / 9 个大刻度 + 11 个数字」改成「21 格 / 11 个大刻度」，大刻度与数字逐级对齐。旧 touge 11 张备份在 `temp/baseline-backup-20261202-touge-ticks/` |
| Time Attack 新增（2026-12-02 夜） | **113** | 新增 timeattack 9 张。彗星尾迹 + D2D 原生虚线环 + 三套红区着色；基准 332×297，默认右下。 |
| 格阵 GRID-6 新增（2026-12-03） | **122** | 新增 gridarray 9 张。首款矩形长带；基准 598×240，默认 16:9 中下居中。旧 113 张备份在 `temp/baseline-backup-20261203-gridarray/`。**⚠️ 踩过一次坑**：`make_baseline.py` 若喂 `temp/verify-all`（里面躺着 8 个样式的历史截图）会把它们一起重拍——**必须只喂当前样式的临时目录**。 |
| 按键可视化新增（2026-12-20） | **136** | 新增 `keyviz-neon` / `keyviz-warmgray` / `keyviz-rose` / `keyviz-apricot` / `keyviz-nailong` / `keyviz-bigfish` / `keyviz-retro` 各 2 张（`touge-keyviz-pressed` / `touge-keyviz-steer-left`），共 14 张；只喂这 7 个按键样式的临时目录，13 个仪表样式的 122 张原封未动。 |
| 移除 ES（2026-12-20） | **127** | 删除 `es/` 9 张（随 ES 仪表样式整体移除），其余 19 个目录 127 张原封未动。旧 9 张备份在 `temp/baseline-backup-es-20261220/`。 |

> 张数对不上时先查 `judge.py` 的「缺失」计数：只跑一个样式时，其它样式的图当然
> 「找不到」，那不是基准缺图。`--self-check` 才是拿基准跟自己比，它必须 127/127。
