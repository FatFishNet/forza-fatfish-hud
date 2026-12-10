# 开发流程（按改动类型分流）

> 本文件是**主干流程**。具体工具用法见 `tools/README.md`；各类坑见同目录其他 lessons。
> 核心原则：**不是所有改动都要跑全套工具，但该跑的不能省。**

---

## 先问三个问题，决定走哪条路

1. 我改的是**画面**（看不出对不对）还是**逻辑**（能写成断言）？
2. 我改的是**新仪表**还是**已有仪表**？
3. 我改的東西**有没有基线**可以对比？

答案决定下表选哪一行。

---

## 分流表

> **红线前置**：不管下表选哪一行，只要动了内容（哪怕只改一个标点），都必须先跑
> `pwsh -NoProfile -File .\tools\watch-selftest.ps1` —— 它编译 `sln` 并跑整套 `selftest`（约 59~63 秒）。
> 下表列的是**额外**要跑的工具。

| 改动类型 | 必跑 | 可跳过 |
|---|---|---|
| **新增仪表**（从未有过） | `design_extract` → `render.py --shot` + 反向量图 → `layout_solve.py` → 写码 → `snapshot` → **`verify`（含性能对照）** → `selftest` → `judge` → 补基线 | — |
| **改单个 `XxxScene.cs`**（只影响那一个样式） | `snapshot` 出新图对比 → **`verify --style <该样式>`** → `judge`**只判该样式** | 其它样式的 verify / judge |
| **改共享渲染文件**（`HudScene` / `HudShared` / `ShiftTreePanel` / `GhostPanel`） | 同上 + **`judge` 必须全样式判一遍** | 无 |
| **只改纯逻辑**（Learner、解析、判定） | `selftest` + **变异验证** | 全部图像工具 |
| **改配置/枚举/迁移** | `selftest`（配置兼容那组）+ 编译 | 全部图像工具、verify |
| **改性能日志/诊断** | `verify` 长跑看 `alloc_kb` 列 | `judge`、`snapshot` |
| **改热键/权限/置顶** | **只编译**，交用户启动 | 一切需要起程序的工具 |
| **只改文档/注释** | 无额外工具（上面的 `watch-selftest` 照跑） | 全部 |

> **怎么判断改的是不是共享文件**：`Rendering/` 下以 `XxxScene.cs` 命名的是单个样式专属；
> `HudScene` / `HudShared` / `ShiftTreePanel` / `GhostPanel` 被所有样式共用。
> 拿不准就看有没有其它 `*Scene.cs` 引用它。
>
> 反过来也成立：**只改 `TokyoNeonScene.cs` 时，其它样式基线依然有效，不需要重拍** ——
> 实测 2026-12-01 补 neon 基线时，其余 8 个样式的渲染代码一个字都没动，基线原封未动继续可用。

---

## 三条不能省的

### ① `verify` 不能省（改绘制时）

`snapshot` 每张图新建场景、只渲一帧就结束，**测不出**：
每帧绘制调用密度（东京霓虹每帧约 150 次 `FillRectangle`）、工作集是否抬到一档就不回落、句柄是否只增不减。

#### ①-a 光看「通过」不够，必须把性能数字写进报告

`verify` 的结论只有「通过 / 未通过」，那只判**有没有泄漏**，**不判性能水平**。
东京霓虹 draw 2.05ms 和 Rally King 0.84ms 在报告里都写「通过」，从结论看不出差别。

**所以每次改绘制 / 新增仪表，必须从 `app-work/logs/perf/*.csv` 提取这三组数，写进交付报告：**

```powershell
# verify 输出目录下的 perf csv，60Hz / 30s / 54 采样
$f = Get-ChildItem '<verify输出目录>\app-work\logs\perf' -Filter *.csv |
     Sort-Object LastWriteTime -Descending | Select-Object -First 1
$rows = @(Get-Content $f.FullName | Where-Object { $_ -notmatch '^#' -and $_.Trim() -ne '' })
# 列：cpu=11  gpu=12  draw_p99=8  显存=14  工作集=15  句柄=17  alloc_kb=21
```

- **CPU 均值 / GPU 均值** —— 面板上显示的就是这两个
- **draw 的均值 + p50 + p95** —— 均值会被启动首帧的离群点拉高，**p50 才是日常手感**
- **显存均值**

**参考值（2026-12-02 实测，RX 6750 GRE / 12 核 / 60Hz / 30s / 同机同口径）：**

| 样式 | CPU 均 | GPU 均 | draw 均 | draw p50 | draw p95 | 显存 |
|---|---|---|---|---|---|---|
| `rally` | 0.66% | 0.88% | 0.84ms | **0.90** | 1.40 | 38MB |
| `ring` | 1.05% | 0.83% | 0.94ms | **0.80** | 2.30 | 45MB |
| `driftchain` | 1.08% | 0.77% | 1.12ms | **0.90** | 1.80 | 45MB |
| `neon` | 1.27% | 1.06% | 2.05ms | **1.90** | 2.30 | 46MB |

