# tools — ForzaOverlay 的验证工作流

把「改一行代码 → 启动游戏 → 用眼看」变成「改一行 → 出一张图 → 量一遍」。

有两条路线，**用途不同，不要混用**：

| 路线 | 工具 | 测什么 | 要不要启动程序 |
|---|---|---|---|
| **A 离屏快照** | `tools/snapshot` | 几何正确性（指针角度、刻度、颜色、定槽） | 不用，纯离屏 |
| **B 真机验证** | `tools/verify` | 外观验收 + 资源占用 / 泄露趋势 | 要，但**不需要真游戏** |
| **C 纯逻辑单测** | `tools/selftest` | 不依赖绘制的算法（换挡学习、红区公式） | 不用，纯函数 |

A 适合「这个弧画得对不对」，B 适合「这个新仪表做完了，能看了吗、吃多少资源」，
C 适合「红区公式改坏了没有」——它连图和程序都碰不到，跑一次 1.3 秒。

## 新设计稿进来时的完整流程（2026-12-01 建立）

以前「HTML 设计稿 → C# 绘制代码」中间**全是人工翻译**，没有任何机器校验，
AGENTS §14 那 20 条易错点大半是这么来的。现在是**四步 + 一步前置**：

```bash
# 0. 【前置】先向用户索取完全权限。新仪表必然要跑 verify（启动真实程序），
#    这一步不是"到时候再说"，而是动工前就问。见 AGENTS §4.4

# 1. 抽几何常量（canvas 稿读 JS 常量，SVG 稿走 render.py --svg）
python tools/design_extract.py temp/新稿.html --style 名字
#    → 输出 17 个常量 + 可直接粘贴的 C# 常量块，连 135° 起始角都换算好

# 2. 渲染出来反向量一遍，验证「代码写的」和「实际画的」一致
python tools/render.py temp/新稿.html --shot temp/neon/design-1440.png --width 1440 --height 720
python tools/neon_probe.py temp/neon/design-1440.png
#    → 实测半径 vs 声明半径（东京霓虹实测 146.00 / 声明 146）

# 3. 反推布局参数：基准 / ContentShift / 默认 Y / WidthRatio + 逐分辨率越界检查
python tools/layout_solve.py --width 302 --height 302 --content 292x292 --shift-from 44,30

# 4. 写代码 → 出图 → 单测 → 【必须】资源长跑
dotnet run --project tools/snapshot -- --style neon --width 302 --height 302 --rpm 5000 --gear 3 -o temp/x.png
dotnet run --project tools/selftest
dotnet run --project tools/verify -- --exe src/ForzaOverlay.App/bin/Debug/net8.0-windows/ForzaFatFishHUD.exe --style neon --hold 30 -o temp/verify-neon
```

### ⚠️ 第 4 步的 `verify` 不能省

**「编译通过 + 出图看着对 + 单测绿」不等于做完。** 2026-12-01 做东京霓虹时就漏了这一条：
只用 `snapshot` 出了 10 版图，一次 verify 都没跑。

`snapshot` 每张图**新建场景、只渲染一帧**，测不出：

- **每帧绘制调用密度**（东京霓虹每帧约 150 次 `FillRectangle`：73 条扫描线 + 26 栋楼 + 窗光）
- **工作集是否抬到一档就不回落**（AGENTS §14 那条）
- **句柄是否只增不减**

而这三样恰好是「本地看着没问题、玩两小时开始卡」的典型来源。

**新样式要跑 verify 必须先加样式支持**：`tools/verify/VerifyScenarios.cs` 里每个样式有独立用例集，
不是自动就有。漏了这步就会产生「verify 不支持新样式 → 那就不跑了吧」的错觉。

### ⚠️ verify 报「通过」不等于性能合格

`verify` 的结论只判**有没有泄漏**，**不判性能水平**。
东京霓虹 draw 2.05ms 和 Rally King 0.84ms 在报告里都写「通过」，从结论看不出差别。

**每次改绘制 / 新增仪表，都要从 `app-work/logs/perf/*.csv` 把性能数字读出来写进报告：**

| 列 | 含义 |
|---|---|
| `11` | CPU 百分比（面板上显示的就是它） |
| `12` | GPU 百分比 |
| `8` | `draw_p99` 绘制耗时（ms） |
| `14` | 显存 MB |
| `15` | 工作集 MB |
| `17` | 句柄数 |
| `21` | `alloc_kb` 每秒分配 |

**看 draw 的均值 + p50 + p95**：均值会被启动首帧的离群点拉高，**p50 才代表日常手感**。

参考值（2026-12-02 实测，RX 6750 GRE / 12 核 / 60Hz / 30s）：

