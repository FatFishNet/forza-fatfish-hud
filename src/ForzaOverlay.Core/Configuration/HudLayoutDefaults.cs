namespace ForzaOverlay.Core.Configuration;

public static class HudLayoutDefaults
{
    public const double PerformanceWidth = 820;
    public const double PerformanceHeight = 150;

    public const double TireWidth = 220;
    public const double TireHeight = 212;

    public const double PerfWidth = 200;
    public const double PerfHeight = 140;

    /// <summary>按键可视化基准：原型 <c>temp/按键可视化-霓虹.html</c> 的 SVG viewBox 740×254。</summary>
    public const double KeyVizWidth = 740;
    public const double KeyVizHeight = 254;

    public const double FestivalWidth = 420;
    public const double FestivalHeight = 238;

    public const double ShiftTreeWidth = 820;
    public const double ShiftTreeHeight = 320;

    public const double ShiftHintWidth = 120;
    public const double ShiftHintHeight = 40;

    // 仿NFS19：主表 + 左侧增压小表。基准取图形实际包围盒（590.16×405.72）
    // 四边各留 5px 安全边距后向上取整，避免布局编辑器的框比图形大一圈。
    public const double Nfs19Width = 601;
    public const double Nfs19Height = 416;

    // 咬地鲨三表：左侧转速表 + 中间双单位速度表 + 三小表。
    // 原型画布 1440×720，图形实际包围盒 1043.4×711.4，四边各加 5px 后向上取整，
    // 同样是为了让布局编辑器的框紧贴图形。
    public const double AltezzaWidth = 1054;
    public const double AltezzaHeight = 722;

    // 极简弧环：单表圆形，原型画布 380×380 但图形包围盒只有 302×320，
    // 四边各留 5px 安全边距后基准取 312×330（内部坐标仍是原型原值，靠 ContentShift 平移）。
    public const double RingWidth = 312;
    public const double RingHeight = 330;

    // 漂移锁链：单表圆形（同批第 5 款）。增压读数上移 20px 后包围盒为 294×279，
    // 四边各留 5px 得 304×289（内部坐标仍是原型原值，靠 ContentShift(-40,-36) 平移）。
    public const double DriftChainWidth = 304;
    public const double DriftChainHeight = 289;

    /// <summary>东京霓虹：原型盘面直径 292（R=146），四边各 5px → 302×302 正方形。</summary>
    public const double TokyoNeonWidth = 302;
    public const double TokyoNeonHeight = 302;

    /// <summary>Rally King 基准：内容包围盒 416×294 + 各边 5px 安全边距 = 426×304。</summary>
    public const double RallyKingWidth = 426;
    public const double RallyKingHeight = 304;

    /// <summary>
    /// 峠道 JDM 基准：内容包围盒 406.32×286 + 各边 5px 安全边距 → 416.32×296，向上取整 417×296。
    /// 内容下界取增压读数（<c>by + BR + 13</c> 再下探半个字高），左界是左移后的增压小表。
    /// </summary>
    public const double TougeJdmWidth = 417;
    public const double TougeJdmHeight = 296;

    /// <summary>
    /// Time Attack 基准：内容包围盒 **320×284.75**（彗星头辉光外扩 x[30,350]、
    /// 虚线环下沿 y=302.75）+ 四边各 6px 向上取整 = **332×297**。
    /// <para>
    /// 用户要求「每边多给 5 像素留空」，但实测 5px 时右边缘会露出抗锯齿孤立像素，
    /// 取 6px 完全吸收。
    /// </para>
    /// </summary>
    public const double TimeAttackWidth = 332;
    public const double TimeAttackHeight = 297;

    /// <summary>
    /// 格阵 GRID-6 基准：原型画布 760×315、内容包围盒 742×298，
    /// 按用户要求**等比缩到高度 240** → 宽 742 × (240/297.9) = 597.9，向上取整 **598×240**。
    /// <para>
    /// ⚠️ 基准**不是原型画布 760×315** —— 照搬画布会像 Time Attack 那样把右侧内容裁掉。
    /// </para>
    /// </summary>
    public const double GridArrayWidth = 598;
    public const double GridArrayHeight = 240;

    public const double MinWidthRatio = 0.03;
    public const double MaxWidthRatio = 1.0;

    public static readonly string[] AspectNames =
        ["16:9", "16:10", "21:9", "32:9", "48:9", "自定义"];

    public static double AspectRatio(int index, int customWidth, int customHeight)
    {
        return index switch
        {
            1 => 16.0 / 10.0,
            2 => 21.0 / 9.0,
            3 => 32.0 / 9.0,
            4 => 48.0 / 9.0,
            5 => customWidth > 0 && customHeight > 0
                ? (double)customWidth / customHeight
                : 16.0 / 9.0,
            _ => 16.0 / 9.0,
        };
    }

    // 以下布局默认值取自 2026-11-10 实机调校后的 16:9 配置，作为全部比例档的出厂布局。