> ⚠️ **这些是「同一台机器上的相对参照」，不是绝对标准。** 换显卡 / 换 CPU 绝对值会整体平移，
> 所以拿它判断的是**新仪表相对现有样式的倍率**，不是「超过 X ms 就算失败」。
> 实测东京霓虹 draw p50 是 1.90，是 Rally King 的 2.1 倍 —— 那是它 220 个背景图元的
> 设计密度决定的，**合理但必须说明**，不能默默略过。

**判定口径**：新仪表 draw p50 若超过上表最快样式的 3 倍，报告里要写清原因
（设计密度高？图元多？还是实现有浪费？）。写不出来就说明还没查清。

### ② 变异验证不能省（写断言时）

**判断标准：改坏实现，用例必须红。** 做不到就说明测的不是它。
- 每条闸门**成对写**：该过的过、该拒的拒
- 阈值要**落在两个常量之间**才有区分度
- 变异**双向测**：改严 + 改松

### ③ 权限要在动工前要，不是跑到一半才要

做新仪表 / 改绘制前**一开始就问用户要完全权限**。因为这类任务必然要跑 `verify`（启动真实程序）。
措辞：先说清「要做什么验证、为什么需要启动程序、验完会给你什么数据」。

---

## 两个最容易漏的动作

### 改完绘制必须重建 snapshot

`snapshot` 用的是**它自己 `bin` 下的 `ForzaOverlay.App.dll`**。只重建 `.sln` 不重建 `tools/snapshot`，
出图**还是旧代码画的**。

- 要么 `dotnet build tools/snapshot`
- 要么别加 `--no-build`

实测：改 `DiscBaseAlpha` 1.0→0.7 后两张 PNG **字节数完全相同、逐像素 0 差异**，差点误判成「改动没生效」。

### 新样式必须先在 VerifyScenarios.cs 加用例集

`--style <新名>` 不是自动就有用例的，每个样式在 `VerifyScenarios.cs` 里独立定义。
漏了这步会误以为「没必要跑」。

### ⚠️ 新增仪表样式：UI 下拉要改三处（最容易漏且不报错）

**2026-12-02 做 Rally King 时漏了这一步**：枚举、绘制、Catalog、HudScene 全接好，
`verify` 11 用例全过，但用户打开设置**在下拉里找不到新样式**。

根因：下拉选项是 `SettingsWindow.xaml.cs` 里**硬编码的另一套映射**，
和 `HudInstrumentStyle` 枚举完全独立，**编译器不会检查两者是否同步**。

`App/Ui/SettingsWindow.xaml.cs` 三处缺一不可：

| 位置 | 漏了的后果 |
|---|---|
| `styleOptions` 数组追加显示名 | 下拉里看不到 |
| `SelectedIndex = ... switch` 加 `HudInstrumentStyle.Xxx => N` | 选了重开显示成「经典」 |
| `_settings.InstrumentStyle = ... switch` 加 `N => HudInstrumentStyle.Xxx` | 选了存不进去，重启就丢 |

**自检**：`styleOptions.Length` 必须等于「枚举最大值 + 1」，
且每个非零枚举值都同时出现在两个 switch 里。
完整自检脚本见 `docs/HUD模块开发说明.md` §5 第 ⑧ 节。

**别指望编译发现它** —— 两套映射各自合法，编译器只能看见各自内部的类型正确。

---

## 标准动作序列（改绘制时最常见的路径）

```powershell
# 0. 备份（改大文件前）
Copy-Item 'src\ForzaOverlay.App\Rendering\XxxScene.cs' 'temp\XxxScene.cs.bak' -Force

# 1. 改代码 → LSP 快检
#    lsp_diagnostics 零错误再往下走

# 2. 编译（必须重建 snapshot，不能只 build .sln）
$env:DOTNET_CLI_HOME = Join-Path $env:TEMP 'dsh-dotnet-home'
$env:NUGET_PACKAGES  = Join-Path $env:USERPROFILE '.nuget\packages'
dotnet build .\ForzaOverlay.sln -v minimal -m:1
dotnet build tools\snapshot\Snapshot.csproj -v minimal -m:1

# 3. 出图 + 量图
dotnet run --project tools\snapshot --no-build -- --style neon --width 302 --height 302 `
  --rpm 5000 --speed 101 --gear 3 -o temp\neon\out\cmp.png
#    量几何/配色：measure.py、colors.py、diff.py、crop.py

# 4. 真机验证（关掉桌宠和置顶窗口）
dotnet run --project tools\verify --no-build -- `
  --exe src\ForzaOverlay.App\bin\Debug\net8.0-windows\ForzaFatFishHUD.exe `
  --style neon --hold 30 -o temp\verify-neon

# 5. 【性能对照】从 perf csv 取 CPU/GPU/draw，跟参考值比（见「①-a」）
#    verify 的「通过」只代表没泄漏，不代表不快
$f = Get-ChildItem 'temp\verify-neon\app-work\logs\perf' -Filter *.csv |
     Sort-Object LastWriteTime -Descending | Select-Object -First 1
#    列：cpu=11 gpu=12 draw_p99=8 显存=14 工作集=15 句柄=17 alloc_kb=21

# 6. 外观回归（有基线时）
python tools\judge.py temp\verify-neon