| 样式 | CPU 均 | GPU 均 | draw 均 | draw p50 | 显存 |
|---|---|---|---|---|---|
| `rally` | 0.66% | 0.88% | 0.84ms | **0.90** | 38MB |
| `ring` | 1.05% | 0.83% | 0.94ms | **0.80** | 45MB |
| `driftchain` | 1.08% | 0.77% | 1.12ms | **0.90** | 45MB |
| `neon` | 1.27% | 1.06% | 2.05ms | **1.90** | 46MB |

> 这是**同一台机器上的相对参照**，换硬件绝对值会整体平移。
> 拿它判断的是**新仪表相对现有样式的倍率**，不是「超过 X ms 就算失败」。
> 新仪表 draw p50 超过最快样式 3 倍时，报告里必须写清原因（设计密度？图元多？还是实现有浪费？）。

### layout_solve.py 的几个要点

- **`--self-check` 先跑**：它用 `HudLayoutDefaults.cs` 里的真值验公式，
  与代码注释记的实测下边缘对照（漂移锁链 0.9687 vs 注释 0.969）→ 3/3 吻合才算可信
- **默认只按 16:9 适配**（用户 2026-12-01 拍板）。带鱼屏/超宽标「超界(非目标)」但**不判失败** ——
  让工具因为 21:9 退出码 1 会把正常参数误判成错误。要兼顾时加 `--extreme`
- **会列同类模块参照**：`peer_reference()` 找出基准尺寸最接近的现有模块，给出它们的 WR / Y。
  这一步是必需的 —— 实测做东京霓虹时同一个 WR 手算了 3 次（0.62 → 0.36 → 0.25），
  全都越界，原因是方表盘与长条表的「基准高/基准宽」不同，代进同一个公式差好几倍。
  同类模块的 WR 查一眼就对了
- **护栏同时给两个上限**：「Y 固定时 WR 上限」和「WR 固定时 Y 上限」，越界立刻标红

### 现状基线（2026-12-01 实测，供对照）

2026-12-01 实测**当时 8 个模块**：16:9 下 **0 个越界**，21:9 下 **7/8 越界**，32:9 下 **8/8 越界**。
现在 `HudModuleCatalog.Modules` 共 **16 条**（13 种仪表 + 轮胎与悬挂 + HUD 资源占用 + 换挡提示）；
16:9 由 `tools/selftest/LayoutBoundsTests` 反射遍历全部 `*Default()` 自动守着（右 / 下边缘 ≤ 1.0），
21:9 与 32:9 不再重测 —— 全项目按 16:9 调，这符合用户拍板的策略，不是缺陷。

---

## 完整链路（A 路线：离屏）

```
C# 绘制代码
     │
     ▼  snapshot （本项目专属，C#）
  渲染 PNG
     │
     ├── measure.py   量几何（数齿 / 找分界 / 定位小表）
     ├── colors.py    取色（验证三色制）
     ├── diff.py      找差异（改前 vs 改后）
     ├── crop.py      放大看细节
     ├── extract.py   抠图
     ├── trace.py     位图 → SVG path
     └── render.py    渲染 HTML 原型（需完全权限）
```

## 一句话上手（B 路线：真机验证）

```bash
# 看某个仪表做完后的实际样子 + 资源趋势
dotnet run --project tools/verify -- \
    --exe src/ForzaOverlay.App/bin/Debug/net8.0-windows/ForzaFatFishHUD.exe \
    --style ring --hold 40 -o temp/verify-ring
```

输出：9~10 张截图 + `report.md`（含每个用例的结果与资源斜率）。

**不需要开游戏** —— 工具自己伪造一个标题含 `Forza Horizon 6` 的窗口，HUD 就会认为游戏在运行。

### ⚠️ 跑之前必须关掉桌宠和其他置顶窗口

`tools/verify` 靠 `AttachThreadInput` + `SetForegroundWindow` 抢前台，
而 HUD 的显隐判定要求「游戏窗口在前台」。

**Windows 有前台锁定**：如果桌宠、悬浮窗之类的置顶窗口占着前台，
`SetForegroundWindow` 会**直接返回 False**，抢不到，HUD 一直不显示。
实测表现是日志里只有「GPU HUD 隐藏」、没有「显示」，工具会明确报
`HUD 始终未进入显示状态（抢前台失败），本次结果不可信` 并退出码 1 —— **不会假装通过**。

跑之前关掉：**DSH 桌宠**、其他悬浮窗、可能抢焦点的录屏/截图工具。

## 一句话上手（A 路线：离屏）

```bash
# 1. 出图（1:1 按基准尺寸，不缩放）
dotnet run --project tools/snapshot --style altezza --width 1054 --height 722 -o temp/snapshots/a.png

# 2. 看图
#    直接把 PNG 读进来目视

# 3. 量图
python tools/measure.py arc temp/snapshots/a.png --cx 692.7 --cy 360.7 \
       --ref-r 354.2 --r0 0.68 --r1 0.745 --percentile 70
```

## 需要什么

**全部用 DSH 自带的 Python 跑**，本机不需要另装 Python：

