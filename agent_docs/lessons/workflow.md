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

| 改动类型 | 必跑 | 可跳过 |
|---|---|---|
| **新增仪表**（从未有过） | `design_extract` → `render.py --shot` + 反向量图 → `layout_solve.py` → 写码 → `snapshot` → **`verify`** → `selftest` → `judge` → 补基线 | — |
| **改单个 `XxxScene.cs`**（只影响那一个样式） | `snapshot` 出新图对比 → **`verify --style <该样式>`** → `judge`**只判该样式** | 其它样式的 verify / judge |
| **改共享渲染文件**（`HudScene` / `HudShared` / `ShiftTreePanel` / `GhostPanel`） | 同上 + **`judge` 必须全样式判一遍** | 无 |
| **只改纯逻辑**（Learner、解析、判定） | `selftest` + **变异验证** | 全部图像工具 |
| **改配置/枚举/迁移** | `selftest`（配置兼容那组）+ 编译 | 全部图像工具、verify |
| **改性能日志/诊断** | `verify` 长跑看 `alloc_kb` 列 | `judge`、`snapshot` |
| **改热键/权限/置顶** | **只编译**，交用户启动 | 一切需要起程序的工具 |
| **只改文档/注释** | 无 | 全部 |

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

# 5. 外观回归（有基线时）
python tools\judge.py temp\verify-neon

# 6. 编译结果必须报「N 警告 M 错误」，0 警告是交付标准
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
| 逻辑回归 | `selftest` | 改坏算法 |
| 外观回归 | `judge` | 悄悄改了别的样式 |

**「编译通过 + 出图看着对 + 单测绿」不等于做完。**

---

## 收尾清单

- [ ] 编译结果报「N 警告 M 错误」，0 警告
- [ ] `.cs` 文件 `lsp_diagnostics` 零错误
- [ ] 编码合规：`.cs`/`.md`/`.py` 一律 LF 无 BOM；`AGENTS.md` CRLF；`.ps1` 需 BOM
- [ ] 改布局/尺寸 → 同步更新 `docs/HUD模块开发说明.md` 的基准尺寸
- [ ] 新学到的坑 → 按模板写进对应 lessons 文件（六字段）
- [ ] 不删 `temp/` 里的东西
