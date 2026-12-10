# 性能日志与运行时教训

> 触发场景：改 `Core/Diagnostics/PerfRecorder.cs`、`Services/PerformanceMonitor.cs`，
> 或排查卡顿 / 内存 / 句柄问题。性能日志字段与判读见 AGENTS.md §12 摘要。

## 枚举 GPU 性能计数器非常贵，必须门控+缓存+降频

- 触发：读 GPU 性能计数器
- 错误做法：每秒遍历全部实例，或只靠「面板开关」一道门控
- 正确做法：三道闸门缺一不可 —— ① 实例名 30 秒节流重扫；② 没人看时整段跳过（`SetGpuReadingsNeeded`）；③ 整机 GPU 汇总 10 秒采一次
- 验证：`new PerformanceCounterCategory(...)` + `GetInstanceNames()` 每次分配 353 KB（本机 `GPU Engine` 有 575 个实例），单个 `NextValue()` 134.6 KB —— 遍历一遍 **77 MB**。实测每 2 秒一次 84 MB 尖峰（全落在奇数秒），即每秒 42 MB、约 150 GB/小时
- **已废弃的读法**：这套「逐实例 `NextValue()`」在 2026-12-08 被 `ReadCategory()` 全面替换
  （约 400 KB / 1~2 ms，见下条）。上述数字作为历史基准保留，不要再用它做新实现。
- 状态：active
- 最后复核：2026-12-08

## 整机 GPU 汇总不要逐实例 NextValue，改用 ReadCategory 一次取快照

- 触发：要读「整机 GPU 利用率合计」（`RefreshSystemGpu`）
- 错误做法：对每个实例调一次 `NextValue()`。**`NextValue()` 单次分配 79 KB，且与持有几个计数器无关**——内部每次都重读整个 category，所以「只订阅自己那几个」省不了钱
- 正确做法：`PerformanceCounterCategory.ReadCategory()` 一次取全量 `CounterSample` 字典，再用 `CounterSample.Calculate(prev, cur)` 求增量求和。**必须留一份上一次快照**，否则首轮全是 0
- 验证（2026-12-08，本机 339 实例）：分配 **26,794 KB → 396 KB（降 98.5%）**，耗时 **约 100 ms → 1~2 ms（降 98%）**，同窗口数值 2.00 vs 2.03（差 1.7%，负载抖动内）。`verify` 实跑尖峰从 **8 条 × 31,071 KB 降到 0 条**，`alloc` 均值 4,358 → 1,502 KB/s
- 状态：active
- 最后复核：2026-12-08

## GPU 快照空结果不抛异常，必须对照 sys_gpu 列验证

- 触发：改完 GPU 采样逻辑，准备说「修好了」
- 错误做法：只看 `alloc_kb` 尖峰消失就认为成功
- 正确做法：**同时看 `sys_gpu` 列**。它必须非零、且与 `gpu` 列（本进程）有量级差
- 验证（2026-12-08 实际踩到）：`ReadCategory()` 返回的计数器键是**全小写** `"utilization percentage"`，与构造 `PerformanceCounter` 时用的 `"Utilization Percentage"` 大小写不同。第一版用 `StringComparer.Ordinal` 手动扫 `data.Keys` → 永远命中不了 → 快照恒为空 → `sys_gpu` 整列变 **0/80**，而 `alloc` 已从 1,340 看着「很健康」。修法：`InstanceDataCollectionCollection` 的**索引器本身不区分大小写**（实测三种大小写全部命中），直接 `data[counterName]` 即可
- 状态：active
- 最后复核：2026-12-08

## 整机 GPU 别改成「只统计本进程」

- 触发：想省掉全机枚举的开销
- 错误做法：按 `pid_<当前进程ID>_` 过滤，只统计 HUD 自己
- 正确做法：**保留全实例**，只换读法（见上一条）。要省开销就换 API，不要换语义
- 验证：`sys_gpu` 的用途是「判断是否 GPU 饱和」，注释见 `PerformanceMonitor.cs`。改成 pid 过滤后数字从 6.1 掉到 0.9，且会与 `gpu` 列（本就是本进程）完全重复。更严重的是 **HUD 空闲时没有 GPU 活动，Windows 不生成它的实例，该值直接退化为 0**
- 状态：active
- 最后复核：2026-12-08

## CaptureSystemGpu 这条路最容易漏门控

- 触发：给 GPU 采集加门控
- 错误做法：只检查面板开关
- 正确做法：`CaptureSystemGpu` 由 PerfRecorder 回调，必须单独确认它有门控
- 验证：这是三道闸门里最容易漏的一条
- 状态：active
- 最后复核：2026-12-01

## 垃圾全在 Gen0，工作集看不出问题，只有 alloc_kb 列能看见