```
C:\Users\ZC\.dsh\dsh-runtimes\dsh-primary-runtime\dependencies\python\python.exe
```

PATH 里那个 `WindowsApps\python.exe` 是商店占位符，**不能用**。

| 脚本 | 权限 |
|---|---|
| `measure.py` `colors.py` `diff.py` `crop.py` `extract.py` `trace.py` | `workspace-write` 即可 |
| `render.py` | **需要完全权限**（要起浏览器，命名管道会被拦） |
| `snapshot`（C#） | `workspace-write` 即可，但要能跑 `dotnet run` |

`render.py` 报 `platform_channel.cc: 拒绝访问` 就是权限不够，直接告诉用户开完全权限，不要换方式硬闯。

---

## ⚠️ 本项目最大的坑：HUD 是透明背景

**任何图像分析之前必须先处理 alpha**，否则结果全是错的。这不是预防性提醒，`measure.py` 的 `lum<70` 掩膜会把整片透明区判成「深色前景」，数齿、找小表直接失效。

两个办法：

1. **交给脚本处理**（推荐）：所有脚本都支持 `--flatten '#000000'`，默认就是黑底合成
2. **看图时不必处理**：`read_image` 之类能正确显示透明图

```bash
# 默认：透明区按黑色算
python tools/colors.py a.png --top 6

# 换成白底，看清哪些是「透明」
python tools/colors.py a.png --top 6 --flatten '#FFFFFF'

# 输入本身是预乘 alpha 时才要这个（快照工具输出的是直通，不需要）
python tools/colors.py a.png --premultiplied
```

**不要靠猜判断是否预乘。** 暗色图（RGB 全部小于 alpha）会被启发式误判成预乘，导致颜色偏亮。需要时显式给开关。

---

## snapshot —— 离屏快照（本项目专属）

```bash
dotnet run --project tools/snapshot --style <altezza|nfs19|ring|driftchain|neon|rally|touge|timeattack|gridarray> -o <输出.png> [参数]
```

**工程约束**：独立 csproj、**不进 `.sln`**，主程序的编译与发布完全不受影响。
它靠 `InternalsVisibleTo("snapshot")` 访问 `AltezzaScene` / `Nfs19Scene` / `RingScene` / `DriftChainScene`
等 internal 类 —— **不要把场景类改成 public 来图省事**。
经典 / GHOST / SHIFT TREE 的绘制写在 `HudScene` 内部、依赖 `AppServices`，暂未接入。

### 为什么视口等于画布

`scale = WidthRatio × 视口宽 / 基准宽`。如果视口比画布大，面板会被放大并裁切。
snapshot 把**视口设成和输出画布一致**，于是 `WidthRatio=1` 时 `scale` 恰好为 1，
**输出图像的像素坐标就是设计坐标**，量出来的数可以直接对回 C# 常量。

### 参数

| 参数 | 说明 | 默认 |
|---|---|---|
| `--style` | `altezza` / `nfs19` / `ring` / `driftchain` / `neon` / `rally` / `touge` / `timeattack` / `gridarray` | `altezza` |
| `--preset` | `extremes`：一次渲染 8 个边界用例 | 无 |
| `-o, --output` | 输出 PNG | 必填 |
| `--width` / `--height` | 输出尺寸 | 1100 × 760 |
| `--rpm` | 当前转速 | 6500 |
| `--max-rpm` | 最大转速 | 8000 |
| `--speed` | 时速（km/h） | 200 |
| `--gear` | 档位：-1=R、0=N、1~10、11=换挡中 | 4 |
| `--boost` | 增压 bar，可负；`none` 表示不指定 | 1.2 |
| `--throttle` / `--brake` | 0–255 | 200 / 0 |
| `--torque` / `--power` | 扭矩 N·m / 功率瓦特；**验 4 位数边界时用**（如 `--torque 1250`） | 480 / 320000 |
| `--repeat` | 连渲 N 次逐字节比对，自检出图是否确定；不一致时**退出码 3** | 1（关闭） |

数据全部是**确定值**，不用随机数或正弦动画。

⚠️ **但「同一个命令永远出同一张图」这句话是错的**（2026-12-09 实测修正）：

`nfs19` 同参数连渲会以**约一半的概率**产出两种结果，逐像素只差 **1 个像素、最大通道差 1**，
坐标固定在 `(147, 321)` 的绿色通道（81 ↔ 82）。该点位于红色指针的**大面渐变填充内部**，
不是抗锯齿边缘 —— 是 `ID2D1LinearGradientBrush` 的求值误差，属驱动层面，代码里没有任何随机源
（`Nfs19Scene` 全文不含 `Random` / `TickCount`）。其余 8 款连渲 6 次全部完全一致。

**所以复跑快照比对前，先跑一次 `--repeat`**：

```bash
# 这个样式出图确定吗？连渲 8 次
dotnet run --project tools/snapshot --style nfs19 --width 640 --height 479 -o temp/n.png --repeat 8
```

