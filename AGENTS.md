# AGENTS.md

Forza Fat Fish HUD —— Forza Horizon 4/5/6 实时遥测 HUD 悬浮层，C# / .NET 8，WPF 设置界面，HUD 走 GPU。

**本文件只放红线与导航。** 长文、历史复盘、命令手册一律在按需文件里，按下面的触发条件去读。

---

## 红线（每次任务必须遵守）

### 工作流

- **NEVER 在用户点头前写代码。** 接到需求先列「必须你决定的 N 个问题」，一轮问完；能自己查的（API 签名、既有约定）自己查，不拿查得到的回来问。
- **NEVER 在用户没说「编译」时编译。**
- **NEVER 代用户启动程序做权限/热键/全局钩子/置顶类验证** —— 只编译。Agent 起的进程可能继承沙箱低完整性令牌，结论是假的。
- **做新仪表 / 改绘制前，动工一开始就要完全权限**，不要等要启动程序了才问。措辞：先说清「要做什么验证、为什么需要启动程序、验完会给你什么数据」。
- **用户说「不要改」时只分析、只回答，不写任何文件。**
- 用户说过「不要扫盘」「静默等待」时**不执行任何命令**。

### 不可触碰

- **NEVER 做任何 git 写操作**（add / commit / push / 分支 / reset）。只读命令可查，发现问题只报告。
- **跨项目只读**：本仓库是 DSH 工作区下的一个项目（同级有 `design`、`ForzaOverlay - 副本`、参考代码仓库）。整个工作区可读，**本项目之外一律不改**。`ForzaOverlay - 副本` 是重要资产，不要当冗余清理、不要提议删除。
- **`temp/` 不删、不提议清理**：它是备份区兼素材区（`.gitignore` 的 `**/temp/` 已忽略）。改大文件前先备份 `temp\<文件名>.bak`。
- **不引入新第三方包**，除 Vortice / NHotkey，除非用户同意。
- **`tools/` 下的项目不进 `.sln`。**
- 不加托盘图标；不重新引入 WPF HUD 渲染；不在定槽之外加额外间距；不打包 Windows 自带字体。
- **只对 16:9 负责**（用户 2026-12-02 再次明确）：布局默认值只按 16:9 推导。
  另外 5 个比例档（16:10 / 21:9 / 32:9 / 48:9 / 自定义）**不修、不测、不提议改用户配置**。
  它们存着老默认值属正常，不是 bug，不要当问题上报。
- **红区两个已知项已放弃，不要再提**（用户 2026-12-02 拍板）：
  ① `GetRedlineRatio` 的 0.88 硬阈值（跨阈值红区跳约 2.45%）；
  ② `BuildKey` 含 `CarPerformanceIndex` 导致同车多档案（PI 变了就换档案，红区差约 2.27%）。
  两者都是**统计量**，靠多跑样本自然覆盖，不修、不写用例、不写建议。
  **除非后续又发现类似问题**，否则不要在报告里把它们列成「待办缺陷」。
- **新增 `.gitignore` 规则后必须查是否误伤源码**：用 `git ls-files -- <目录>` 看**文件个数**，不能只看得到 csproj。`!` 否定规则对被排除目录无效。

### 交付标准