- 触发：怀疑内存问题
- 错误做法：看 `ws_mb` 或工作集「没涨」就认为没问题
- 正确做法：看 perf csv 的 `alloc_kb` 列
- 验证：GPU 计数器分配产生的垃圾全在 Gen0，会被立刻回收，工作集不体现
- 状态：active
- 最后复核：2026-12-01

## 门控关掉时要连计数器一起 Dispose（2026-12-08 起已不适用）

- 触发：关闭 GPU 采集门控
- **状态：superseded**。`PerformanceMonitor` 自 2026-12-08 起**两条路径都改用
  `ReadCategory()` 快照，一个 `PerformanceCounter` 都不长驻**，没有 PDH 句柄可释放。
  门控关闭现在只需把三份快照（`_gpuPrevious` / `_vramPrevious` / `_systemGpuPrevious`）置 null
  并把读数清零。
- 历史（仍然成立的道理）：只设标志位不释放会让几百个 `PerformanceCounter` 一直挂着
  （实测建 575 个 → +171 个句柄）。**若将来重新引入长驻计数器，这条要重新生效。**
- 最后复核：2026-12-08

## 速率计数器与瞬时计数器：首轮行为不同，不能一律归零

- 触发：把 `NextValue()` 循环改造成「快照 + `CounterSample.Calculate(prev, cur)`」
- 错误做法：首轮 `prev is null` 就无条件 `return 0`
- 正确做法：首轮用**当前样本自身**求值 —— 速率计数器会得 0（与旧 `NextValue()` 一致），
  瞬时量得真值
- 验证（2026-12-08 审计发现，差点漏交付）：
  `GPU Engine / Utilization Percentage` 是 **`Timer100Ns` 速率**计数器，单样本 = 0；
  但 `GPU Process Memory / Local Usage` 是 **`NumberOfItems64` 瞬时量**，单样本就有真值
  （实测 14 MB，旧 `NextValue()` 首轮同样有值）。若首轮一律归零，`vram_mb` 会白闪 1 秒 0 MB
- 最后复核：2026-12-08

## verify 的私有内存判据：60 秒窗口会假阳性，用 180 秒

- 触发：用 `verify` 判断有没有内存泄漏
- 错误做法：`--hold 60`，然后相信「未通过 —— 私有内存增长 XX MB/分钟」
- 正确做法：**性能类验收统一用 `--hold 180`**
- 验证（2026-12-08 实测）：HUD 的 `ws_mb` 从约 190 MB 爬到约 260 MB 后**整体走平**，
  这是自 v9.7 起就存在的固定行为（堆水位一次性抬高，非泄漏）。
  60 秒窗口整段落在爬坡期 → 斜率 31~35 MB/分钟，首尾差恰好越过 8 MB 门槛 → 误报；
  同一份代码 180 秒窗口斜率降到 8.40，且 150 秒后完全平在 259。
  **判据是「斜率 + 首尾差 + 末值未明显低于峰值」三条件，短窗口会同时满足前两条。**
- 另外：跑 verify 前确认没有别的窗口抢前台，否则 HUD 会因「游戏不在前台」整段停止渲染，
  那段时间的 `frames=0 / p50=0 / alloc≈50` 会把统计口径带偏
- 最后复核：2026-12-08

## 渲染线程热路径禁止 Diagnostics.Write

- 触发：在渲染线程写日志
- 错误做法：热路径里调 `Diagnostics.Write`
- 正确做法：只累加内存，每秒结算与写盘都放到后台线程
- 验证：`Diagnostics.Write` 每次调用都开关一次文件；曾因把每秒结算放回渲染线程造成 400 ms 卡顿
- 状态：active
- 最后复核：2026-12-01

## perf 日志判读口径
- 触发：分析卡顿
- 错误做法：只看帧时间
- 正确做法：帧时间平/包间隔涨 = 游戏侧顿；两者同步涨 = 我们在拖后腿，再看 draw 与 Present；`gc2` 与 `gc_pause_ms` 对齐 = GC；`cpu`/`scan_ms` 出现 10 秒节拍尖峰 = 进程扫描或写盘
- 验证：局限是测不到游戏自身帧时间与 DWM/驱动层，包间隔只是代理
- 状态：active
- 最后复核：2026-12-01

## 帧率异常先比「frame_p50 与 draw+present 的差」

- 触发：用户报「帧率不对」，或验收时要判断有没有性能回归
- 错误做法：只报 `cpu` / `gpu` / `draw_p99` / `alloc_kb` 这几列
- 正确做法：**必须同时读 `frame_p50`**。若 `frame_p50` 远大于 `draw_p99 + present_p99`，
  说明渲染线程在**等待**而不是在计算，问题在 `GpuOverlayWindow.WaitFor` / 刷新节拍，不在绘制