- 退出码 `0` +「8/8 完全一致」→ 可以逐字节比
- 退出码 `3` +「出现 N 种不同输出」→ **不要逐字节比**，改用 `tools/judge.py`（它自带容差）；
  工具会把每个变体出现几次、与首帧差几像素、最大通道差多少都打出来

### 常用场景

```bash
# 基准尺寸 1:1，用来量几何
dotnet run --project tools/snapshot --style altezza --width 1054 --height 722 -o a.png

# 10 档 + 高速：验证档位双格与指针爆表
dotnet run --project tools/snapshot --style altezza --rpm 7800 --speed 500 --gear 10 -o fast.png

# 负压（进气真空）：验证增压小表归零策略
dotnet run --project tools/snapshot --style altezza --boost -0.4 -o vac.png

# 边界批量：一次跑 8 个极端用例（速度 0/999、档位 R/10、增压 ±3、转速 0/满）
dotnet run --project tools/snapshot --preset extremes --style ring --width 312 --height 330
```

改完绘制代码先跑一遍 `--preset extremes`，比逐个手敲参数快，也不会漏掉边界。

---

## verify —— 真机验证（不需要游戏）

改完仪表后，除了「几何对不对」，还要确认两件事：**装进真程序能画出来吗**、**吃多少资源**。
`verify` 就是干这个的 —— 它启动**真实的 `ForzaFatFishHUD.exe`**，喂确定的遥测，
截屏并采样资源。

### 它怎么让 HUD 显示

HUD 的显示判定（`HudVisibilityRules`）要求：遥测开关开 + 识别到游戏窗口 + 窗口在前台
+ 驾驶状态或「始终显示」+ 时速门槛。其中「识别游戏」这一条很宽松 ——
`GameProcessMonitor` 只看**窗口标题去掉空格后是否含 `ForzaHorizon6`**。

所以 `verify` 做了三件事：

1. 起一个 WinForms 窗口，标题设成 `Forza Horizon 6`
2. 写一份 `config.json`（`AlwaysShowHud=true` + 指定 `InstrumentStyle`）
3. 用 `AttachThreadInput` + `SetForegroundWindow` 把它抢成前台

### 参数

| 参数 | 说明 | 默认 |
|---|---|---|
| `--exe` | 被测程序路径 | 本工具目录下的 `ForzaFatFishHUD.exe` |
| `--style` | 12 种仪表样式：`classic` / `festival` / `shifttree` / `nfs19` / `altezza` / `ring` / `driftchain` / `neon` / `rally` / `touge` / `timeattack` / `gridarray` | `altezza` |
| `-o, --out-dir` | 截图与 `report.md` 的输出目录 | `temp/verify` |
| `--hold` | 外观用例之后的额外采样秒数（**不足 30 秒会自动提升到 30**） | 60 |
| `--sample-ms` | 采样间隔 | 1000 |
| `--warmup` | 启动后预热毫秒 | 3000 |
| `--port` | 遥测端口 | 23333 |
| `--keyviz` | 同时开启「按键可视化」模块（`ShowKeyVizPanel=true`），并追加 `keyviz-pressed` / `keyviz-steer-left` 两个用例 | 关 |
| `--keyviz-style` | 按键可视化样式：`neon` / `nailong` / `bigfish` / `retro` / `warmgray` / `rose` / `apricot`（隐含 `--keyviz`） | `neon` |
| `--refresh` | HUD 刷新率档位：`0` = 30 FPS、`1` = 60 FPS、`2` = 以游戏发包为准 | `0` |

### 用例

每种样式都跑一组公共边界用例，再追加该样式特有的：

| 用例 | 内容 |
|---|---|
| `cruise` | 常规巡航 |
| `full-rpm` | 满表 + 10 档 + 320 km/h |
| `zero` | 转速 0 / 时速 0 / 1 档 |
| `gear-11` | **换挡中（档位 11）** ← 这个项目摔最多的坑，**两步**：先 9 再 11，期望显示 9 |
| `reverse` | 倒挡 |
| `menu-maxrpm-zero` | **菜单态（量程 0）**，**两步**：先 9500 再 0，期望量程仍是 0~10 |
| `vacuum` | 负增压（进气真空），只给有增压表的样式 |
| `hot-tires` | 轮胎过热 + 打滑 |

单表盘（ring / driftchain / neon / rally / touge / timeattack / gridarray）额外跑 `redline` / `over-redline`；
shifttree 跑 `leds`；nfs19 跑 `boost-gauge` / `boost-over`；altezza 跑 `three-gauges`。
neon 额外跑 `backdrop-busy`（盘内背景满载，绘制密度最高工况）；
rally 与 touge 额外跑 `boost-vacuum` / `boost-positive`（指针式增压小表的真空段与正压段）。
加 `--keyviz` 时再追加 `keyviz-pressed`（离合/手刹/油门/刹车/右转全亮）与 `keyviz-steer-left`（左转灯亮）。