# 7. 编译结果必须报「N 警告 M 错误」，0 警告是交付标准
```

---

## 工具速查：什么时候用哪个

| 工具 | 一句话 | 什么时候用 |
|---|---|---|
| `snapshot` | 离屏渲染出 PNG | 看几何、量尺寸、快速迭代 |
| `verify` | 起真程序 + 伪游戏窗口 + 截屏 + 资源采样 | **改绘制必跑**；测依赖状态机的行为 |
| `selftest` | 纯逻辑断言（只引 Core，1.3 秒） | 改算法、写新断言 |
| `judge` | 外观判定线（3 条判据，非像素差率） | 有基线后的回归 |
| `measure` | 圆周/射线/角向/连通域量图 | 需要精确数字而不是肉眼 |
| `colors` | 区域主色 + 占比 | 对配色，**不要用像素差率** |
| `diff` | 找两图差异 | 定位「哪里变了」 |
| `crop` | 裁剪放大 / 2x2 拼接 | 看多个小表、局部细节 |
| `extract` | 抠图 | 从设计稿取元素 |
| `trace` | 描图 | 从位图反推路径 |
| `render` | 渲染 HTML 原型出图 | **设计稿必须渲染后比对，不能只读源码** |
| `design_extract` | 从 HTML 抽几何常量 → C# 块 | 新设计稿第 1 步 |
| `layout_solve` | 反推基准/ContentShift/Y/WR + 越界检查 | 新设计稿第 3 步；`--self-check` 必跑 |
| `neon_probe` | 反向量盘几何 | 圆盘类设计稿 |

---

## 完成定义（四条线，缺一不算完）

| 线 | 工具 | 不做的后果 |
|---|---|---|
| 几何正确 | `snapshot` + 量图 | 画错位置/角度 |
| 资源与长跑 | **`verify`** | 每帧分配、工作集上涨、句柄泄漏全看不见 |
| **性能水平** | **`verify` 的 perf csv**（①-a） | 慢一倍也不知道；`verify` 只报「通过」 |
| 逻辑回归 | `selftest` | 改坏算法 |
| 外观回归 | `judge` | 悄悄改了别的样式 |

**「编译通过 + 出图看着对 + 单测绿」不等于做完。**

> **性能这条线是 2026-12-02 补的。** 起因：做完 Rally King 后用户问「有做性能测试吗」——
> `verify` 其实已经采了数据，但我只报了「通过/未通过」，没把 draw 0.84ms vs 东京霓虹 2.05ms
> 这个差异说出来。**数据一直在，缺的是把它读出来对照。**

---

## 收尾清单

- [ ] 编译结果报「N 警告 M 错误」，0 警告
- [ ] `.cs` 文件 `lsp_diagnostics` 零错误
- [ ] **新增仪表样式 → UI 下拉三处已改**（选项数组 / 加载映射 / 保存映射），选项数 = 枚举最大值+1
- [ ] **性能数字已从 perf csv 提取并写进报告**（CPU/GPU/draw p50，与参考值对照）
- [ ] 编码合规：`.cs`/`.md`/`.py` 一律 LF 无 BOM；`AGENTS.md` CRLF；`.ps1` 需 BOM
- [ ] 改布局/尺寸 → 同步更新 `docs/HUD模块开发说明.md` 的基准尺寸
- [ ] 新学到的坑 → 按模板写进对应 lessons 文件（六字段）
- [ ] 不删 `temp/` 里的东西

---

## ⚠️ 跑 verify 前必须确认真游戏已退出

**真游戏开着时跑 `verify`，结论完全不可信**（2026-12-02 踩过）。

游戏和 verify 抢同一个 UDP `23333`：HUD 监听该端口，谁先发包就算谁的。
游戏在跑时，截图收到的是**游戏真实状态**（实测 R 挡 / 0 km/h / 胎温 −18°C），
verify 精心构造的用例值全被盖掉。

更坑的是**它不报错** —— `verify` 依然打印「11 用例全 ✓」「结论：通过」，
因为「通过」只判「亮像素占比够不够、有没有资源泄漏」，
不判「收到的包是不是我发的」。我因此误报过一次「11/11 通过」。

**跑前必查（三条都要空）**：

```powershell
Get-Process -Name 'forzahorizon6' -ErrorAction SilentlyContinue
Get-Process -Name 'ForzaFatFishHUD' -ErrorAction SilentlyContinue
Get-NetUDPEndpoint -LocalPort 23333 -ErrorAction SilentlyContinue
```

> 同源坑：**连续跑两个样式之间要等端口释放**（约 3 秒）。

## 外观调整：一次只改一项

**用户说「先做了看看效果」时，不要一次改多项**（2026-12-02 踩过）。

那次我同时改了速度字号 45→40、SHIFT 灯位置、增压量程数字半径三项，
出图后用户回「这个真不如之前的」——**三项一起动，分不清是哪项变差的**，
只能全部回退重来。

正确做法：**改一项 → 出一张图 → 用户确认保留 → 再动下一项。**
多项叠加时，即使整体变好也可能因为某一项拖后腿而被整体否决。