    public static HudModuleLayout FestivalDefault()
    {
        return new HudModuleLayout { X = 0.6844, Y = 0.6759, WidthRatio = 0.2888 };
    }

    public static HudModuleLayout ShiftTreeDefault()
    {
        return new HudModuleLayout { X = 0.3005, Y = 0.6632, WidthRatio = 0.3996 };
    }

    public static HudModuleLayout PerformanceDefault()
    {
        return new HudModuleLayout { X = 0.2592, Y = 0.7794, WidthRatio = 0.4654 };
    }

    public static HudModuleLayout TireDefault()
    {
        return new HudModuleLayout { X = 0.0167, Y = 0.3286, WidthRatio = 0.1102 };
    }

    public static HudModuleLayout PerfDefault()
    {
        return new HudModuleLayout { X = 0.8474, Y = 0.3921, WidthRatio = 0.1437 };
    }

    /// <summary>
    /// 按键可视化默认位置：**16:9 底部居中**，宽比 0.30（1920 宽下约 576px）。
    /// <para>
    /// X 由「居中」直接推出：<c>X = (1 − WR) / 2</c> = 0.35。
    /// </para>
    /// <para>
    /// ⚠️ **Y 必须按公式倒推**（Y 只定位顶边，模块高度随宽度缩放）：
    /// 下边缘 = Y + WR × (视口宽/视口高) × 基准高/基准宽
    /// = Y + 0.30 × 1.778 × (254/740) = Y + 0.1831（16:9）
    /// 取 Y = **0.787** → 下边缘 0.970，与其它底部模块同档。
    /// </para>
    /// </summary>
    public static HudModuleLayout KeyVizDefault()
    {
        return new HudModuleLayout { X = 0.35, Y = 0.787, WidthRatio = 0.30 };
    }

    public static HudModuleLayout ShiftHintRgb3Default()
    {
        return new HudModuleLayout { X = 0.4326, Y = 0.1736, WidthRatio = 0.1237 };
    }

    public static HudModuleLayout Nfs19Default()
    {
        return new HudModuleLayout { X = 0.6875, Y = 0.6113, WidthRatio = 0.2946 };
    }

    // 三表集群比单表宽得多，0.34 在 1920 宽下约 653px；
    // X 取 0.42 让它在底部偏右（用户要求"底部靠右一点"）。
    public static HudModuleLayout AltezzaDefault()
    {
        return new HudModuleLayout { X = 0.42, Y = 0.55, WidthRatio = 0.34 };
    }

    // 单表圆形（312×330）。0.24 在 1920 宽下约 461px；放右下区域，与 GHOST 错开。
    public static HudModuleLayout RingDefault()
    {
        return new HudModuleLayout { X = 0.715, Y = 0.42, WidthRatio = 0.24 };
    }

    // 漂移锁链基准 304×289，比极简弧环略小。0.23 在 1920 宽下约 442px。
    //
    // ⚠️ **Y 不能凭感觉写**：Y 只定位顶边，而模块高度是随宽度缩放的 ——
    //   屏上下边缘 = Y + WidthRatio × (视口宽/视口高) × 基准高/基准宽
    //   = Y + 0.23 × 1.778 × (289/304) = Y + 0.389（16:9）
    // 初版误取 Y=0.70 导致下边缘 1.089，底部被切掉 8.9%（用户实机发现跑出屏幕）。
    // 安全上限 = 1 − 0.389 = 0.611；这里取 0.58，下边缘 0.969，
    // 与 NFS19(0.974) / 咬地鲨(0.971) / GHOST(0.967) 同档。
    public static HudModuleLayout DriftChainDefault()
    {
        return new HudModuleLayout { X = 0.715, Y = 0.58, WidthRatio = 0.23 };
    }

    /// <summary>
    /// 东京霓虹基准 302×302（正方形），参数由 <c>tools/layout_solve.py</c> 反推。
    /// <para>
    /// X / WidthRatio 取 0.715 / 0.26 —— 1920 宽下约 499px。
    /// **不要凭空填**：实测我曾按长条表的经验填 0.62，
    /// 下边缘直接到 1.682，表盘一半在屏幕外。
    /// </para>
    /// <para>
    /// ⚠️ **Y 必须按公式倒推**（Y 只定位顶边）：
    /// 下边缘 = Y + WR × (视口宽/视口高) × 基准高/基准宽
    /// = Y + 0.26 × 1.778 × (302/302) = Y + 0.462（16:9）
    /// 要下边缘 ≤ 1.0 → Y ≤ 0.538。这里取 **0.50**，下边缘 0.962，
    /// 与漂移锁链(0.969) / NFS19(0.974) 同档。
    /// </para>
    /// <para>
    /// 本项目**只按 16:9 适配**（2026-12-01 用户拍板，2026-12-02 再次确认）；
    /// 21:9 下会越界属已知情况，现有 8 个模块同样如此（实测 7/8 越界）。
    /// 见 <c>AGENTS.md</c> 红线「只对 16:9 负责」—— 其余比例档不修不测。
    /// </para>
    /// </summary>
    public static HudModuleLayout TokyoNeonDefault()
    {
        return new HudModuleLayout { X = 0.715, Y = 0.50, WidthRatio = 0.26 };
    }

