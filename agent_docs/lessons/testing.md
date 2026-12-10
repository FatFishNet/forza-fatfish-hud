# 测试与验证教训

> 触发场景：写/改 `tools/selftest` 用例、跑 `tools/snapshot` / `tools/verify` / `tools/judge.py`。
> 工具完整用法见 `tools/README.md`；绘制类专项见 `lessons/rendering.md`。

## 改 HUD 绘制必须走四步，verify 不能省

- 触发：新增仪表或改绘制代码
- 错误做法：编译通过 + 出图看着对 + 单测绿就宣布完成
- 正确做法：① `tools/snapshot` 几何 → ② **`tools/verify`（必须）** → ③ `tools/selftest` 逻辑 → ④ `tools/judge.py` 外观
- 验证：`snapshot` 每张图新建场景、只渲一帧就结束，**测不出**每帧绘制调用密度（东京霓虹每帧约 150 次 `FillRectangle`）、工作集是否抬到一档就不回落、句柄是否只增不减
- 状态：active
- 最后复核：2026-12-01

## 新样式要跑 verify，必须先给 verify 加样式支持

- 触发：新仪表接入验证
- 错误做法：直接 `--style <新名>`
- 正确做法：先在 `VerifyScenarios.cs` 里为该样式写用例集（每个样式独立，不是自动就有）
- 验证：漏了这一步会误以为「没必要跑」
- 状态：active
- 最后复核：2026-12-01

## selftest 用例必须做变异验证

- 触发：往 `tools/selftest` 加断言
- 错误做法：只写「能通过」的 happy path
- 正确做法：每条闸门**成对写**（该过的过、该拒的拒），阈值要**落在两个常量之间**才有区分度；变异要**双向测**（改严 + 改松）
- 验证：第一版 18 条断言全是「完美锯齿」输入（车速恒定、油门拉满、零滑移、不动方向），把 11 个闸门常量改坏后**全部静默存活**
- 状态：active
- 最后复核：2026-12-01

## 测不到的东西不要装作测了，先让它可测

- 触发：想给某个逻辑加用例，但它 private 或依赖不可注入的环境
- 错误做法：绕着它写一条「看起来在测」的断言
- 正确做法：把被测方法改成可调用（public），而不是绕着写
- 验证：**判断标准 —— 改坏实现，用例必须红。** 做不到就说明测的不是它。实测配置兼容那组第一版对 `Normalize()` 只断言「1 不是合法枚举值」，把 `Normalize` 整个改坏后用例照样全绿
- 状态：active
- 最后复核：2026-12-01

## Harness.True(..., x is not null) 不是给编译器看的收窄

- 触发：在自造 harness 里写判空断言后又解引用
- 错误做法：先 `Harness.True("...", x is not null)` 再写 `x.SomeProp`
- 正确做法：**解引用断言写在前面，`is not null` 断言放最后**；要真正收窄用 `?? throw`
- 验证：`True` 为假时只记一条失败、**不会中止用例**，所以流分析认为该分支之后 `x` 仍可能为 null，紧跟其后的 `x.SomeProp` 会报 **CS8602**。实测反而「为了加一条判空断言，制造了一堆警告」
- 状态：active
- 最后复核：2026-12-01

## selftest 不要用 %TEMP% 做临时目录

- 触发：用例需要临时工作区
- 错误做法：`Path.GetTempPath()`
- 正确做法：`AppContext.BaseDirectory/work`
- 验证：本机沙箱对 `%TEMP%` 只读，实测 16/16 用例全红（`UnauthorizedAccessException`）
- 状态：automated
- 最后复核：2026-12-01

## selftest 不要改成 dotnet test

- 触发：想上测试框架
- 错误做法：引 xunit / Microsoft.NET.Test.Sdk / xunit.runner.visualstudio
- 正确做法：自造 `Harness.cs`（约 80 行）+ exit code 判定
- 验证：本项目除 Vortice / NHotkey 外零 NuGet 依赖；自造 runner 只引 Core，全量重建 1.3 秒 vs 走 snapshot 链 2.3 秒
- 状态：active
- 最后复核：2026-12-01

