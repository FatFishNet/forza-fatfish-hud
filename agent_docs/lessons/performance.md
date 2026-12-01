# 性能日志与运行时教训

> 触发场景：改 `Core/Diagnostics/PerfRecorder.cs`、`Services/PerformanceMonitor.cs`，
> 或排查卡顿 / 内存 / 句柄问题。性能日志字段与判读见 AGENTS.md §12 摘要。

## 枚举 GPU 性能计数器非常贵，必须门控+缓存+降频

- 触发：读 GPU 性能计数器
- 错误做法：每秒遍历全部实例，或只靠「面板开关」一道门控
- 正确做法：三道闸门缺一不可 —— ① 实例名 30 秒节流重扫；② 没人看时整段跳过（`SetGpuReadingsNeeded`）；③ 整机 GPU 汇总 10 秒采一次
- 验证：`new PerformanceCounterCategory(...)` + `GetInstanceNames()` 每次分配 353 KB（本机 `GPU Engine` 有 575 个实例），单个 `NextValue()` 134.6 KB —— 遍历一遍 **77 MB**。实测每 2 秒一次 84 MB 尖峰（全落在奇数秒），即每秒 42 MB、约 150 GB/小时
- 状态：active
- 最后复核：2026-12-01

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

## 门控关掉时要连计数器一起 Dispose

- 触发：关闭 GPU 采集门控
- 错误做法：只设标志位
- 正确做法：把 `SystemGpuCounters` 里的计数器一起 `Dispose`
- 验证：只设标志位不释放会让几百个 `PerformanceCounter` 一直挂着（实测建 575 个 → +171 个句柄）
- 状态：active
- 最后复核：2026-12-01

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

## 全局热键受 UIPI 限制

- 触发：热键在游戏前台时不响应
- 错误做法：以为是热键注册失败
- 正确做法：比较自身与游戏的进程完整性级别（`Services/ProcessPrivilege.cs`，用 `TokenIntegrityLevel`）
- 验证：低完整性进程在更高完整性窗口（游戏）前台时收不到 `WM_HOTKEY`。级别：普通用户 `S-1-16-8192` / 管理员 `S-1-16-12288` / 沙箱可能降到 `S-1-16-4096`。游戏从被提权的 Steam（加速器）启动会继承管理员权限
- 状态：active
- 最后复核：2026-12-01