### 两个「两步走」的用例

`gear-11` 和 `menu-maxrpm-zero` 都**依赖上一帧状态**，单帧发目标值测不出任何东西：

- **`gear-11`**：所有绘制路径收到 11 都返回上一档，单帧只会读到初值 `"N"`。
  先预热 9 档 → 再发 11 → 期望图上显示 **9**。
- **`menu-maxrpm-zero`**：预热值**必须不是 8000**（兜底值恰好也是 8000，
  那样「沿用」与「兜底」画出来一样）。用 9500：沿用时量程 0~10，兜底时是 0~8，一眼可辨。

实现是 `VerifyScenario.Warmup` 字段，`Program.cs` 先发预热帧再发目标帧。

### ⚠️ 红区校准在这个工具里是关掉的

`verify` 写的 `config.json` 里 `EnableRedlineCalibration: false`。
开着的话红区是学习出来的、会在用例间累积变化，导致**输入没变而颜色变了** ——
实测加一个 9 档 7200 转的预热帧就把 `classic` 的转速条从黄画成青。
外观基准必须是确定值才能当回归基线；红区逻辑由单测覆盖。

### 资源判据（注意别用反）

| 指标 | 报警条件 |
|---|---|
| 句柄数 | 斜率 > 5 **且** 首尾差 > 30 |
| 线程数 | 斜率 > 2 **且** 首尾差 > 2 |
| 私有字节 | > 1 MB/分钟 |
| 托管堆 | **只作提示，不判定失败** |

**为什么信号要「斜率 + 首尾差」双条件**：实测 HUD 句柄在 1936~1949 之间来回抖，
最小二乘拟合出来的斜率随机落在 +8~+18 个/分钟，看着像泄漏，但首尾差几乎为零。
真正的句柄泄漏（历史上 +171 个那次）是**单调爬升**。

**为什么托管堆不算失败**：`GC.GetTotalMemory(false)` 不强制回收，两次 GC 之间堆必然单调涨。
实测 2.25 分钟采样里堆 +2380 KB/分钟、Gen2 回收 0 次，但工作集/私有字节/句柄/线程**全在降**
—— 那是「GC 还没到触发点」，不是泄漏。真正的托管泄漏一定把私有字节推上去。

> 这一条是把 AGENTS §12「只有 `alloc_kb` 能看见 Gen0 垃圾」**用对了方向**：
> 那条讲的是「别只看工作集」，不是「堆涨就是泄漏」。

### 已知做不到的

| 做不到 | 原因 |
|---|---|
| 热键 / 权限 / UIPI | 与完整性令牌相关，仍需真人 |
| 多显示器 DPI 缩放 | 只抓主屏 |
| 真实遥测时序 | 发的是 60Hz 定值，不是游戏实际波形 |
| 无需人配合 | **抢前台要求运行期间无人操作键鼠** |

### 它不会污染你的数据

`verify` 把程序**复制到输出目录下的 `app-work/`** 再启动，并写独立的 `config.json`。
所以你真实的 `config/`、`data/shift-learning.json`、`logs/` 都不会被动。
跑完直接把输出目录删掉即可。

## verify 的基准图

`tools/verify/baseline/` 存着 12 种仪表样式 + 7 种按键可视化样式 × 各用例的**裁剪图**
（只留 HUD 视口），共 127 张。判定线 `tools/judge.py` 直接读它做对比。

按键可视化样式在 baseline 下各占一个目录 `keyviz-<样式>/`（`neon` / `warmgray` / `rose` /
`apricot` / `nailong` / `bigfish` / `retro`），每个 2 张：`touge-keyviz-pressed.png` 与
`touge-keyviz-steer-left.png`。目录名不叫 `touge` 是因为 7 个按键样式共用 touge 仪表，
同名文件会互相覆盖，也会让不开按键的普通 touge 验证被判「缺失」。判定命令：

```bash
python tools/judge.py temp/verify-keyviz-warmgray --style keyviz-warmgray
```

> ⚠️ **喂给 `make_baseline.py` 的目录只能装当前要重拍的那个样式**（`<根>/<样式名>/*.png`）。
> 实测踩过：把 `temp/verify-all` 整个喂进去，里面躺着的 8 个样式历史截图会被一起重拍，
> 而那批图可能来自旧代码版本 —— 基线就这么被悄悄改掉了。只喂一个样式的临时目录。

> ⚠️ **`make_baseline.py` 要求输入目录是 `<根>/<样式名>/*.png` 的层级**，
> 而 `verify -o` 直接把图写在输出根目录下。所以要先把截图整理进一个样式子目录再跑，
> 否则会「裁剪 0 张」静默成功。另外别把 `app-work/`（verify 的临时工作目录）一起拷进去 ——
> 它会被当成一个名叫 `app-work` 的样式建出空目录。

