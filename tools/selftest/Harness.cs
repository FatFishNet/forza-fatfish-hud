namespace ForzaOverlay.Tools.Selftest;

using System.Diagnostics.CodeAnalysis;

/// <summary>
/// 极简断言与用例容器。
/// <para>
/// 存在的理由：<c>dotnet test</c> 要求独立的测试程序集 + 三个 NuGet 包
/// （xunit / Microsoft.NET.Test.Sdk / xunit.runner.visualstudio），
/// 而本项目除 Vortice / NHotkey 外零 NuGet 依赖 —— 为跑几条纯函数断言引入测试框架不划算。
/// 这里自造 runner，与 <c>tools/judge.py --self-check</c> 是同一个路数：自造断言 + exit code 判定。
/// </para>
/// </summary>
internal static class Harness
{
    private static readonly List<string> Failures = [];

    public static int Passed { get; private set; }

    public static int Failed => Failures.Count;

    /// <summary>跑一个用例。用例内部抛异常等同于失败，不让一条炸掉整轮。</summary>
    [SuppressMessage("Reliability", "CA1031", Justification = "测试运行器必须记录任意用例异常并继续")]
    public static void Case(string name, Action body)
    {
        int before = Failures.Count;
        try
        {
            body();
        }
        catch (Exception ex)
        {
            Failures.Add($"{name} → 抛异常 {ex.GetType().Name}: {ex.Message}");
        }

        // 用例里可能连续断言多次，只要有一条不过就算这个用例失败。
        if (Failures.Count == before)
        {
            Passed++;
            Console.WriteLine($"  [OK]   {name}");
        }
        else
        {
            Console.WriteLine($"  [FAIL] {name}");
            for (int i = before; i < Failures.Count; i++)
            {
                Console.WriteLine($"           {Failures[i]}");
            }
        }
    }

    public static void Equal(string what, double actual, double expected, double tolerance = 1e-6)
    {
        if (double.IsNaN(actual) || Math.Abs(actual - expected) > tolerance)
        {
            Failures.Add($"{what}：期望 {expected:R}，实际 {actual:R}（容差 {tolerance:0.###e+0}）");
        }
    }

    public static void Equal(string what, int actual, int expected)
    {
        if (actual != expected)
        {
            Failures.Add($"{what}：期望 {expected}，实际 {actual}");
        }
    }

    public static void True(string what, bool condition)
    {
        if (!condition)
        {
            Failures.Add($"{what}：期望为真，实际为假");
        }
    }

    public static void False(string what, bool condition)
    {
        if (condition)
        {
            Failures.Add($"{what}：期望为假，实际为真");
        }
    }
}