    /// <summary>
    /// Rally King 默认位置：**右下角**，宽比按 505/1920 ≈ 0.26 起步。
    /// <para>
    /// 2026-12-02 用户要求从小改到右下角（原来在左下角 0.03 / 0.66）。
    /// 坐标与 <see cref="TougeJdmDefault"/> 同一档 0.70 / 0.64 —— 两者基准高宽比接近
    /// （426×304 vs 417×296），下边缘都落在 0.968~0.970，不会贴底。
    /// </para>
    /// <para>
    /// ⚠️ **Y 必须按公式倒推**（Y 只定位顶边，模块高度随宽度缩放）：
    /// 下边缘 = Y + WR × (视口宽/视口高) × 基准高/基准宽
    /// = Y + 0.26 × 1.778 × (304/426) = Y + 0.3299（16:9）
    /// 取 Y=0.64 → 下边缘 0.9699。
    /// </para>
    /// <para>
    /// 只影响新建配置与从未存过该模块的档位；用户已保存的位置不受影响。
    /// </para>
    /// </summary>
    public static HudModuleLayout RallyKingDefault()
    {
        return new HudModuleLayout { X = 0.70, Y = 0.64, WidthRatio = 0.26 };
    }

    /// <summary>
    /// 峠道 JDM 默认位置：右下角，基准 417×296 同样取 WR=0.26，
    /// 1920 宽下约 499px。
    /// <para>
    /// ⚠️ **Y 必须按公式倒推**（Y 只定位顶边，模块高度随宽度缩放）：
    /// 下边缘 = Y + WR × (视口宽/视口高) × 基准高/基准宽
    /// = Y + 0.26 × 1.778 × (296/417) = Y + 0.3281（16:9）
    /// 要下边缘 ≤ 1.0 → **Y ≤ 0.6719**。这里取 <b>0.64</b>，下边缘 0.9681，
    /// 与漂移锁链(0.969) / Rally King(0.988) 同档。
    /// </para>
    /// </summary>
    public static HudModuleLayout TougeJdmDefault()
    {
        return new HudModuleLayout { X = 0.70, Y = 0.64, WidthRatio = 0.26 };
    }

    /// <summary>
    /// Time Attack 默认位置：**右下角**（2026-12-02 用户指定），基准 330×295。
    /// <para>
    /// X / WidthRatio 取 0.715 / 0.26 —— 与同样位于右下角的 **东京霓虹**（0.715 / 0.26）
    /// 完全对齐，1920 宽下约 499px。
    /// </para>
    /// <para>
    /// ⚠️ **Y 必须按公式倒推**（Y 只定位顶边，模块高度随宽度缩放）：
    /// 下边缘 = Y + WR × (视口宽/视口高) × 基准高/基准宽
    /// = Y + 0.26 × 1.778 × (295/330) = Y + 0.4130（16:9）
    /// 要下边缘 ≤ 1.0 → Y ≤ 0.5870。这里取 **0.55**，下边缘 0.9630，
    /// 与东京霓虹(0.962) / 峠道 JDM(0.968) 同档。
    /// </para>
    /// </summary>
    public static HudModuleLayout TimeAttackDefault()
    {
        return new HudModuleLayout { X = 0.715, Y = 0.55, WidthRatio = 0.26 };
    }

    /// <summary>
    /// 格阵 GRID-6 默认位置：**16:9 中下方居中**（2026-12-03 用户指定），基准 598×240。
    /// <para>
    /// X 由「居中」直接推出：<c>X = (1 − WR) / 2</c> = (1 − 0.40) / 2 = **0.30**。
    /// </para>
    /// <para>
    /// ⚠️ **Y 必须按公式倒推**（Y 只定位顶边，模块高度随宽度缩放）：
    /// 下边缘 = Y + WR × (视口宽/视口高) × 基准高/基准宽
    /// = Y + 0.40 × 1.778 × (240/598) = Y + 0.2855（16:9）
    /// 要下边缘 0.97 → Y = **0.6856**，与 NFS19(0.974) / 咬地鲨(0.971) 同档。
    /// </para>
    /// <para>
    /// 1920 宽下约 768×307px，占屏高 28.4%。这是全项目最宽的一款（第二是 SHIFT TREE 820 基准但只开 0.3996）。
    /// </para>
    /// </summary>
    public static HudModuleLayout GridArrayDefault()
    {
        return new HudModuleLayout { X = 0.30, Y = 0.6856, WidthRatio = 0.40 };
    }
}