```bash
# 从一次完整运行的截图重新生成基准
python tools/verify/make_baseline.py temp/verify-all tools/verify/baseline
```

**只在「有意的视觉变化」时才更新基准** —— 判定线报警时先看差异是什么，
不是你想要的改动那就是 bug，不要改基准去迁就它。详见 `tools/verify/baseline/README.md`。

---

## selftest —— 纯逻辑单元自检（示例：ShiftPointLearner）

```bash
dotnet run --project tools/selftest
# 通过：87/87，exit 0；有失败：逐条列出期望与实际，exit 1
```

跑的是 **不依赖绘制和 GPU 的纯逻辑**。当前有四组：`ShiftPointLearner`（67 条）、
配置升级兼容（13 条）、布局边界（2 条，反射遍历全部 `*Default()` 断言 16:9 下不越界）、
下载源解析（5 条 · C4：代理前缀归一化 / 候选构造 / `digest` 解析）。
它**不启动程序、不碰游戏、不碰 `app-work/`**，只要一个临时工作目录。

### 为什么不用 `dotnet test`

`dotnet test` 要求独立的测试程序集 + 三个 NuGet 包
（`xunit` / `Microsoft.NET.Test.Sdk` / `xunit.runner.visualstudio`）。
**本项目除 Vortice / NHotkey 外零 NuGet 依赖**，为几条纯函数断言引入测试框架不划算。
这里自造 runner（`Harness.cs`，约 80 行），与 `judge.py --self-check` 同一个路数：
自造断言 + exit code 判定。

### 为什么只引 Core，不引 App

`ShiftPointLearner` 是 `ForzaOverlay.Core` 的**公开类型**，单测不需要 WPF / Vortice。
实测全量重建：

| 引用链 | 耗时 |
|---|---|
| 只引 Core | **1.3 秒** |
| 走 `tools/snapshot` 那条（连带 App + WPF + Vortice） | 2.3 秒 |

开发循环一天编译几十次，这个差值是白捡的。**不要把 App 加进它的 ProjectReference。**

### 脏数据怎么注入

**不需要 `InternalsVisibleTo`**。`ShiftPointLearner` 构造时 `Load()` 会读
`<storageDirectory>/shift-learning.json` 并反序列化成内部 profile，
所以直接手写一份 json 就能复现「存量脏值落盘后再读回」——
那正是线上真实故障的路径，比改 internal 字段更贴近现场。
键的拼法见 `BuildKey`：`CarOrdinal|CarClass|CarPerformanceIndex|round(EngineMaxRpm)|DrivetrainType|NumCylinders`。

### 临时目录不要用 `%TEMP%`

沙箱对 `%TEMP%` 是只读的，用 `Path.GetTempPath()` 会让**全部用例**以
`UnauthorizedAccessException` 失败（实测 16/16 全红）。也**不要用仓库的 `temp/`**
（那是用户的备份区兼素材区）。现在落在 `AppContext.BaseDirectory/work`，跟着 bin 走。

### 变异测试：断言必须能真的变红

写完用例后我用「故意改坏源码」验过一遍，6 个变异全部被抓：

| 改动 | 结果 |
|---|---|
| `RedlineWidthFactorHigh` 1.7 → 2.0 | 1 条失败 |
| `RedlineWidthFactorLow` 1.9 → 1.5 | 1 条失败 |
| `LowCutRatioThreshold` 0.88 → 0.99 | 1 条失败 |
| `WarnFactor` 0.93 → 0.90 | 1 条失败 |
| `CutSaturationRatio` 0.99 → 1.01 | 3 条失败 |
| `Median` 偶数条改回 `values[len/2]` | 2 条失败 |

改完记得**还原并复跑**（源码 SHA256 比对确认逐字节一致）。

### 已知缺陷（已修，留档）

`HasLearnedCut` 曾经只看 `CutRpm > 0`，**没套 `CutSaturationRatio` 饱和过滤**，
而 `GetCutInfo` 套了 —— car 1124 那种 7960 的脏值，两个公开 API 给出相反答案。
**2026-12-01 已修**：`HasLearnedCut` 改为直接返回 `ResolveCut(packet).CutAdopted`，所有入口共用同一套仲裁与饱和过滤。
现有两条用例守着它（饱和脏值 + 干净值，两个方向都验一致性）。
把它改回直接读 `profile.CutRpm` 会立刻变红 —— 已实测。

---

## judge.py —— 判定线

把截图和基准比出「通过 / 失败」，并指出差在哪一格、哪个颜色。exit code 0 = 全过。

```bash
# 判定一次完整运行的输出（直接吃 verify 的原始目录，不用先裁剪）
python tools/judge.py temp/verify-all

# 只判某个样式
python tools/judge.py temp/verify-all --style ring

# 基准自检：拿基准跟自己比，应该 127/127 全过
python tools/judge.py --self-check

# 换容差档位 / 留一份 JSON
python tools/judge.py temp/verify-all --tolerance loose --json temp/judge.json
```