- **任何内容改动（哪怕只改一个标点）后必须跑 `tools\watch-selftest.ps1`**：它完整编译 + 跑整套 `tools/selftest`，输出结果后自己退出（不留后台进程）；回复里必须写出 `N 通过 / M 失败`，不许只烧编译、不许挑用例。
- **改 `.cs` 后必须跑 `lsp_diagnostics` 零错误再报告**；LSP 只是快速反馈，语义以 `dotnet build` 为准。它只对属于某个 csproj 的文件生效，`temp\` 等工程外文件永远返回 0 条（假阴性）。
- **编译后必须报告「已编译：N 警告 M 错误」，0 警告是交付标准。**
- **新仪表必须四步全过**：snapshot 几何 → **verify 资源与长跑（不能省）** → selftest 逻辑 → judge 外观。详见 `agent_docs/lessons/testing.md`。
- **verify 报「通过」不等于性能合格**：必须从 `app-work/logs/perf/*.csv` 提取 CPU/GPU/draw p50 写进报告，与 `agent_docs/lessons/workflow.md` 的参考值对照。数据一直在，缺的是读出来。
- **改布局/尺寸后同步更新 `docs/HUD模块开发说明.md` 的基准尺寸。**

---

## 按需加载（当…时必读）

| 当你在做… | 必读 |
|---|---|
| 改 `Rendering/**`、新增仪表、调 Direct2D 绘制 | `agent_docs/lessons/rendering.md`（27 条）+ `docs/HUD模块开发说明.md` |
| 改 `Learning/**`、断油检测、红区公式 | `agent_docs/lessons/cut-learning.md`（16 条） |
| 改档内峰值、升挡采样、换挡提示灯组 | `agent_docs/lessons/shift-sampling.md`（10 条） |
| **接到任何改动任务、不确定该跑哪些工具** | **`agent_docs/lessons/workflow.md`（分流表，先看这个）** |
| 改红区/量程/遥测字段读取、写 snapshot 用例 | `agent_docs/lessons/telemetry-redline.md`（9 条）+ `docs/遥测字段覆盖表.md` |
| 改 `Configuration/**`、加设置项、加枚举值、配置迁移 | `agent_docs/lessons/config.md`（3 条） |
| 编译、发布、改文件编码、跑命令行 | `agent_docs/lessons/build.md`（10 条） |
| 写/改 `tools/selftest`、跑 snapshot/verify/judge | `agent_docs/lessons/testing.md`（20 条）+ `tools/README.md` |
| 改 `Diagnostics/**`、`PerformanceMonitor`、排查卡顿 | `agent_docs/lessons/performance.md`（16 条） |
| 查目录结构、模块清单、字段覆盖 | `docs/项目地图.md`（唯一权威） |
| **查历史待办**（2026-12-16 已清空，当前无待办） | **`docs/待办清单.md`** |
| **做代码规范修补、查「哪里没按微软官方写法」** | **`docs/代码审查清单.md`**（89 条，B0~B6 分批，每条带锚点） |
| 查 UI 规范 | `docs/UI统一标准.md` |
| 查东京霓虹的实现细节与校准数据 | `docs/东京霓虹规格.md` |
| 整理本项目文档 / 判断该写哪个文件 | `docs/项目文档与 Agent 指令整理规范.md` |

---

## 检索指引

- 不确定读哪个文件时，先搜再读：
  ```powershell
  Get-ChildItem AGENTS.md,agent_docs,docs -Recurse -Filter *.md | Select-String "<关键词>"
  ```
- 人类文档入口：`docs/项目地图.md`。
- 教训条目模板与预算规则见 `docs/项目文档与 Agent 指令整理规范.md`
  （执行整理时另见 `docs/项目文档与 Agent 指令整理规范-前提.md` 的操作要求）。
- 归档（Agent 默认不读）：`agent_docs/archive/`。

---

## 极简事实（不足以单独成条，但要记住）

- 遥测包固定 324 字节；`IsRaceOn` 偏移 0，`Accel/Brake/Clutch/HandBrake` 315–318，`Gear` 319。
- 目标平台：Windows 10 1709+ / Windows 11 64 位。SDK 由 `global.json` 固定 .NET 8，不要升级。
- 单机离线：除「检查更新」访问 GitHub Releases 外无网络请求，无账号。
- 编译命令：
  ```powershell
  $env:DOTNET_CLI_HOME = Join-Path $env:TEMP 'dsh-dotnet-home'
  $env:NUGET_PACKAGES  = Join-Path $env:USERPROFILE '.nuget\packages'
  dotnet build .\ForzaOverlay.sln -v minimal -m:1
  ```
- 产物：`..\ForzaFatFishHUD-dist` + `..\ForzaFatFishHUD-releases\ForzaFatFishHUD-v{版本}-win64.zip`。
