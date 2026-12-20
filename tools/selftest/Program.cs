namespace ForzaOverlay.Tools.Selftest;

using System.Diagnostics.CodeAnalysis;

/// <summary>
/// C1 单元自检入口：跑纯逻辑断言，用 exit code 报告结果。
/// <para>
/// 用法：<c>dotnet run --project tools/selftest</c>（通过 exit 0 / 失败 exit 1）。
/// 不启动程序、不跑 GPU、不碰 app-work\ —— 只需要一个临时目录。
/// </para>
/// </summary>
internal static class Program
{
    [SuppressMessage("Reliability", "CA1031", Justification = "自检入口必须记录任意未处理异常并以退出码2报告")]
    private static int Main(string[] args)
    {
        // Windows 控制台默认 GBK，中文用例名会抛 UnicodeEncodeError 等价问题；
        // 与 tools/judge.py 里 `sys.stdout.reconfigure(encoding="utf-8")` 同一个理由。
        try
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
        }
        catch (IOException)
        {
            // 输出被重定向到不支持设置编码的通道时忽略，不影响判定。
        }

        if (args.Length > 0 && (args[0] is "-h" or "--help"))
        {
            PrintUsage();
            return 0;
        }

        try
        {
            LearnerTests.RunAll();
            Console.WriteLine();
            Console.WriteLine("C2 单元自检：配置升级兼容性");
            Console.WriteLine();
            ConfigCompatTests.RunAll();
            Console.WriteLine();
            Console.WriteLine("C3 单元自检：默认布局 16:9 边界");
            Console.WriteLine();
            LayoutBoundsTests.RunAll();
            Console.WriteLine();
            Console.WriteLine("C4 单元自检：更新下载源解析");
            Console.WriteLine();
            UpdateSourceTests.RunAll();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("自检异常终止：" + ex);
            return 2;
        }

        // 总数必须在这里统一汇总：LearnerTests.RunAll 内部那份「结果：N 通过」只算 C1，
        // 加了 C2 之后它还打印旧数字，看着像 C2 的用例没跑（实测过）。
        Console.WriteLine();
        Console.WriteLine($"总计：{Harness.Passed} 通过 / {Harness.Failed} 失败（共 {Harness.Passed + Harness.Failed} 条）");

        bool ok = Harness.Failed == 0;
        Console.WriteLine(ok ? "结论：全部通过" : "结论：存在失败用例");
        return ok ? 0 : 1;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
        用法：dotnet run --project tools/selftest

        跑 ForzaOverlay.Core 里不依赖绘制的纯逻辑断言（当前是 ShiftPointLearner）。
        通过 exit 0，有失败 exit 1，自检器本身炸了 exit 2。

        本工具只引用 ForzaOverlay.Core（不引 App、不用 WPF / Vortice），
        全量重建约 1.3 秒 —— 比走 tools/snapshot 那条链（连带 WPF，约 2.3 秒）快得多。

        为什么不接 dotnet test：那要新加 xunit / Microsoft.NET.Test.Sdk /
        xunit.runner.visualstudio 三个 NuGet 包，而本项目除 Vortice / NHotkey 外零依赖。
        自造断言多写几十行，换来不破零依赖。
        """);
    }
}