### 三条判据（都不是像素差率）

| 判据 | 抓什么 | default 容差 |
|---|---|---|
| **主色集合** | 颜色被改错（红区变绿、该亮的不亮） | LAB 距离 dE ≤ 30 |
| **墨迹包围盒** | 元件整体缩放、错位 | 宽高各 ±10px |
| **亮像素 + 16×16 分区** | 某一块没画出来 / 多画了东西 | 单格墨迹占比 ±0.05 |

### 为什么不用像素差率

实测跨运行噪声是**低幅度、大面积**：`ring-gear-11` 两次跑有 7130 个像素差，但最大幅度只有 16
（呼吸辉光的相位差）；打滑红闪的相位差（`hot-tires` 用例）也是低幅度、大面积。
真正改错配色则是**小面积、高幅度**：167 个像素、幅度 255。
按差率判会把噪声算成失败、把改色算成通过 —— 方向正好相反。

### 为什么不用全局质心

呼吸辉光跨过 `lum>40` 阈值时墨迹会整块进出，**全局质心能漂 137px**，
而且没有哪个单一阈值能救回来（`ring-gear-11` 在 thr=40 稳、`ring-hot-tires` 却在 thr=40 稳、
thr=96 漂 137px）。改成分格统计后，同样的噪声只差 **0.048**，而真实用例差异是 **0.16~0.28**，
差了 3~5 倍，这才是有区分度的判据。

### 容差档位怎么选

实测三档在真实跨运行截图上的表现：

| 档位 | ring | 适用 |
|---|---|---|
| `strict` | **3 张误报** | 只在同一次运行内比较时用 |
| `default` | 0 失败 | **日常用这个** |
| `loose` | 0 失败 | 换了显卡驱动 / 系统字体后过渡用 |

`strict` 会把呼吸辉光和红闪的正常相位差判成失败 —— 这就是为什么默认不用它。

### 语义边界

基准记录的是「当前代码长什么样」，**不是「正确应该长什么样」**。
所以 judge 是**回归检测**（和上次比变了吗），不是**正确性验证**（画对了吗）。
正确性只能靠 `measure.py` 量几何对回设计值。两件事不能混。

---

## measure.py —— 量图

四个子命令，输出统一 JSON。

```bash
# 按半径做圆周统计：找银盘 / 齿环 / 数字环的分界
python tools/measure.py radial 图.png --cx 313.5 --cy 319 --ref-r 211.2 --r0 0.9 --r1 1.4

# 单条射线逐像素：定精确的径向分界点
python tools/measure.py ray 图.png --cx 313.5 --cy 319 --ref-r 211.2 --angle 45 --r0 0.95 --r1 1.15

# 角向数齿 / 量刻度节拍
python tools/measure.py arc 图.png --cx 313.5 --cy 319 --ref-r 211.2 --r0 1.045 --r1 1.058 --sweep 9

# 连通域：找小表、数字块、圆点
python tools/measure.py blobs 图.png --ref-r 211.2 --mask "lum<70" --min-area 3000
```

### 三个关键约定

**`--ref-r` 基本必填。** 所有径向结果同时给 `r_px` 和 `r_rel`（= px / ref-r）。
本项目有多个基准（转速表 R=272、速度表 R=354.2、小表 R=84.8），**混用会造成严重错误**。
统一在 `--ref-r` 里声明基准，输出就带上了 `rel`，不用心算。

**掩膜是迷你 DSL。** `--mask "lum>150,warm>20,sat<100"`，逗号分隔、全部同时满足。
可用通道：`lum` / `sat` / `warm` / `r` / `g` / `b`。注意 `blobs` 支持 `--mask`，`arc` **不支持**。

**`arc` 的阈值要按图调。** 默认 `--percentile 50` 在暗盘上会严重欠检（实测只得 1 颗）。
咬地鲨齿环实测最佳值是 **`--percentile 70`**，得 89 颗（实际 90，漏 1 属正常）。

### 三表要分别传圆心

一张图里有多个圆心，`measure.py` 一次只能给一个，所以要跑多次。
咬地鲨在**基准尺寸 1054×722** 下的圆心（= 设计坐标 − `ContentShift(-194.1, 0.7)`）：

| 表 | 圆心 | ref-r | 依据 |
|---|---|---|---|
| 转速表 | (277.0, 413.6) | 272 | 设计值推导 |
| 速度表 | (692.7, 360.7) | 354.2 | 设计值推导 |
| BOOST 小表 | (695.9, 221.8) | 84.8 | 设计值推导（**用 blobs 实测会被指针干扰，偏 9px**） |
| 电压小表 | (833.6, 358.8) | 84.8 | ✅ blobs 实测 (833, 358.5)，误差 <1px |
| 水温小表 | (695.5, 496.9) | 84.8 | ✅ blobs 实测 (695, 496.5)，误差 <1px |