## selftest 总数看 Program.cs 的「总计」，不看 LearnerTests 的「结果」

- 触发：加了新的测试类后核对用例数
- 错误做法：只看 `LearnerTests.RunAll` 内部打印的「结果：N 通过」
- 正确做法：总数由 `Program.cs` 末尾统一打印「总计：N 通过」
- 验证：`LearnerTests` 那份只算第一组，加上配置兼容那组之后它还是旧数字，看着像新用例没跑（实测踩过）
- 状态：automated
- 最后复核：2026-12-01

## snapshot 视口必须等于输出画布

- 触发：`tools/snapshot` 出图对比
- 错误做法：视口设得比画布大
- 正确做法：两者相等，`scale` 才恰为 1
- 验证：视口更大时会放大裁切
- 状态：active
- 最后复核：2026-12-01

## snapshot 出图数据必须全确定值

- 触发：做可对比的图
- 错误做法：用随机或自增数据
- 正确做法：`--rpm` `--speed` `--gear` `--boost` 全部显式给定
- 验证：同命令同图才能对比
- 状态：active
- 最后复核：2026-12-01

## 「数据确定」不等于「出图确定」，比对前先跑 --repeat

- 触发：改完绘制代码，复跑 snapshot 与上一版逐字节比对
- 错误做法：把「数据全给定」直接当成「同命令必出同一张图」
- 现实（2026-12-09 实测）：`nfs19` 同参数连渲会以**约一半概率**产出两种结果，
  逐像素只差 **1 个像素、最大通道差 1**，坐标固定在 `(147, 321)` 的绿色通道（81 ↔ 82）。
  该点位于红色指针的**大面渐变填充内部**（邻域整片都是 81~82），不是抗锯齿边缘 ——
  是 `ID2D1LinearGradientBrush` 的求值误差。`Nfs19Scene` 全文不含 `Random`/`TickCount`，
  **代码里没有随机源**，改代码消不掉。其余 8 款连渲 6 次全部完全一致
- 正确做法：比对前先跑 `--repeat`（连渲 N 次逐字节比，不一致时**退出码 3**）。
  确认不确定的样式，改用 `tools/judge.py`（自带容差），**不要逐字节比**
- 代价：这一条曾让我把「工具抖动」误判成「改动引入回归」，也差点反过来把真回归当成抖动
- 状态：active
- 最后复核：2026-12-09

## 新设计稿进来走四步工具链

- 触发：拿到新仪表设计稿
- 错误做法：直接手写常量凭感觉填 WR
- 正确做法：`design_extract.py` 抽常量 → `render.py --shot` + 反向量图 → `layout_solve.py` 反推基准/ContentShift/默认 Y·WR 并查越界 → 再实现
- 验证：`layout_solve.py --self-check` 必须先跑（用 `HudLayoutDefaults.cs` 的真值验公式）。**WR 不要凭空填** —— 做东京霓虹时手算错 3 次（0.62 → 0.36 → 0.25）全越界，而同样方形的 ES 用的是 0.26
- 状态：active
- 最后复核：2026-12-01

## 配色用主色分析，不要用像素差率

- 触发：比对两张图的配色
- 错误做法：算整体像素差率
- 正确做法：用 `tools/colors.py` 做主色分析；**比对前两张图必须尺寸一致**
- 验证：尺寸不一致时差率无意义
- 状态：active
- 最后复核：2026-12-01

## Python 必须用 DSH 自带解释器

- 触发：跑 `tools/*.py`
- 错误做法：用 PATH 里的 `python`
- 正确做法：`%USERPROFILE%\.dsh\dsh-runtimes\dsh-primary-runtime\dependencies\python\python.exe`
- 验证：PATH 里的 `WindowsApps\python.exe` 是商店占位符，不能用
- 状态：active
- 最后复核：2026-12-01

## 跑 verify 前关掉桌宠和其他置顶窗口