- 反例（2026-12-09）：`frame_p50` 51.5ms（19.4fps）时 `draw_p99` 只有 2.5ms，
  而 `cpu` 从 0.66% 降到 0.30% —— 看起来是「优化成功、更省了」，实际是帧率掉到三分之一。
  **这批验收只看了 CPU/GPU/alloc，连续 19 份 perf 日志全部漏掉了这 10 小时的退化**
- 稳定判据：60fps 档 `frame_p50` 应 ≈16.5ms、30fps 档 ≈33ms。出现 33.3/33.5 这种
  「整齐多一帧」的值，是等待时长的整数倍误差，不是随机抖动
- 状态：active
- 最后复核：2026-12-09

## 进程内存要取专用工作集，Process.WorkingSet64 是缓存快照

- 触发：面板 / 性能日志要显示「内存占用」，或用户拿任务管理器「内存」列对比
- 错误做法：用 `Process.WorkingSet64`。它有两个问题：① 是**总**工作集（含共享 DLL 与驱动映射），实测同一时刻 HUD **313.7 MB** 而任务管理器「内存」列（专用工作集）只有 **159.7 MB**；② 是 .NET 缓存的进程快照，**不调 `Refresh()` 就永远返回首次读到的值** —— 实测进程分配 150 MB 后读数仍停在 80.2 MB，`Refresh()` 后才到 85.4 MB。面板「很久不刷新」的真因就是这个
- 正确做法：`GetProcessMemoryInfo`（psapi）+ `PROCESS_MEMORY_COUNTERS_EX2`，`cb=96`，读**偏移 80** 的 `PrivateWorkingSetSize`（`SharedCommitUsage` 在偏移 88）
- 验证：**458 ns / 0 分配**，逐秒与 PDH `Working Set - Private` 完全一致（63.1/63.1、77.7/77.7）。对照：`PerformanceCounter("Working Set - Private").NextValue()` **217 ms / 323 KB**，每秒 `ReadCategory()` **10 ms / 1.6 MB**，两者都会卡渲染线程；`NtQueryInformationProcess(ProcessVmCounters)` 对本机返回 `0xC0000004`（STATUS_INFO_LENGTH_MISMATCH），结构未文档化，已放弃
- 状态：active
- 最后复核：2026-12-11

## 显存拆专用 / 共享两行，且必须共用一次 ReadCategory

- 触发：资源面板显示显存占用
- 错误做法：只显示 `Local Usage`；或为第二行再单独调一次 `ReadCategory()`
- 正确做法：`GPU Process Memory` 一次 `ReadCategory()` 同时取 `Local Usage`（专用）与 `Non Local Usage`（共享），分两行显示。两者都是 `NumberOfItems64` **瞬时量**，首轮就有真值（不是速率计数器）
- 验证：分两次读会让每秒路径的实例枚举开销**翻倍**；`SetGpuReadingsNeeded(false)` 必须把两行一起清零，否则关掉面板后还留着旧读数
- 状态：active
- 最后复核：2026-12-11

## 管理员重启后热键失效是旧进程还占着 RegisterHotKey

- 触发：改 `App.RestartAsElevated` / 全局热键注册，或用户报「以管理员身份重启后要手动重选键位」
- 错误做法：以为新进程的注册逻辑有问题，去查 `RegisterHotKey` 调用点
- 正确做法：`OnExit` 里 GPU 消息线程 join 超时（日志 `GPU 消息线程退出超时；保留窗口与消息队列`）会让旧进程在 `Shutdown()` 之后**仍活约 2 秒**，这期间它继续占着 F3。所以 `RestartAsElevated` 必须在 `Process.Start` **之前** `GlobalHotkeyService.Clear()`，启动注册失败再走 500ms × 20 次重试兜底
- 验证：正常启动日志应直接出 `热键注册 F3：成功`；出现 `热键 F3 注册失败，每 500 ms 重试一次` 说明确有别的实例在抢。2026-12-11 04:55 实机日志：低权限实例 `[权限] 正在以管理员身份重启` → 新实例 `04:55:36.614 热键注册 F3：成功`，**首次注册即成功**，重试从未用上
- 状态：active
- 最后复核：2026-12-11

## 全局热键受 UIPI 限制

- 触发：热键在游戏前台时不响应
- 错误做法：以为是热键注册失败
- 正确做法：比较自身与游戏的进程完整性级别（`Services/ProcessPrivilege.cs`，用 `TokenIntegrityLevel`）
- 验证：低完整性进程在更高完整性窗口（游戏）前台时收不到 `WM_HOTKEY`。级别：普通用户 `S-1-16-8192` / 管理员 `S-1-16-12288` / 沙箱可能降到 `S-1-16-4096`。游戏从被提权的 Steam（加速器）启动会继承管理员权限
- 状态：active
- 最后复核：2026-12-01
