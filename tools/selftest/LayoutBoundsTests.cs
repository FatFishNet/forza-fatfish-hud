namespace ForzaOverlay.Tools.Selftest;

using System.Reflection;
using ForzaOverlay.Core.Configuration;

/// <summary>
/// C3：布局默认值在 16:9 下不越界。
/// <para>
/// 这条是被真实事故逼出来的：漂移锁链初版把 `Y` 当成「模块中心」填了 0.70，
/// 而 `Y` 只定位**顶边**，模块高度随宽度缩放 ——
/// 实测下边缘 <c>0.70 + 0.23 × 1.778 × (289/304) = 1.089</c>，
/// 底部 8.9% 直接跑出屏幕（用户实机发现）。东京霓虹更是按长条表经验填 0.62，
/// 下边缘到 1.682，表盘一半在屏幕外。
/// </para>
/// <para>
/// 公式：<c>下边缘 = Y + WR × (16/9) × 基准高/基准宽</c>；
/// 右边 <c>= X + WR</c>。本项目**只对 16:9 负责**
/// （2026-12-01 用户拍板、2026-12-02 再次确认），其余 5 个比例档不测。
/// </para>
/// <para>
/// 用反射遍历 <see cref="HudLayoutProfile"/> 与 <see cref="HudLayoutDefaults"/>，
/// **以后新增仪表自动纳入**，不用记得回来补一条。
/// </para>
/// </summary>
internal static class LayoutBoundsTests
{
    /// <summary>16:9 的视口宽高比。</summary>
    private const double ViewportAspect = 16.0 / 9.0;

    public static void RunAll()
    {
        Harness.Case("C3 布局：全部模块默认布局在 16:9 下不越界", AllDefaultsFitIn16By9);
        Harness.Case("C3 布局：基准宽高比非零、宽比在合法区间", BaseSizesSane);
    }

    /// <summary>
    /// 每个默认布局的右边与下边缘都必须 ≤ 1.0。
    /// <para>
    /// ⚠️ 断言要有区分度：把 <see cref="HudLayoutDefaults.GridArrayDefault"/> 的 Y 改回
    /// 「凭感觉」的 0.70（下边缘 0.9855 还在屏内），这条**不会**红；
    /// 改成漂移锁链当年那个 0.70 + 长条基准才算越界。所以本条钉住的是
    /// **下边缘 ≤ 1.0 这个硬边界**，不是「数值必须等于某个具体值」。
    /// </para>
    /// </summary>
    private static void AllDefaultsFitIn16By9()
    {
        List<string> overflows = [];

        foreach ((string name, HudModuleLayout layout, double baseWidth, double baseHeight) in EnumerateDefaults())
        {
            double ratio = layout.WidthRatio * ViewportAspect * (baseHeight / baseWidth);
            double right = layout.X + layout.WidthRatio;
            double bottom = layout.Y + ratio;

            if (right > 1.0 + 1e-9)
            {
                overflows.Add($"{name} 右边 {right:F4}");
            }

            if (bottom > 1.0 + 1e-9)
            {
                overflows.Add($"{name} 下边缘 {bottom:F4}（Y={layout.Y} WR={layout.WidthRatio}）");
            }

            if (layout.X < 0 || layout.Y < 0)
            {
                overflows.Add($"{name} 坐标为负 X={layout.X} Y={layout.Y}");
            }
        }

        Harness.True(
            overflows.Count == 0
                ? "16:9 下全部模块在屏内"
                : "16:9 下越界：" + string.Join("；", overflows),
            overflows.Count == 0);
    }

    /// <summary>基准尺寸必须是正数，宽比必须落在 <see cref="HudLayoutDefaults"/> 声明的区间。</summary>
    private static void BaseSizesSane()
    {
        List<string> bad = [];

        foreach ((string name, _, double baseWidth, double baseHeight) in EnumerateDefaults())
        {
            if (baseWidth <= 0 || baseHeight <= 0)
            {
                bad.Add($"{name} 基准 {baseWidth}×{baseHeight}");
            }
        }

        foreach ((string name, HudModuleLayout layout, _, _) in EnumerateDefaults())
        {
            if (layout.WidthRatio < HudLayoutDefaults.MinWidthRatio
                || layout.WidthRatio > HudLayoutDefaults.MaxWidthRatio)
            {
                bad.Add($"{name} 宽比 {layout.WidthRatio} 越界");
            }
        }

        Harness.True(
            bad.Count == 0 ? "基准与宽比全部合法" : string.Join("；", bad),
            bad.Count == 0);
    }

    /// <summary>
    /// 常量名与布局名对不上的模块。只有这一处不一致：
    /// 布局属性叫 `ShiftHintRgb3Layout`（按样式变体命名），
    /// 基准常量却是 `ShiftHintWidth / ShiftHintHeight`（按模块命名）。
    /// </summary>
    private static readonly Dictionary<string, string> ConstantAliases = new(StringComparer.Ordinal)
    {
        ["ShiftHintRgb3"] = "ShiftHint",
    };

    /// <summary>
    /// 枚举 <c>XxxDefault()</c> 静态方法，按名字去 <see cref="HudLayoutProfile"/> 里找
    /// 同前缀的 `XxxLayout` 属性拿基准宽高 —— 两边都靠命名约定对齐。
    /// </summary>
    private static IEnumerable<(string Name, HudModuleLayout Layout, double BaseWidth, double BaseHeight)> EnumerateDefaults()
    {
        MethodInfo[] factories = typeof(HudLayoutDefaults)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name.EndsWith("Default", StringComparison.Ordinal) && m.ReturnType == typeof(HudModuleLayout))
            .OrderBy(m => m.Name, StringComparer.Ordinal)
            .ToArray();

        foreach (MethodInfo factory in factories)
        {
            string module = factory.Name[..^"Default".Length];
            HudModuleLayout layout = (HudModuleLayout)factory.Invoke(null, null)!;
            string constantStem = ConstantAliases.TryGetValue(module, out string? alias) ? alias : module;

            // 基准宽高常量按「模块名 + Width/Height」命名。
            double baseWidth = ReadConst(constantStem + "Width");
            double baseHeight = ReadConst(constantStem + "Height");

            yield return (module, layout, baseWidth, baseHeight);
        }
    }

    /// <summary>读 <see cref="HudLayoutDefaults"/> 上的 `public const double` 常量；缺失时返回 0（由断言报出来）。</summary>
    private static double ReadConst(string name)
    {
        FieldInfo? field = typeof(HudLayoutDefaults).GetField(
            name,
            BindingFlags.Public | BindingFlags.Static | BindingFlags.IgnoreCase);

        return field?.GetValue(null) is double value ? value : 0d;
    }
}