- 触发：`tools/verify`
- 错误做法：后台还有置顶窗口就开跑
- 正确做法：先关掉，再跑
- 验证：否则 `SetForegroundWindow` 失败、截出空图
- 状态：active
- 最后复核：2026-12-01

## make_baseline.py 只喂当前样式，别喂 verify-all

- 触发：新增 / 重拍某一样式的基准图
- 错误做法：`python tools/verify/make_baseline.py temp/verify-all tools/verify/baseline`
- 正确做法：先建一个**只装当前样式**的临时目录，例如
  `temp/baseline-stage-<样式>/<样式>/*.png`，再喂给脚本
- 验证：`temp/verify-all` 里躺着其它样式的**历史截图**，可能是几个版本前的代码跑出来的；
  脚本会照着 `<根>/<样式名>/*.png` 全量裁剪覆盖，**基线就被悄悄换成了旧图**。
  实测 2026-12-03 新增格阵时踩到一次，侥幸靠 `temp/baseline-backup-*` 还原。
  跑完必须 `judge.py --self-check` 确认总数 = 旧数 + 新增数。
- 状态：active
- 最后复核：2026-12-03

## 新仪表的底板要铺内容包围盒，不是原型画布

- 触发：从 HTML 原型搬矩形面板（`fill(0,0,W,H,BG)`）
- 错误做法：底板按原型整张画布尺寸填充
- 正确做法：基准是按**内容包围盒**等比缩出来的，底板也只铺包围盒
- 验证：铺整张画布时，布局框比实际暗板小一圈，暗板贴边满 alpha（实测 `alpha>2` 覆盖整张画布）；
  真机上表现为「框外还多出一截暗色」
- 状态：active
- 最后复核：2026-12-03

## 任何内容改动后必须跑 `tools\watch-selftest.ps1`

- 触发：改了任何文件（哪怕只改一个标点），准备交付
- 错误做法：只跑 `dotnet build`，或挑几条看起来相关的用例跑
- 正确做法：`pwsh -NoProfile -File .\tools\watch-selftest.ps1`。它一次性做三件事 —— 完整编译 `ForzaOverlay.sln`、跑整套 `tools/selftest`、打印 `[编译]` / `[自检]` / `[结论]` 三段，退出码 0/1，跑完自己退出。回复里必须写出 `N 通过 / M 失败`
- 验证：一轮约 **59~63 秒**（其中「原地轰油门」那条按真实时间跑约 56 秒）。注意 `tools/` 不在 `.sln` 里，所以脚本必须是「先编译 sln、再 `dotnet run --project tools\selftest`」两步。**不许**改回常驻监听 / pid 文件 / 日志文件那套，用户明确否过
- 状态：automated（`AGENTS.md` 交付标准第一条）
- 最后复核：2026-12-11

## 真实时间用例必须先 timeBeginPeriod(1)

- 触发：写需要「真的等 N 毫秒」的用例（例如原地轰油门那条约 50 秒）
- 错误做法：直接 `Thread.Sleep(17)` 当一帧
- 正确做法：先 `timeBeginPeriod(1)`（winmm），跑完 `timeEndPeriod(1)` 还原
- 验证：本机未提升精度时 `Sleep(1)` = **15.3 ms**、`Sleep(17)` = **29.6 ms**，会被量化成 ~33 Hz，每窗样本数只有真机（60 Hz）的 55%；提升后 `Sleep(1)` = 1.85 ms、`Sleep(17)` = 17.87 ms。**压缩时间轴是用户明确否决的方案**（「宁愿多等 50 秒，也不愿意看到一个假结果」）
- 状态：active
- 最后复核：2026-12-11

## 权限/热键/置顶类验证只编译不代启动

- 触发：涉及权限、全局热键、全局钩子、置顶的验证
- 错误做法：Agent 自己起进程
- 正确做法：只编译，交用户启动
- 验证：Agent 起的进程可能继承沙箱低完整性令牌，结论是假的
- 状态：active
- 最后复核：2026-12-01
