using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace ForzaOverlay.Tools.Verify;

/// <summary>
/// 阶段 1 验证器：不依赖真实游戏，跑通「外观 + 资源」验收。
/// <para>
/// 存在的理由（用户原话）：<b>「每次做完新仪表，依然依赖我进游戏看看，这个比较拖累开发进度」</b>。
/// 本工具把那个环节变成一条命令：伪造游戏窗口 → 起 HUD → 发确定遥测 → 截屏 → 长跑采样。
/// </para>
/// <para>
/// **它测什么、不测什么**（都要说清楚，免得把结论用错地方）：
/// 测：8 种仪表的外观、布局是否越界、资源占用与泄露趋势。
/// 不测：热键 / 权限 / UIPI / 置顶穿透 / 多显示器 DPI —— 这些与完整性令牌和环境相关，
/// 仍需真人与真实环境确认，见 AGENTS §4.3。
/// </para>
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        VerifyOptions options;
        try
        {
            options = VerifyOptions.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine();
            VerifyOptions.PrintUsage();
            return 2;
        }

        if (options.ShowHelp)
        {
            VerifyOptions.PrintUsage();
            return 0;
        }

        try
        {
            return Run(options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or System.ComponentModel.Win32Exception
            or System.Runtime.InteropServices.ExternalException or ArgumentException or NotSupportedException)
        {
            Console.Error.WriteLine("验证失败：" + ex);
            return 1;
        }
    }

    private static int Run(VerifyOptions options)
    {
        if (!File.Exists(options.ExecutablePath))
        {
            Console.Error.WriteLine($"找不到程序：{options.ExecutablePath}");
            return 2;
        }

        // 识别关键字与 GameProcessMonitor 的 Games 表一致（标题去空格后包含它即匹配）。
        const string TitleKeyword = "ForzaHorizon6";

        string outputDirectory = Path.GetFullPath(options.OutputDirectory);
        Directory.CreateDirectory(outputDirectory);

        // 1) 伪造游戏窗口。必须在启动 HUD 之前就位，
        //    否则 HUD 启动时的首次扫描找不到「游戏」，HUD 会一直隐藏。
        using FakeGameWindow gameWindow = new();
        IntPtr gameHandle = gameWindow.Handle;
        if (gameHandle == IntPtr.Zero)
        {
            Console.Error.WriteLine($"模拟游戏窗口创建失败：{gameWindow.Error}");
            return 1;
        }

        Console.WriteLine($"模拟游戏窗口：{gameWindow.Title}（hwnd=0x{gameHandle:X}）");

        // 窗口必须真的能被**别的进程**枚举到，否则 HUD 启动后第一轮扫描会判「未识别到游戏」，
        // GPU HUD 一直隐藏，截出来的全是桌面。
        // 实跑教训：手写 CreateWindowEx 的窗口 `IsWindowVisible` 为 true 却枚举不到，
        // 所以这里不信任任何自检，直接按 HUD 的方式（EnumWindows）验证。
        bool enumerable = false;
        string enumDetail = string.Empty;
        for (int attempt = 0; attempt < 50; attempt++)
        {
            enumerable = WindowEnumCheck.TryFind(TitleKeyword, out enumDetail);
            if (enumerable)
            {
                break;
            }

            Thread.Sleep(100);
        }

        Console.WriteLine($"  枚举验证：{(enumerable ? "✓" : "✗")} {enumDetail}");
        if (!enumerable)
        {
            Console.Error.WriteLine("窗口无法被 EnumWindows 找到，HUD 不会显示");
            return 1;
        }

        // 2) 准备一份隔离的配置目录，绝不碰用户真实的 config.json。
        string appDirectory = Path.GetDirectoryName(Path.GetFullPath(options.ExecutablePath))!;
        string workDirectory = Path.Combine(outputDirectory, "app-work");
        PrepareWorkDirectory(appDirectory, workDirectory, options.Style, options.KeyViz, options.KeyVizStyle, options.RefreshMode);

        // 3) 启动 HUD。
        //    **必须启动 app-work 里的副本**，不能启动原始 exe：
        //    程序按「exe 所在目录」找 config.json / data / logs，
        //    启动原 exe 会让它读写真实的用户配置与学习数据，验证就污染了生产数据。
        string workingExe = Path.Combine(workDirectory, Path.GetFileName(options.ExecutablePath));
        Console.WriteLine($"启动 HUD：{workingExe}");
        using Process hud = LaunchHud(workingExe, workDirectory);
        using ResourceProbe probe = new(hud, options.SampleIntervalMs);

        // 4) 等它把窗口和 GPU 资源准备好，然后把设置窗口藏起来 —— 否则它会盖住 HUD。
        Thread.Sleep(options.WarmupMs);
        HideSettingsWindow(hud);

        // 5) 开始发送遥测，让仪表有数据可画。
        using TelemetrySender sender = new(options.TelemetryHost, options.TelemetryPort);

        // 关键：**在等 HUD 显示的整个过程中持续发数据并反复抢前台**。
        // 实跑教训：先等显示、后发数据是错的 —— 抢到前台后如果什么都不做，
        // 前台很容易被别的窗口抢回去（系统焦点转移、控制台输出等），
        // HUD 的每秒轮询就会判「游戏不在前台」而一直不显示。
        // 一边保持数据流、一边保持前台，才能稳定进入显示态。
        VerifyScenarios.VerifyScenario warmup = VerifyScenarios.For(options.Style, options.KeyViz)[0];
        bool visible = WaitForHudVisibleWhileStreaming(
            hud,
            workDirectory,
            gameWindow,
            sender,
            warmup.Fields,
            TimeSpan.FromSeconds(12));

        if (!visible)
        {
            Console.Error.WriteLine("HUD 始终未进入显示状态（抢前台失败），本次结果不可信");
            Console.Error.WriteLine("提示：确认运行期间没有人操作键鼠，且没有其他窗口抢焦点");
            Shutdown(hud);
            return 1;
        }

        probe.MarkVisible();
        Console.WriteLine("  HUD 已显示，开始逐用例截屏（资源判据自此刻再预热 60 秒）");

        List<CaptureResult> captures = [];
        foreach (VerifyScenarios.VerifyScenario scenario in VerifyScenarios.For(options.Style, options.KeyViz))
        {
            Console.WriteLine($"  用例 {scenario.Name}：{scenario.Description}");

            // HUD 只在「游戏窗口在前台」时显示，所以每个用例前都把模拟窗口重新置前。
            // 不这么做的话，只要我们的控制台或别的窗口抢到焦点，这一张截图就是空的。
            gameWindow.BringToFront();
            Thread.Sleep(150);

            // 先连发若干帧把 HUD 的平滑量（指针缓动、颜色过渡）推到稳态，
            // 只发一帧的话截到的是「过渡中间态」，不是最终外观。
            //
            // 有些用例还依赖「上一帧状态」，比如档位 11（换挡中）要显示上一档而不是 11，
            // 那就得先按 Warmup 发一轮，让它把稳定值记下来 —— 顺序反了测不出东西。
            if (scenario.Warmup is { } warmupFields)
            {
                sender.SendLoop(warmupFields, frames: 30, intervalMs: 16);
                Thread.Sleep(120);
            }

            sender.SendLoop(scenario.Fields, frames: 30, intervalMs: 16);
            Thread.Sleep(300);

            string pngPath = Path.Combine(outputDirectory, $"{options.Style}-{scenario.Name}.png");

            // 截屏前诊断前台窗口：HUD 的显示判定依赖它，前台不对这张图就是空的。
            if (!WindowEnumCheck.IsForeground(gameHandle))
            {
                Console.WriteLine("    ⚠ 模拟窗口不在前台，HUD 不会显示，本图可能为空");
            }

            bool captured = ScreenCapture.CaptureToPng(pngPath, out string detail);

            // 截屏成功还不够，必须确认画面里**真的有东西**。
            // 抢前台不稳定时截出来就是一张空桌面，只看文件存在会把空图判成通过。
            if (captured)
            {
                bool hasContent = ScreenCapture.HasContent(pngPath, out string contentDetail);
                detail = contentDetail;
                captured = hasContent;
            }

            captures.Add(new CaptureResult(scenario.Name, pngPath, captured, detail));

            if (!captured)
            {
                Console.WriteLine($"    ⚠ 截屏失败：{detail}");
            }
        }

        // 6) 长跑采样（外观用例之间已在采样，这里补足到要求时长）。
        //    **至少 30 秒**：实测 8 秒采样会把启动期的句柄/线程分配当成泄漏
        //    （同一样式 8 秒报 +52.7 个/分钟，90 秒只有 +3.19），结论不可信。
        const int MinHoldSeconds = 30;
        int holdSeconds = Math.Max(options.HoldSeconds, MinHoldSeconds);
        if (holdSeconds > options.HoldSeconds)
        {
            Console.WriteLine($"长跑采样时长 {options.HoldSeconds}s 过短，已提升到 {holdSeconds}s（短样本会误报泄漏）");
        }

        Console.WriteLine($"长跑采样 {holdSeconds} 秒…");
        TelemetryFields steady = VerifyScenarios.For(options.Style, options.KeyViz)[0].Fields;
        DateTime deadline = DateTime.Now.AddSeconds(holdSeconds);
        while (DateTime.Now < deadline && !probe.TargetExited)
        {
            sender.SendLoop(steady, frames: 12, intervalMs: 16);
        }

        probe.Stop();

        // 7) 收尾并报告。
        Shutdown(hud);

        ResourceProbe.ProbeReport report = probe.Analyze();
        WriteSummary(outputDirectory, options, report, captures, probe);

        return report.Pass && captures.TrueForAll(c => c.Success) ? 0 : 1;
    }

    /// <summary>
    /// 在输出目录里拼一个最小可运行环境：主程序文件 + 一份定制 config.json。
    /// <para>
    /// 为什么不直接跑 bin\Debug 里的程序：那样会写进用户真实的 `data\`（学习数据）
    /// 和 `logs\`，验证污染生产数据很危险。这里用独立目录，跑完可以直接删。
    /// </para>
    /// </summary>
    private static void PrepareWorkDirectory(string appDirectory, string workDirectory, string style, bool keyviz, string keyvizStyle, int refreshMode)
    {
        Directory.CreateDirectory(workDirectory);

        // 只复制程序本体和资源，不复制 config/data/logs。
        foreach (string file in Directory.EnumerateFiles(appDirectory))
        {
            string name = Path.GetFileName(file);
            if (name.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            File.Copy(file, Path.Combine(workDirectory, name), overwrite: true);
        }

        foreach (string sub in new[] { "Assets" })
        {
            string source = Path.Combine(appDirectory, sub);
            if (!Directory.Exists(source))
            {
                continue;
            }

            CopyDirectory(source, Path.Combine(workDirectory, sub));
        }

        WriteConfig(Path.Combine(workDirectory, "config", "config.json"), style, keyviz, keyvizStyle, refreshMode);

        // 清掉「来自网络」标记（Zone.Identifier）：从 zip 解出或经某些传输的文件会带
        // Mark-of-the-Web，带标记的 exe 走任何启动路径都可能被 SmartScreen 拦一下。
        // 只对工作副本操作，绝不动原始 exe。
        UnblockDirectory(workDirectory);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);

        foreach (string file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }

        foreach (string dir in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
        }
    }

    /// <summary>
    /// 写一份验证专用配置。关键三项：
    /// <c>AlwaysShowHud=true</c> 跳过驾驶/时速两道闸；
    /// <c>InstrumentStyle</c> 指定要看的仪表；
    /// <c>PerfLogEnabled=true</c> 开性能日志，拿到 `alloc_kb`（工作集看不出 Gen0 垃圾）。
    /// </summary>
    private static void WriteConfig(string path, string style, bool keyviz, string keyvizStyle, int refreshMode)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        int styleValue = style.ToLowerInvariant() switch
        {
            "classic" => 0,
            "festival" or "ghost" => 1,
            "shifttree" => 2,
            "nfs19" => 3,
            "altezza" => 4,
            "ring" => 6,
            "driftchain" => 7,
            "neon" => 8,
            "rally" => 9,
            "touge" => 10,
            "timeattack" or "attack" => 11,
            "gridarray" or "grid" => 12,
            _ => 4,
        };

        int keyvizStyleValue = keyvizStyle.ToLowerInvariant() switch
        {
              "nailong" => 3,
              "bigfish" => 4,
              "retro" => 5,
              "warmgray" => 6,
              "rose" => 7,
              "apricot" => 8,
              _ => 2,
          };

        // 手写 JSON 而不是引用 AppSettings：验证工具不该依赖被测程序集的内部序列化细节，
        // 而且这样字段改名时能立刻暴露（读不到就会走默认值，现象明显）。
        //
        // EnableRedlineCalibration 必须 false：开着的话红区是**学习出来的**，
        // 而所有用例共用同一个 HUD 实例、学习数据会在用例之间累积。
        // 实测加了一个 9 档 7200 转的预热帧，MaxWotRpm 从 6000 涨到 7200，
        // 红区 0.75 → 0.90，classic 转速条的 yellowStart 从 0.65 跳到 0.80，
        // 直接把一个 75% 转速的用例从黄画成青 —— 用例输入没变，颜色却变了。
        // 外观基线必须是**确定值**才能当回归基准，所以这里关掉；
        // 红区绘制本身由 ShiftPointLearner 的单测覆盖，不靠截图。
        string json = $$"""
        {
          "TelemetryIp": "127.0.0.1",
          "TelemetryPort": 23333,
          "HotkeyText": "F3",
          "ShowPerformancePanel": true,
          "InstrumentStyle": {{styleValue}},
          "EnableRedlineCalibration": false,
          "ShiftHintStyle": 0,
          "ShowTirePanel": true,
          "ShowPerfPanel": false,
          "ShowKeyVizPanel": {{(keyviz ? "true" : "false")}},
          "KeyVizStyle": {{keyvizStyleValue}},
          "PerfLogEnabled": true,
          "EnableOverspeedSound": false,
          "BasicPanelBackgroundOpacity": 30,
          "HudRefreshRate": {{refreshMode}},
          "AlwaysShowHud": true,
          "HudAspectRatio": 0,
          "CustomAspectWidth": 3440,
          "CustomAspectHeight": 1440
        }
        """;

        File.WriteAllText(path, json);
    }

    /// <summary>
    /// 递归清掉目录下所有文件的 Zone.Identifier 备用流。
    /// 只对验证用的工作副本调用，绝不碰原始程序目录。
    /// </summary>
    private static void UnblockDirectory(string directory)
    {
        foreach (string file in Directory.EnumerateFiles(directory))
        {
            try
            {
                File.Delete(file + ":Zone.Identifier");
            }
            catch (IOException)
            {
                // 删除备用流失败时保留原文件，继续处理其余文件。
            }
            catch (UnauthorizedAccessException)
            {
                // 验证工作副本不可写时跳过，不能阻断后续验证。
            }
        }

        foreach (string sub in Directory.EnumerateDirectories(directory))
        {
            UnblockDirectory(sub);
        }
    }

    /// <summary>
    /// 把主程序的**设置窗口**藏起来（SW_HIDE），让出 HUD 的画面。
    /// <para>
    /// 为什么不用最小化：设置窗口是 WPF 主窗口，最小化会触发关闭逻辑，
    /// 整个应用跟着退出，HUD 也就不存在了。
    /// </para>
    /// <para>
    /// 为什么按「标题 + 属于该进程」找：设置窗口标题就是 `Forza Fat Fish HUD`，
    /// 而 GPU HUD 是 DComp 的 layered window，标题不同（通常是空），
    /// 所以按标题能精确命中设置窗口而不误伤 HUD。
    /// </para>
    /// </summary>
    private static void HideSettingsWindow(Process hud)
    {
        hud.Refresh();
        IntPtr main = hud.MainWindowHandle;
        if (main == IntPtr.Zero)
        {
            Console.WriteLine("  未找到设置窗口，跳过隐藏");
            return;
        }

        if (ShowWindow(main, SwHide))
        {
            Console.WriteLine("  设置窗口已隐藏（HUD 画面不再被遮挡）");
        }
    }

    private const int SwHide = 0;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    /// <summary>
    /// 一边持续发送遥测、一边反复抢前台，直到 HUD 真的报告「显示」。
    /// <para>
    /// 为什么要这样：单纯抢一次前台然后干等是无效的 —— 实测 shifttree 那次
    /// 抢到前台后什么都没做，几十秒内前台就被别的窗口拿回去，HUD 的每秒轮询
    /// 一直判「游戏不在前台」，日志里连一行「显示」都没有。
    /// 持续发包既能保证 HUD 有数据画（`hasPacket`），也让窗口保持活跃。
    /// </para>
    /// </summary>
    private static bool WaitForHudVisibleWhileStreaming(
        Process hud,
        string workDirectory,
        FakeGameWindow gameWindow,
        TelemetrySender sender,
        TelemetryFields fields,
        TimeSpan timeout)
    {
        DateTime deadline = DateTime.Now + timeout;
        DateTime lastSteal = DateTime.MinValue;

        while (DateTime.Now < deadline)
        {
            if (hud.HasExited)
            {
                return false;
            }

            // 每 1.5 秒重新抢一次前台（HUD 的显隐判定是每秒轮询）。
            if ((DateTime.Now - lastSteal).TotalMilliseconds > 1500)
            {
                gameWindow.BringToFront();
                lastSteal = DateTime.Now;
            }

            // 保持数据流：12 帧 ≈ 200ms，然后回去检查状态。
            sender.SendLoop(fields, frames: 12, intervalMs: 16);

            if (IsHudVisibleNow(hud, workDirectory))
            {
                return true;
            }
        }

        return IsHudVisibleNow(hud, workDirectory);
    }

    /// <summary>
    /// 轮询 HUD 的日志，确认它最近一条显隐记录是「显示」。
    /// <para>
    /// 为什么读日志而不是查窗口：GPU HUD 是 DirectComposition 的 layered window，
    /// 它「显示」与否由 HUD 内部 `SetVisible` 决定，`IsWindowVisible` 对它并不可靠。
    /// 日志里那行 `GPU HUD 显示：…` 才是源码里的真实结论。
    /// </para>
    /// </summary>
    private static bool WaitForHudVisible(Process hud, string workDirectory, TimeSpan timeout)
    {
        DateTime deadline = DateTime.Now + timeout;
        string logDirectory = Path.Combine(workDirectory, "logs");

        while (DateTime.Now < deadline)
        {
            if (hud.HasExited)
            {
                return false;
            }

            try
            {
                if (Directory.Exists(logDirectory))
                {
                    FileInfo? latest = new DirectoryInfo(logDirectory)
                        .GetFiles("run-*.log")
                        .OrderByDescending(f => f.LastWriteTime)
                        .FirstOrDefault();

                    if (latest is not null)
                    {
                        using FileStream stream = new(
                            latest.FullName,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete);

                        using StreamReader reader = new(stream);
                        string text = reader.ReadToEnd();

                        // 取最后一条显隐记录，避免「显示过又被隐藏」被误判。
                        int lastShow = text.LastIndexOf("GPU HUD 显示", StringComparison.Ordinal);
                        int lastHide = text.LastIndexOf("GPU HUD 隐藏", StringComparison.Ordinal);
                        if (lastShow >= 0 && lastShow > lastHide)
                        {
                            return true;
                        }
                    }
                }
            }
            catch (IOException)
            {
                // 日志正在被写，下一轮再读。
            }

            Thread.Sleep(250);
        }

        return false;
    }

    /// <summary>读一次日志，判断 HUD 当前是否处于显示态（最多等待 250ms 的日志轮询间隔）。</summary>
    private static bool IsHudVisibleNow(Process hud, string workDirectory)
        => WaitForHudVisible(hud, workDirectory, TimeSpan.FromMilliseconds(1));

    private static Process LaunchHud(string executablePath, string workDirectory)
    {
        ProcessStartInfo startInfo = new()
        {
            FileName = Path.GetFullPath(executablePath),
            WorkingDirectory = workDirectory,

            // **必须是 false**（走 CreateProcess 而不是 ShellExecute）。
            // 用 true 会触发 Windows 的「打开文件 - 安全警告：无法验证发布者」弹窗 ——
            // 实跑时用户被迫手动点「运行」，自动化就断了。
            // CreateProcess 不做那层检查，也不经过 SmartScreen。
            UseShellExecute = false,

            // 主程序把日志写进自己的 logs\ 目录，不需要我们收 stdout；
            // 但**不要重定向**，否则 GUI 进程的管道没人读会阻塞。
            RedirectStandardOutput = false,
            RedirectStandardError = false,
            CreateNoWindow = false,
        };

        Process? process = Process.Start(startInfo);
        if (process is null)
        {
            throw new InvalidOperationException("Process.Start 返回 null");
        }

        return process;
    }

    private static void Shutdown(Process hud)
    {
        try
        {
            if (hud.HasExited)
            {
                return;
            }

            // 先礼后兵：请求关闭主窗口，让它走正常的 OnExit 清理（HUD 窗口、GPU 资源）。
            hud.CloseMainWindow();
            if (!hud.WaitForExit(5000))
            {
                Console.WriteLine("  主窗口未在 5 秒内关闭，强制结束");
                hud.Kill(entireProcessTree: true);
                hud.WaitForExit(3000);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
            or System.Runtime.InteropServices.ExternalException or NotSupportedException)
        {
            Console.Error.WriteLine($"关闭 HUD 失败：{ex.Message}");
        }
    }

    private static void WriteSummary(
        string outputDirectory,
        VerifyOptions options,
        ResourceProbe.ProbeReport report,
        List<CaptureResult> captures,
        ResourceProbe probe)
    {
        string reportPath = Path.Combine(outputDirectory, "report.md");

        using StreamWriter writer = new(reportPath);
        writer.WriteLine("# 验证报告");
        writer.WriteLine();
        writer.WriteLine($"- 样式：`{options.Style}`");
        writer.WriteLine($"- 按键可视化：{(options.KeyViz ? "开" : "关")}");
        if (options.KeyViz)
        {
            writer.WriteLine($"- 按键可视化样式：`{options.KeyVizStyle}`");
        }
        writer.WriteLine($"- 刷新率档位：{options.RefreshMode}");
        writer.WriteLine($"- 程序：`{options.ExecutablePath}`");
        writer.WriteLine($"- 时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        writer.WriteLine($"- 采样：{probe.Samples.Count} 个点 / {options.SampleIntervalMs} ms 间隔");
        writer.WriteLine();

        writer.WriteLine("## 外观用例");
        writer.WriteLine();
        writer.WriteLine("| 用例 | 截屏 | 结果 |");
        writer.WriteLine("|---|---|---|");
        foreach (CaptureResult capture in captures)
        {
            string mark = capture.Success ? "✓" : "✗";
            writer.WriteLine($"| {capture.Name} | `{Path.GetFileName(capture.Path)}` | {mark} {capture.Detail} |");
        }

        writer.WriteLine();
        writer.WriteLine("## 资源趋势");
        writer.WriteLine();
        writer.WriteLine("| 指标 | 单位 | 值 |");
        writer.WriteLine("|---|---|---|");
        foreach (ResourceProbe.Metric metric in report.Metrics)
        {
            writer.WriteLine($"| {metric.Name} | {metric.Unit} | {metric.Value:F2} |");
        }

        writer.WriteLine();
        writer.WriteLine($"**结论：{(report.Pass ? "通过" : "未通过")}** —— {report.Message}");
        writer.WriteLine();
        writer.WriteLine("> 泄漏判定只看 HUD 可见后预热 60 秒的稳态窗口；全程与启动期斜率同时保留。原始采样见 `app-work/resource-samples.csv`。");
        writer.WriteLine("> 私有字节判据：稳态斜率 > 1 MB/分钟、首尾差 > 8 MB、末值不低于峰值 2 MB，三项同时满足才报警。");

        Console.WriteLine();
        Console.WriteLine($"报告：{reportPath}");
        Console.WriteLine($"结论：{(report.Pass ? "通过" : "未通过")} —— {report.Message}");

        foreach (CaptureResult capture in captures)
        {
            Console.WriteLine($"  {(capture.Success ? "✓" : "✗")} {capture.Name}  {capture.Path}");
        }
    }

    private readonly record struct CaptureResult(string Name, string Path, bool Success, string Detail);
}