电压与水温两个小表的实测值与推导值吻合到 1px 以内，
**这同时验证了 `ContentShift` 平移计算是正确的**。

> 用 `blobs` 反推圆心只在不被指针遮挡时可靠：BOOST 表有指针穿过，
> 连通域被切断，质心会偏；水温表的指针也在，但因为遮挡位置对称、偏差很小。
> **要精确圆心，以设计值为准，不要用 blobs 反推。**

## colors.py —— 取色

```bash
# 区域主色（带占比）
python tools/colors.py 图.png --region 300,200,400,300 --top 8

# 验证已知色值对不对
python tools/colors.py 图.png --candidates "#EBD2B2,#D5AD4A,#D91A24" --ignore-dark 60
```

`--candidates` 报告每个候选色的命中像素数。**实测咬地鲨三色全部精确命中**：
奶油白 16548 px、金色 7366 px、红色 5760 px（1054×722 基准图）。

`--ignore-dark 40` 用来滤掉黑背景，否则背景会淹没调色板。

## diff.py —— 找差异

```bash
python tools/diff.py 改前.png 改后.png --grid 8 --top 10
python tools/diff.py a.png b.png --heatmap 差异.png
```

输出**定位**（网格坐标 + 差异框），不是评分。
看框在哪，别追分数。

## crop.py —— 裁剪拼接

比单张裁剪好用的是**多块拼一张图**，带坐标标注。

```bash
# 单块放大
python tools/crop.py 图.png --region 114,310,263,332 --scale 4 -o 字标.png

# 一次切多块，2x2 拼接 + 标注坐标（看多个小表首选）
python tools/crop.py 图.png --region 230,110,400,290 --region 350,240,520,410 \
                         --scale 2 --grid 2x2 --label -o 四表.png

# 以某点为圆心的方窗
python tools/crop.py 图.png --around 692.7,360.7 --size 200 --scale 2 -o 中心.png
```

`--resample nearest` 可以看原始像素（放大不插值），用于判断抗锯齿。

## extract.py —— 抠图

```bash
python tools/extract.py 图.png --region 114,310,263,332 --auto-bg --tolerance 45 --largest -o 字标.png
```

- `--auto-bg`：四边中位色当背景，通常不用再调
- `--largest`：只留最大连通块，去掉零碎噪点
- `--feather 1`：边缘羽化；要硬边给 0

## trace.py —— 描图

位图 → SVG path。

```bash
python tools/trace.py 参考图.png --region 114,310,263,332 --scale 6 --threshold 88 -o 字标.svg
```

- `--scale 6`：原图太小时先 LANCZOS 放大，边缘更干净
- `--eps 0.9`：RDP 容差，单位是放大后的像素
- **`fill-rule: evenodd` 必须保留**，否则字母内部镂空会被填死

## render.py —— 渲染 HTML

```bash
python tools/render.py page.html --shot out.png --width 1440 --height 720
python tools/render.py page.html --svg out.svg --svg-id cluster --wait 2500
```

用于渲染设计稿 HTML 做对照。**ForzaOverlay 本身是 C# 绘制，不走这条**。

---

## 已知局限

- `arc` 数齿会漏检 1–3 个（齿尖抗锯齿会让最细处断档）。咬地鲨实测 89/90。
  **要精确数齿，用生成的 C# 源码数，不要从截图数。**
- `blobs` 用纯 Python 走栈，大区域会慢；加 `--region` 限定范围。
- snapshot 支持 `altezza` / `nfs19` / `ring` / `driftchain` / `neon` / `rally` / `touge` / `timeattack` / `gridarray` 九种样式；经典 / GHOST / SHIFT TREE 的绘制代码写在 `HudScene` 内部、依赖 `AppServices.CurrentSettings`，暂未接入。

## 两条测量原则

- **配色用主色分析（`colors.py`），不要用像素差率** —— 3px 的色差在整体差异率里占比极低，
  但视觉上很刺眼，看差率永远看不出配色错了。
- **比对前两张图必须尺寸一致**，否则会被 scaled 或差异率虚高，没有参考价值。

另外量文字墨迹时：彩色元素（红指针、金刻度）会被亮度阈值算进墨迹，造成「文字被拉宽」的假象；
按颜色通道过滤（如 `r>150 & g>110 & b>60`）或先排除红色，测量窗口也要给足余量。

## 与 design 项目的关系

这套工具来自 `D:\workspace\design\_tools`。本项目复制后做了三处改动：

1. 删掉 `validate-altezza.cjs`（校验的是 design 项目的 HTML，路径跨项目）
2. 删掉 `trace-lexus.py`（与 `trace.py` 重复，源图在 design 项目）
3. **新增 `imgload.py`**：统一处理透明背景合成，四个脚本共用

**design 项目里那份保持原样，不要反向同步**，两边的需求不同。
