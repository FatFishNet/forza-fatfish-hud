namespace ForzaOverlay.Tools.Verify;

using System.Globalization;
using System.IO;

/// <summary>命令行参数。用法见 <see cref="PrintUsage"/>。</summary>
internal sealed class VerifyOptions
{
    public string ExecutablePath { get; private set; } =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "ForzaFatFishHUD.exe"));

    /// <summary>与 snapshot 的 --style 同名，省得记两套名字。</summary>
    public string Style { get; private set; } = "altezza";

    public string OutputDirectory { get; private set; } = "temp/verify";

    public string TelemetryHost { get; private set; } = "127.0.0.1";

    public int TelemetryPort { get; private set; } = 23333;

    /// <summary>启动后等多久再开始截屏：等 GPU 资源、字体、首个窗口就绪。</summary>
    public int WarmupMs { get; private set; } = 3000;

    /// <summary>外观用例跑完后继续采样多少秒，用来观察资源趋势。</summary>
    public int HoldSeconds { get; private set; } = 60;

    /// <summary>是否同时开启「按键可视化」模块（ShowKeyVizPanel）；默认关。</summary>
    public bool KeyViz { get; private set; }

    /// <summary>按键可视化样式：neon / nailong / bigfish / retro / warmgray / rose / apricot；默认 neon。</summary>
    public string KeyVizStyle { get; private set; } = "neon";

    /// <summary>HUD 刷新率档位：0 = 30 FPS、1 = 60 FPS、2 = 以游戏发包为准；默认 0（沿用旧配置）。</summary>
    public int RefreshMode { get; private set; }

    public int SampleIntervalMs { get; private set; } = 1000;

    public bool ShowHelp { get; private set; }

    /// <summary>
    /// 支持的仪表样式名。
    /// <para>
    /// ⚠️ **必须校验**：`Program.cs` 里样式名映射到枚举值时有个 <c>_ =&gt; 4</c> 的兜底（altezza），
    /// 拼错样式名不会报错，而是**静默跑成咬地鲨** —— 2026-12-01 之前就是这种状态。
    /// 实测给 `--style neon` 会跑到 altezza 上，报告里写的还是 "neon"，很容易误判成"新仪表验证过了"。
    /// </para>
    /// </summary>
    private static readonly string[] KnownStyles =
    [
        "classic", "festival", "ghost", "shifttree", "nfs19",
        "altezza", "ring", "driftchain", "neon", "rally", "touge", "timeattack", "gridarray",
    ];

    private static readonly string[] KnownKeyVizStyles =
    [
        "neon", "nailong", "bigfish", "retro", "warmgray", "rose", "apricot",
    ];

    public static VerifyOptions Parse(string[] args)
    {
        VerifyOptions options = new();

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "-h":
                case "--help":
                    options.ShowHelp = true;
                    break;

                case "--exe":
                    options.ExecutablePath = Next(args, ref i);
                    break;

                case "--style":
                    options.Style = Next(args, ref i).ToLowerInvariant();
                    break;

                case "-o":
                case "--out-dir":
                    options.OutputDirectory = Next(args, ref i);
                    break;

                case "--port":
                    options.TelemetryPort = int.Parse(Next(args, ref i), CultureInfo.InvariantCulture);
                    break;

                case "--hold":
                    options.HoldSeconds = int.Parse(Next(args, ref i), CultureInfo.InvariantCulture);
                    break;

                case "--warmup":
                    options.WarmupMs = int.Parse(Next(args, ref i), CultureInfo.InvariantCulture);
                    break;

                case "--sample-ms":
                    options.SampleIntervalMs = int.Parse(Next(args, ref i), CultureInfo.InvariantCulture);
                    break;

                case "--keyviz":
                    options.KeyViz = true;
                    break;

                case "--keyviz-style":
                    options.KeyVizStyle = Next(args, ref i).ToLowerInvariant();
                    options.KeyViz = true;
                    break;

                case "--refresh":
                    options.RefreshMode = int.Parse(Next(args, ref i), CultureInfo.InvariantCulture);
                    break;

                default:
                    throw new ArgumentException($"未知参数：{args[i]}");
            }
        }

        // 拼错的样式名必须当场报错，不能让它静默退回默认样式。
        if (!KnownStyles.Contains(options.Style, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"未知的仪表样式：{options.Style}（可用：{string.Join(" / ", KnownStyles)}）");
        }

        if (options.RefreshMode is < 0 or > 2)
        {
            throw new ArgumentException($"未知的刷新率档位：{options.RefreshMode}（可用：0 / 1 / 2）");
        }

        if (!KnownKeyVizStyles.Contains(options.KeyVizStyle, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"未知的按键可视化样式：{options.KeyVizStyle}（可用：{string.Join(" / ", KnownKeyVizStyles)}）");
        }

        return options;
    }

    private static string Next(string[] args, ref int index)
    {
        if (index + 1 >= args.Length)
        {
            throw new ArgumentException($"参数 {args[index]} 缺少值");
        }

        return args[++index];
    }

    public static void PrintUsage()
    {
        Console.WriteLine("""
        用法：verify --exe <ForzaFatFishHUD.exe> [--style <名>] [-o <输出目录>] [选项]

        --exe <路径>       被测程序（默认取本工具目录下的 ForzaFatFishHUD.exe）
        --style <名>       仪表样式：classic / festival / shifttree / nfs19 /
                           altezza / ring / driftchain / neon / rally / touge / timeattack / gridarray（默认 altezza）
        -o, --out-dir      输出目录（默认 temp/verify），截图与 report.md 都写在这里
        --port <端口>      遥测 UDP 端口（默认 23333）
        --warmup <毫秒>    启动后预热时间（默认 3000）
        --hold <秒>        外观用例之后的额外采样时长（默认 60）
        --sample-ms <毫秒> 采样间隔（默认 1000）
        --keyviz           同时开启「按键可视化」模块（ShowKeyVizPanel=true）
        --keyviz-style <名> 按键可视化样式：neon / nailong / bigfish / retro / warmgray / rose / apricot（默认 neon；隐含 --keyviz）
        --refresh <档位>   HUD 刷新率：0 = 30 FPS / 1 = 60 FPS / 2 = 以游戏发包为准（默认 0）
        -h, --help         显示本帮助

        示例：
          verify --exe src\ForzaOverlay.App\bin\Debug\net8.0-windows\ForzaFatFishHUD.exe --style ring
          verify --style ring --hold 180 -o temp\verify-ring

        说明：
          本工具会伪造一个标题含 Forza Horizon 的窗口让 HUD 显示，不需要真游戏。
          它在输出目录里复制一份独立的 app-work\，不会碰你的 config / data / logs。
        """);
    }
}
