using System.Globalization;
using System.Numerics;
using ForzaOverlay.Core.Configuration;
using ForzaOverlay.Core.Learning;
using ForzaOverlay.Core.Telemetry;
using Vortice;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;

namespace ForzaOverlay.App.Rendering;

/// <summary>
/// 东京霓虹（FH6 风格）单表渲染器：青外环 + 品红转速弧 + 中央大档位/车速 + 盘内城市剪影。
/// 几何来自原型 <c>temp/东京霓虹.html</c>（同批 6 款里的第 6 款）。
/// <para>
/// 原型画布 380×380、圆心 (190,176)、R=146。盘面直径 292，
/// 按项目惯例四边各加 5px 后对外基准取 <b>302×302</b>（正方形），
/// 内部坐标仍是原型原值，靠 <see cref="ShiftX"/> / <see cref="ShiftY"/> 平移吸收。
/// </para>
/// <para>
/// 角度制跟咬地鲨 / ES / 极简弧环 / 漂移锁链同系：<c>0° = 正右</c>、y 轴向下，
/// <see cref="PointOn"/> 用 <c>cos/sin</c>。不要和仿NFS19 / SHIFT TREE 的「0° 正上」混用。
/// </para>
/// <para>
/// 配色是 <see cref="Ui.RpmColorScale"/> 的**第六个例外**：原型规定非红区品红 <c>#ff2d95</c>、
/// 进红区后**整段换淡黄</c> <c>#ffe9a8</c>，不是渐变也不是三段式。
/// </para>
/// </summary>
internal sealed class TokyoNeonScene : IDisposable
{
    // ── 基准与坐标 ──

    /// <summary>对外基准宽：原型盘面直径 292 + 左右各 5px 安全边距。</summary>
    internal const float BaseWidth = 302f;

    /// <summary>对外基准高：正方形，与宽相同。</summary>
    internal const float BaseHeight = 302f;

    /// <summary>
    /// 内容平移量：原型内容左上角 (44,30) 平移到基准的 (5,5)。
    /// 由 <c>tools/layout_solve.py --content 292x292 --shift-from 44,30</c> 算出。
    /// </summary>
    private const float ShiftX = -39f;
    private const float ShiftY = -25f;

    /// <summary>原型圆心 (190,176) 平移到基准坐标后落在 (151,151)，正好是基准中心。</summary>
    private const float Cx = 190f + ShiftX;
    private const float Cy = 176f + ShiftY;

    // ── 弧与刻度（原型值，1:1 不缩放）──

    /// <summary>外环半径（原型 R=146）。</summary>
    private const float DialR = 146f;

    /// <summary>转速弧半径 = R - 12 = 134（原型 <c>R - 12</c>）。</summary>
    private const float ArcR = DialR - ArcInsetValue;

    private const float ArcInsetValue = 12f;

    /// <summary>转速弧线宽（原型 8）。比漂移锁链的 9 略细。</summary>
    private const float ArcWidth = 8f;

    /// <summary>刻度起点半径（原型 124）。</summary>
    private const float TickR = 124f;

    private const float TickLenMajor = 8f;
    private const float TickLenMinor = 4f;

    /// <summary>数字圈半径（原型 102）。</summary>
    private const float NumR = 102f;

    /// <summary>
    /// 每几个小格一根大刻度。刻度总格数由量程推导（<c>千转数 × 本值</c>），**不写死** ——
    /// 见 <see cref="DrawTicks"/>。
    /// </summary>
    private const int TickMajorEvery = 2;

    /// <summary>表盘起始角：135°（左下），与原型 <c>A0 = Math.PI * 0.75</c> 一致。</summary>
    private const float StartAngleDeg = 135f;

    /// <summary>扫掠角 270°，与原型 <c>SW = Math.PI * 1.5</c> 一致。</summary>
    private const float SweepDeg = 270f;

    /// <summary>
    /// 扫描线间距（原型 y += 4）。盘内每 4px 一条 1px 暗线，做 CRT 感。
    /// </summary>
    private const float ScanlineStep = 4f;

    /// <summary>
    /// 城市剪影的楼数。原型用 <c>Math.random()</c> 逐帧生成，
    /// **这里不能随机** —— 每帧重算会让楼群抖动闪烁。
    /// 改成固定种子的确定性分布，形状随内容变但帧间稳定。
    /// </summary>
    private const int SkylineCount = 26;

    // ── 文字位置（相对圆心的原型偏移）──

    private const float RpmLabelDy = -88f;
    private const float HorizonLabelDy = -70f;
    private const float GearNumberDy = -2f;
    private const float SpeedDy = 64f;
    private const float KmhDy = 90f;

    // ── 字号（原型值）──

    private const float TickNumSize = 12f;
    private const float RpmLabelSize = 9f;
    private const float HorizonLabelSize = 11f;
    private const float GearNumberSize = 92f;
    private const float SpeedSize = 44f;
    private const float KmhSize = 11f;

    /// <summary>换挡闪光的衰减速率（原型 <c>flash -= dt * 3.2</c>）。</summary>
    private const float FlashDecayPerSecond = 3.2f;

    // ── 颜色（全部取自原型，见 docs/东京霓虹规格.md §5）──

    /// <summary>
    /// 外环青，原型 <c>rgba(0,229,255,.45)</c>，带呼吸（alpha 随 sin 变化）。
    /// <para>
    /// alpha 由 0.45 降到 **0.33**：实测（flatten 到 <c>#07080d</c> 后）外环平均亮度
    /// 178 vs 设计稿 132，按比例 132/178 ≈ 0.74 折算。
    /// </para>
    /// </summary>
    private static readonly Color4 RingCyan = new(0x00 / 255f, 0xE5 / 255f, 0xFF / 255f, 0.33f);

    /// <summary>转速弧底槽，原型 <c>rgba(255,45,149,.12)</c>。</summary>
    private static readonly Color4 ArcTrack = new(0xFF / 255f, 0x2D / 255f, 0x95 / 255f, 0.12f);

    /// <summary>红区底衬，原型 <c>rgba(255,45,149,.26)</c> —— 比底槽亮，红区没点亮也可见。</summary>
    private static readonly Color4 ArcRedZoneBase = new(0xFF / 255f, 0x2D / 255f, 0x95 / 255f, 0.26f);

    /// <summary>非红区亮色，原型 <c>#ff2d95</c>（品红）。</summary>
    private static readonly Color4 ArcMagenta = new(0xFF / 255f, 0x2D / 255f, 0x95 / 255f, 1f);

    /// <summary>红区内未超转，原型 <c>#ff4fa8</c>。</summary>
    private static readonly Color4 ArcRedPink = new(0xFF / 255f, 0x4F / 255f, 0xA8 / 255f, 1f);

    /// <summary>红区超转，原型 <c>#ffe9a8</c>（淡黄）—— **整段换色**，不是渐变。</summary>
    private static readonly Color4 ArcRedYellow = new(0xFF / 255f, 0xE9 / 255f, 0xA8 / 255f, 1f);

    /// <summary>刻度红，原型 <c>#ff3b5c</c>。</summary>
    private static readonly Color4 TickRed = new(0xFF / 255f, 0x3B / 255f, 0x5C / 255f, 1f);

    /// <summary>
    /// 小刻度青，原型 <c>rgba(0,229,255,.55)</c> × alpha .4。
    /// 实测比设计稿暗 31%（35.7 vs 51.8），把两道 alpha 都提一点：
    /// .55 → .70、.4 → .45，合起来 0.22 → 0.315。
    /// </summary>
    private static readonly Color4 TickMinor = new(0x00 / 255f, 0xE5 / 255f, 0xFF / 255f, 0.70f * 0.45f);

    /// <summary>大刻度青，原型 <c>rgba(0,229,255,.85)</c> × alpha .95。</summary>
    private static readonly Color4 TickMajor = new(0x00 / 255f, 0xE5 / 255f, 0xFF / 255f, 0.95f * 0.95f);

    /// <summary>刻度数字青，原型 <c>#7df9ff</c> × alpha .7。</summary>
    private static readonly Color4 TickNumber = new(0x7D / 255f, 0xF9 / 255f, 0xFF / 255f, 0.7f);

    /// <summary>9 及以后的刻度数字用红，原型 <c>#ff2d95</c> × alpha .7。</summary>
    private static readonly Color4 TickNumberRed = new(0xFF / 255f, 0x2D / 255f, 0x95 / 255f, 0.7f);

    /// <summary>小标签青，原型 <c>#7df9ff</c>。</summary>
    private static readonly Color4 LabelCyan = new(0x7D / 255f, 0xF9 / 255f, 0xFF / 255f, 1f);

    /// <summary>车速数字青（原型带 8 辉光，D2D 里没有 shadowBlur，用双层叠画近似）。</summary>
    private static readonly Color4 SpeedCyan = new(0x7D / 255f, 0xF9 / 255f, 0xFF / 255f, 1f);

    /// <summary>档位白字。</summary>
    private static readonly Color4 GearWhite = new(1f, 1f, 1f, 1f);

    /// <summary>换挡瞬间的青/品红双影。</summary>
    private static readonly Color4 ShiftCyanShadow = new(0x00 / 255f, 0xE5 / 255f, 0xFF / 255f, 0.55f);
    private static readonly Color4 ShiftMagentaShadow = new(0xFF / 255f, 0x2D / 255f, 0x95 / 255f, 0.55f);

    /// <summary>
    /// 品红底光，原型径向渐变 0.30 → 0.10 → 0（再乘 <c>BG_ALPHA=0.6</c>）。
    /// <para>
    /// ⚠️ **实测偏暗，已按量图结果上调**：原型这层是画在**页面背景 <c>#07080d</c>** 上的，
    /// 而我们的盘内实底也是同一个颜色，本来应当等价 —— 但对比图实测
    /// 盘内中部亮度 160.9 vs 设计稿 201.5（差 20%）、下部 84.8 vs 98.1（差 14%）。
    /// 原因是原型的径向渐变半径是 <c>R×1.05</c>、圆心在 <c>cy+R×0.85</c>，
    /// 渐变中心落在盘外很远的地方，D2D 的 <c>RadialGradientBrushProperties</c> 用默认的
    /// <c>GradientOriginOffset = Zero</c> 会让衰减曲线不同。
    /// 这里直接把色标 alpha 乘 1.25 补回来（0.30→0.375）。
    /// </para>
    /// </summary>
    private static readonly Color4 FloorGlowInner = new(0xFF / 255f, 0x2D / 255f, 0x95 / 255f, 0.42f);
    private static readonly Color4 FloorGlowMid = new(0xFF / 255f, 0x2D / 255f, 0x95 / 255f, 0.14f);
    private static readonly Color4 FloorGlowOuter = new(0xFF / 255f, 0x2D / 255f, 0x95 / 255f, 0f);

    /// <summary>
    /// 城市剪影主体。原型 <c>#0a0d16</c> × <c>SKY_ALPHA(.35)</c> × <c>BG_ALPHA(.6)</c> ≈ 0.21。
    /// <para>
    /// **有了盘内实底（<see cref="DiscBase"/>）之后，这个值才成立**。
    /// 没有实底时 0.21 叠在游戏画面上等于看不见（实测 verify 截图只剩纯黑圆），
    /// 那时我一度把它提到 0.72 —— 但那是**修错方向**：
    /// 真正缺的是底色，不是剪影太重。加了实底再按比例量，0.21 与设计稿吻合。
    /// </para>
    /// </summary>
    private static readonly Color4 SkylineBody = new(0x0A / 255f, 0x0D / 255f, 0x16 / 255f, 0.35f * 0.6f);

    /// <summary>剪影窗光（青/品红交替），原型 alpha ≈ .35 × .6。</summary>
    private static readonly Color4 SkylineWindowCyan = new(0x00 / 255f, 0xE5 / 255f, 0xFF / 255f, 0.35f * 0.6f);
    private static readonly Color4 SkylineWindowMagenta = new(0xFF / 255f, 0x2D / 255f, 0x95 / 255f, 0.35f * 0.6f);

    /// <summary>扫描线，原型 <c>rgba(0,0,0,.06)</c> × BG_ALPHA。注意是**黑**，深色盘底上看不出，靠透明度叠加造纹理。</summary>
    private static readonly Color4 ScanlineColor = new(0f, 0f, 0f, 0.06f * 0.6f);

    // ── 状态 ──

    private readonly IDWriteFactory? _dwrite;
    private readonly IDWriteFontCollection? _fonts;
    private readonly string _family;
    private readonly string _gearFamily;

    private readonly IDWriteTextFormat? _tickNumFormat;
    private readonly IDWriteTextFormat? _rpmLabelFormat;
    private readonly IDWriteTextFormat? _horizonFormat;
    private readonly IDWriteTextFormat? _gearNumberFormat;
    private readonly IDWriteTextFormat? _speedFormat;
    private readonly IDWriteTextFormat? _kmhFormat;

    private readonly Dictionary<uint, ID2D1SolidColorBrush> _brushes = [];

    /// <summary>
    /// 城市剪影布局，构造期算一次。
    /// 原型用 <c>Math.random()</c> 生成，这里改成确定性分布 —— 每帧随机会让楼群抖动。
    /// </summary>
    private readonly (float X, float W, float H, float BaseY)[] _skyline;

    private float _flash;
    private int _lastGear = int.MinValue;

    internal TokyoNeonScene(IDWriteFactory? dwrite, IDWriteFontCollection? customFonts)
    {
        _dwrite = dwrite;
        _fonts = customFonts;
        _family = FindFamilyName(customFonts) ?? "Rajdhani";

        // 档位大字必须用 Orbitron —— 设计稿写的是 <c>font: "Orbitron"</c>，
        // 用 Rajdhani 画出来字形偏窄、没有那种科技感（实测对比图能直接看出区别）。
        _gearFamily = FindOrbitronFamily(customFonts) ?? _family;

        _tickNumFormat = CreateFormat(TickNumSize, FontWeight.Bold, _family);
        _rpmLabelFormat = CreateFormat(RpmLabelSize, FontWeight.SemiBold, _family);
        _horizonFormat = CreateFormat(HorizonLabelSize, FontWeight.SemiBold, _family);
        _gearNumberFormat = CreateFormat(GearNumberSize, FontWeight.Bold, _gearFamily);
        _speedFormat = CreateFormat(SpeedSize, FontWeight.Bold, _family);
        _kmhFormat = CreateFormat(KmhSize, FontWeight.Bold, _family);

        _skyline = BuildSkyline();
    }

    /// <summary>档位大字专用字体族（Orbitron）。找不到时退回 Rajdhani。</summary>
    private static string? FindOrbitronFamily(IDWriteFontCollection? collection)
    {
        if (collection is null)
        {
            return null;
        }

        string[] candidates = ["Orbitron", "Orbitron Bold", "Orbitron-Bold"];
        foreach (string candidate in candidates)
        {
            if (collection.FindFamilyName(candidate, out _))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// 建文字格式。**只允许在构造期调用** —— 每帧新建 IDWriteTextFormat 会持续分配。
    /// </summary>
    private IDWriteTextFormat? CreateFormat(float size, FontWeight weight, string family)
    {
        if (_dwrite is null)
        {
            return null;
        }

        IDWriteTextFormat format = _dwrite.CreateTextFormat(
            family, null!, weight, FontStyle.Normal, FontStretch.Normal, size, "zh-CN");

        format.TextAlignment = TextAlignment.Center;
        format.ParagraphAlignment = ParagraphAlignment.Center;
        format.WordWrapping = WordWrapping.NoWrap;
        return format;
    }

    /// <summary>在内置字体集合里找 Rajdhani；名字可能带字重后缀。</summary>
    private static string? FindFamilyName(IDWriteFontCollection? collection)
    {
        if (collection is null)
        {
            return null;
        }

        string[] candidates = ["Rajdhani", "Rajdhani SemiBold", "Rajdhani-SemiBold"];
        foreach (string candidate in candidates)
        {
            if (collection.FindFamilyName(candidate, out _))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// 生成城市剪影布局。原型的做法是每栋楼按「该列在圆内的半弦长」算底边，
    /// 让剪影顶端贴着圆内下部。这里用固定的伪随机序列复刻同样的空间分布，
    /// 但**帧间稳定**（原型是启动时生成一次、之后复用，不是每帧重算 —— 这点必须一致，
    /// 否则楼体会闪烁）。
    /// </summary>
    private static (float X, float W, float H, float BaseY)[] BuildSkyline()
    {
        List<(float X, float W, float H, float BaseY)> buildings = [];

        // 简单线性同余，种子固定 —— 不用 Random 是为了让布局在每次启动时完全一致，
        // 出图对比工具（tools/snapshot）才能拿到确定结果。
        uint seed = 20261125u;
        float Next()
        {
            seed = (seed * 1664525u) + 1013904223u;
            return (seed >> 8) / 16777216f;
        }

        float xStart = Cx - (DialR * 0.96f);
        float xEnd = Cx + (DialR * 0.96f);
        float x = xStart;

        for (int i = 0; i < SkylineCount; i++)
        {
            float maxW = Math.Min(30f, xEnd - x);
            if (maxW < 4f)
            {
                break;
            }

            float w = 14f + (Next() * Math.Min(22f, maxW - 4f));
            float dxC = (x + (w / 2f)) - Cx;
            float halfChord = MathF.Sqrt(Math.Max(0f, (DialR * DialR) - (dxC * dxC)));
            float baseY = Cy + halfChord;
            float h = Math.Min(halfChord * 0.55f, 22f + (Next() * 30f));

            buildings.Add((x, w, h, baseY));
            x += w + 2f + (Next() * 5f);
        }

        return [.. buildings];
    }

    internal void Draw(
        ID2D1RenderTarget target,
        HudModuleLayout layout,
        ForzaDataPacket packet,
        bool hasPacket,
        ShiftPointLearner learner,
        float maxRpm,
        bool useLearnedRedline,
        int viewportX,
        int viewportY,
        int viewportWidth,
        int viewportHeight,
        double deltaSeconds)
    {
        float widthRatio = layout.WidthRatio > 0 ? (float)layout.WidthRatio : 0.26f;
        float scale = Math.Clamp(widthRatio * viewportWidth / BaseWidth, 0.05f, 20f);
        float left = viewportX + (float)(layout.X * viewportWidth);
        float top = viewportY + (float)(layout.Y * viewportHeight);

        float spanRpm = ResolveTachoSpan(maxRpm);
        float redlineRatio = ResolveRedlineRatio(learner, packet, hasPacket, maxRpm, spanRpm, useLearnedRedline);

        float rpmRatio = hasPacket ? Math.Clamp(packet.CurrentEngineRpm / spanRpm, 0f, 1f) : 0f;

        AdvanceFlash(hasPacket ? packet.GearNumber : int.MinValue, deltaSeconds);

        Matrix3x2 caller = target.Transform;
        target.Transform = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(left, top);

        DrawBackdrop(target);
        DrawOuterRing(target, deltaSeconds);
        DrawSpeedArcTrack(target, redlineRatio);
        DrawSpeedArcValue(target, rpmRatio, redlineRatio);
        DrawTicks(target, spanRpm, redlineRatio);
        DrawNumbers(target, spanRpm, redlineRatio);
        DrawStaticLabels(target);
        DrawGearAndSpeed(target, packet, hasPacket);

        target.Transform = caller;
    }

    /// <summary>
    /// 转速量程：按千转向上取整（7500→8 千转），夹在 4~16 之间。
    /// 原型写死 9000，接遥测必须自适应 —— 与 ES / 咬地鲨 / 极简弧环 / 漂移锁链 各自维护一份。
    /// </summary>
    private static float ResolveTachoSpan(float maxRpm)
    {
        int thousands = (int)Math.Ceiling(Math.Max(maxRpm, 1000f) / 1000f);
        thousands = Math.Clamp(thousands, 4, 16);
        return thousands * 1000f;
    }

    /// <summary>
    /// 红区起点比例（**占表盘量程 spanRpm**，可直接当弧比例用）。
    /// <para>
    /// learner 返回的是「占 maxRpm」的比例，必须先乘 maxRpm 换成真实转速，再除以表盘量程 spanRpm。
    /// 两个分母不同（9500 转车的 spanRpm 是 10000），直接拿返回值当弧比例会把红区抬高约 4.3pp。
    /// 照抄 <see cref="AltezzaScene"/> 的写法，不要自己再推一遍。
    /// </para>
    /// </summary>
    private static float ResolveRedlineRatio(
        ShiftPointLearner learner,
        in ForzaDataPacket packet,
        bool hasPacket,
        float maxRpm,
        float spanRpm,
        bool useLearnedRedline)
    {
        if (!hasPacket || !useLearnedRedline || spanRpm <= 1f)
        {
            return 0.75f;
        }

        double ratio = Math.Clamp(learner.GetRedlineRatio(packet), 0.5, 1.0);
        return Math.Clamp((float)ratio * maxRpm, 0f, spanRpm) / spanRpm;
    }

    /// <summary>换挡闪光推进：档位变化时置 1，之后按原型速率衰减。</summary>
    private void AdvanceFlash(int gear, double deltaSeconds)
    {
        if (gear is >= 1 and <= 10)
        {
            if (_lastGear != int.MinValue && gear != _lastGear)
            {
                _flash = 1f;
            }

            _lastGear = gear;
        }

        if (_flash > 0f)
        {
            _flash = Math.Max(0f, _flash - ((float)deltaSeconds * FlashDecayPerSecond));
        }
    }

    /// <summary>
    /// 盘内背景：底光 → 城市剪影 → 扫描线，全部裁在圆内（原型 <c>ctx.clip()</c>）。
    /// <para>
    /// ⚠️ **必须真裁圆**，不能靠「算边界」绕过去：
    /// 初版以为剪影的 BaseY 按半弦长算好就天然不出圆，结果楼块的**左右两个角**露到了圆外
    /// 变成硬边方块（对比图一眼可见）。D2D 的 <c>PushAxisAlignedClip</c> 只能裁矩形，
    /// 裁任意几何要用 <c>CreateLayer</c> + <c>GeometryMask</c>。
    /// </para>
    /// </summary>
    private void DrawBackdrop(ID2D1RenderTarget target)
    {
        // 1) 盘内**不透明底色**
        //    本仪表是全项目**唯一一个不透明**的（2026-12-01 用户拍板：「这个仪表可以不是透明的」）。
        //    原型里这层深色来自页面背景 #07080d，而 HUD 是透明叠层、没有背景，
        //    直接照抄半透明剪影会变成「一片纯黑圆底，剪影看不见」（实测 verify 截图）。
        target.FillEllipse(
            new Ellipse(new Vector2(Cx, Cy), DialR, DialR),
            GetBrush(target, DiscBase));

        // 2) 品红底光（FillEllipse + 径向渐变，同样天然不出圆）
        DrawFloorGlow(target);

        // 3) 城市剪影：按「每列可用高度」裁，避免方块角露到圆外
        //    ⚠️ 用 `HalfChordAt(midY)` 一次性算左右边界是**错的**：
        //    楼块上下跨度大（h 可达 40px），只取中间那一行会让窄处露角、宽处被切。
        //    改成**逐列**判断该列在圆内的可用纵向范围。
        //    列宽取 2px 而不是 1px：楼块只有 14~36px 宽，1px 一列会让每帧多几百次
        //    FillRectangle（AGENTS §4.1 记着这个仪表的绘制密度已经是全项目最高）。
        const float SkylineColumnStep = 2f;
        foreach ((float x, float w, float h, float baseY) in _skyline)
        {
            float top = baseY - h;
            for (float px = x; px < x + w; px += SkylineColumnStep)
            {
                float halfChord = HalfChordAt(px);
                float drawTop = Math.Max(top, Cy - halfChord);
                float drawBottom = Math.Min(baseY, Cy + halfChord);
                if (drawBottom - drawTop < 1f)
                {
                    continue;
                }

                float colWidth = Math.Min(SkylineColumnStep, x + w - px);
                FillRect(target, px, drawTop, colWidth, drawBottom - drawTop, SkylineBody);
            }

            // 窗光：每栋楼 2~3 扇，位置由固定规律错开，青/品红交替
            int windows = 2 + ((int)(x / 7f) % 3);
            for (int i = 0; i < windows; i++)
            {
                float wx = x + 2f + ((i * 4.5f) % Math.Max(1f, w - 4f));
                float wy = top + 3f + (i * 5.5f);
                if (wy > baseY - 2f || Math.Abs(wy - Cy) > HalfChordAt(wx))
                {
                    continue;
                }

                Color4 color = (i % 2 == 0) ? SkylineWindowCyan : SkylineWindowMagenta;
                FillRect(target, wx, wy, 2f, 3f, color);
            }
        }

        // 4) 扫描线：宽度按该 y 处的圆内半宽算，天然不出圆
        for (float y = Cy - DialR; y < Cy + DialR; y += ScanlineStep)
        {
            float halfWidth = HalfWidthAt(y);
            if (halfWidth < 1f)
            {
                continue;
            }

            FillRect(target, Cx - halfWidth, y, halfWidth * 2f, 1f, ScanlineColor);
        }
    }

    /// <summary>给定 **y 坐标**，返回该水平线在圆内的半宽（圆外返回 0）。扫描线专用。</summary>
    private static float HalfWidthAt(float y)
    {
        float dy = y - Cy;
        float inner = (DialR * DialR) - (dy * dy);
        return inner <= 0f ? 0f : MathF.Sqrt(inner);
    }

    /// <summary>
    /// 给定 **x 坐标**，返回该竖直线在圆内的半弦长（即该列可用高度的半径，圆外返回 0）。
    /// <para>
    /// 用它逐元素裁边界，替代 D2D 的 <c>PushLayer</c> + <c>GeometricMask</c>。
    /// ⚠️ 参数是 **x 不是 y** —— 名字里的 "Vertical" 就指这个：
    /// 问「这一竖列在圆内有多高」。
    /// </para>
    /// </summary>
    private static float HalfChordAt(float x)
    {
        float dx = x - Cx;
        float inner = (DialR * DialR) - (dx * dx);
        return inner <= 0f ? 0f : MathF.Sqrt(inner);
    }

    /// <summary>
    /// 盘内底色，取自原型页面背景 <c>#07080d</c>。
    /// <para>
    /// **不透明度 <see cref="DiscBaseAlpha"/>**。这是本仪表与其余 8 个仪表最大的差别：
    /// 别的 HUD 面板完全透明，只有东京霓虹自带一层实底 ——
    /// 因为它的设计语言（城市剪影、扫描线、品红底光）必须有一层深色兜底才成立，
    /// 彻底透明叠在游戏画面上会全部消失（实测 verify 截图只剩纯黑圆）。
    /// </para>
    /// <para>
    /// 2026-12-01 用户要求由 1.0 降到 <b>0.7</b>：留一点游戏画面透过来，
    /// 但已经低于「剪影靠不透明底才看得见」的安全区边缘 —— 改这个值时务必用
    /// 真机 <c>tools/verify</c> 复看，<c>snapshot</c> 输出的是透明 PNG、
    /// 叠在原型底色上看会给出**偏乐观**的结论（AGENTS §14 记着这条）。
    /// </para>
    /// </summary>
    private static readonly Color4 DiscBase =
        new(0x07 / 255f, 0x08 / 255f, 0x0D / 255f, DiscBaseAlpha);

    /// <summary>盘内底色不透明度。0 = 全透（视觉上等于没有这层），1 = 不透明。</summary>
    private const float DiscBaseAlpha = 0.7f;

    private ID2D1RadialGradientBrush? _glowBrush;

    /// <summary>
    /// 品红底光。原型 <c>createRadialGradient(cx, cy+R*0.85, 10, cx, cy+R*0.85, R*1.05)</c>，
    /// 色标 0/.55/1 = rgba(255,45,149,.30/.10/0)，再乘 <c>BG_ALPHA=0.6</c>。
    /// <para>
    /// 渐变对象按工厂缓存 —— 每帧新建 <c>ID2D1RadialGradientBrush</c> 会持续分配，
    /// 与 AGENTS §14「D2D 画刷禁用 using」是同一类问题。
    /// </para>
    /// </summary>
    private void DrawFloorGlow(ID2D1RenderTarget target)
    {
        if (_glowBrush is null)
        {
            GradientStop[] stops =
            [
                new() { Position = 0f, Color = WithAlpha(FloorGlowInner, FloorGlowInner.A * BackdropAlpha) },
                new() { Position = 0.55f, Color = WithAlpha(FloorGlowMid, FloorGlowMid.A * BackdropAlpha) },
                new() { Position = 1f, Color = FloorGlowOuter },
            ];

            using ID2D1GradientStopCollection collection = target.CreateGradientStopCollection(stops);

            // ⚠️ **渐变中心必须放在盘心偏下一点，不能照抄原型的 `cy + R×0.85`**。
            //    原型 canvas 的 `createRadialGradient(x, y, r0, x, y, r1)` 里 r0=10 是**内圆半径**，
            //    亮色集中在一个半径 10 的小圆里、然后向外扩散到 R×1.05。
            //    而 D2D 的 `RadialGradientBrushProperties` **没有内半径参数**（内半径恒为 0），
            //    直接把 Center 放到 `cy + R×0.85`（=275，离盘心 124px）会让盘心落在渐变 0.81 处，
            //    等于整块盘面都在「快透明」的那一端 —— 实测中部亮度 160.9 vs 设计稿 201.5，
            //    而且改色标 alpha 几乎没效果（260 → 161 不变），因为那里本来就没剩多少颜色。
            //    改成 Center 就在盘心、半径覆盖整个盘面，才能让 `.30/.10/0` 三档落在盘内。
            _glowBrush = target.CreateRadialGradientBrush(
                new RadialGradientBrushProperties
                {
                    Center = new Vector2(Cx, Cy + (DialR * 0.28f)),
                    GradientOriginOffset = Vector2.Zero,
                    RadiusX = DialR * 1.15f,
                    RadiusY = DialR * 1.05f,
                },
                collection);
        }

        // 只填圆的包围盒 —— 原型是 clip 到圆内再 fillRect，超出圆的部分本来就看不见。
        target.FillEllipse(
            new Ellipse(new Vector2(Cx, Cy), DialR, DialR),
            _glowBrush);
    }

    /// <summary>原型 <c>BG_ALPHA</c>：整个背景层乘 0.6（2026-11-25 第二轮调整）。</summary>
    private const float BackdropAlpha = 0.6f;

    /// <summary>
    /// 青色外环，原型带呼吸：<c>alpha = .45 × (0.8 + 0.2 sin(7t))</c>。
    /// <para>
    /// ⚠️ **整圈不能用 <see cref="DrawArc"/> 画**：它走 <c>BeginFigure(Hollow)</c> + 单段
    /// <c>AddArc</c>，起止点重合（0°→360°）时几何退化，D2D 什么都不画 ——
    /// 实测只有 0° 方向残留一小段。整圆必须用 <c>DrawEllipse</c>。
    /// </para>
    /// </summary>
    private void DrawOuterRing(ID2D1RenderTarget target, double deltaSeconds)
    {
        _ringPhase += (float)deltaSeconds * 7f;
        float flick = 0.8f + (0.2f * MathF.Sin(_ringPhase));
        Color4 color = WithAlpha(RingCyan, RingCyan.A * flick);

        target.DrawEllipse(
            new Ellipse(new Vector2(Cx, Cy), DialR, DialR),
            GetBrush(target, color),
            1.5f,
            FlatStroke(target));
    }

    private float _ringPhase;

    /// <summary>转速弧底槽：整条 270° 暗底 + 红区段更亮一档的底衬。</summary>
    private void DrawSpeedArcTrack(ID2D1RenderTarget target, float redlineRatio)
    {
        DrawArc(target, ArcR, StartAngleDeg, StartAngleDeg + SweepDeg, ArcTrack, ArcWidth, RoundStroke(target));
        DrawArc(
            target,
            ArcR,
            StartAngleDeg + (SweepDeg * redlineRatio),
            StartAngleDeg + SweepDeg,
            ArcRedZoneBase,
            ArcWidth,
            RoundStroke(target));
    }

    /// <summary>
    /// 转速弧亮色部分。原型规则：
    /// <list type="bullet">
    /// <item>未到红区：整条品红 <c>#ff2d95</c></item>
    /// <item>越过红区：红区之前仍品红，红区之后换 <c>#ff4fa8</c>；当前转速进了红区则红区段换淡黄 <c>#ffe9a8</c></item>
    /// </list>
    /// **不是渐变**，是分段换色。
    /// </summary>
    private void DrawSpeedArcValue(ID2D1RenderTarget target, float rpmRatio, float redlineRatio)
    {
        if (rpmRatio <= 0f)
        {
            return;
        }

        bool inRed = rpmRatio >= redlineRatio;
        ID2D1StrokeStyle stroke = RoundStroke(target);

        if (rpmRatio <= redlineRatio)
        {
            DrawArc(
                target, ArcR,
                StartAngleDeg,
                StartAngleDeg + (SweepDeg * rpmRatio),
                ArcMagenta, ArcWidth, stroke);
            return;
        }

        // 红区之前：品红
        DrawArc(
            target, ArcR,
            StartAngleDeg,
            StartAngleDeg + (SweepDeg * redlineRatio),
            ArcMagenta, ArcWidth, stroke);

        // 红区之后：进红区换淡黄，否则亮品红
        Color4 redColor = inRed ? ArcRedYellow : ArcRedPink;
        DrawArc(
            target, ArcR,
            StartAngleDeg + (SweepDeg * redlineRatio),
            StartAngleDeg + (SweepDeg * rpmRatio),
            redColor, ArcWidth, stroke);
    }

    /// <summary>
    /// 刻度。格数**跟量程走**（<c>千转数 × 2</c>）、每 2 格 1 大格，最后一根（满量程）**按小刻度画**
    /// （<c>minorLastTick</c>，2026-11-25 用户要求 —— 满量程那根在大刻度里过于跳）。
    /// <para>
    /// ⚠️ **不能写死 18**（2026-12-02 修）。原型 18 格 = 9 个数字 × 2，是配死量程 9000 的。
    /// 数字改成跟量程走后，10000 量程有 11 个数字、间隔 10，而写死的 18 格只有 10 个大刻度、
    /// 间隔 9 —— **大刻度与数字逐级错开**，表现为「刻度与数字有点歪」。
    /// 与 <see cref="DriftChainScene"/> 同一个修法，与 <see cref="DrawNumbers"/> 的 <c>top</c> 同源。
    /// </para>
    /// </summary>
    private void DrawTicks(ID2D1RenderTarget target, float spanRpm, float redlineRatio)
    {
        int top = Math.Max(1, (int)Math.Round(spanRpm / 1000f));
        int steps = top * TickMajorEvery;

        for (int i = 0; i <= steps; i++)
        {
            float fraction = (float)i / steps;
            float angleDeg = StartAngleDeg + (SweepDeg * fraction);
            bool isLast = i == steps;
            bool isMajor = (i % TickMajorEvery == 0) && !isLast;
            float len = isMajor ? TickLenMajor : TickLenMinor;
            bool inRed = fraction >= redlineRatio;

            Color4 color = inRed ? TickRed : (isMajor ? TickMajor : TickMinor);
            float width = isMajor ? 2.4f : 1.1f;

            Vector2 outer = PointOn(TickR, angleDeg);
            Vector2 inner = PointOn(TickR - len, angleDeg);
            DrawLine(target, outer, inner, color, width);
        }
    }

    /// <summary>刻度数字 0~9，9 及以后用红（原型 <c>i &gt;= 9 ? "#ff2d95" : "#7df9ff"</c>）。</summary>
    private void DrawNumbers(ID2D1RenderTarget target, float spanRpm, float redlineRatio)
    {
        // ⚠️ **数字个数必须跟量程走**（2026-12-02 修）。原实现写死 0..9，
        // 10000 量程的车满刻度处标的是 9、按「×1000 r/min」读就成了 9000 ——
        // 表底看着少 1000 转（用户实测反馈「东京霓虹表底 9000，其它表 10000」）。
        // 指针一直是对的，错的只是那个数字。
        int top = Math.Max(1, (int)Math.Round(spanRpm / 1000f));

        for (int i = 0; i <= top; i++)
        {
            float fraction = (float)i / top;
            float angleDeg = StartAngleDeg + (SweepDeg * fraction);
            Vector2 pos = PointOn(NumR, angleDeg);

            // ⚠️ 红数字不能写死 `i >= 9`（2026-12-02 修）：那是按 9000 量程标定的，
            // 量程变成 10000 后 9 不再是满刻度，而且本表红区是学习值、随车变化。
            // 改成「数字所在比例 ≥ 红区起点就转红」，与刻度线同一口径。
            Color4 color = fraction >= redlineRatio ? TickNumberRed : TickNumber;
            DrawCenteredText(
                target, _tickNumFormat, i.ToString(CultureInfo.InvariantCulture),
                pos.X, pos.Y, color);
        }
    }

    /// <summary>固定标签：×1000 r/min 与「ホライズン・東京」。</summary>
    private void DrawStaticLabels(ID2D1RenderTarget target)
    {
        DrawCenteredText(
            target, _rpmLabelFormat, "×1000 r/min",
            Cx, Cy + RpmLabelDy, WithAlpha(LabelCyan, 0.5f));

        DrawCenteredText(
            target, _horizonFormat, "ホライズン・東京",
            Cx, Cy + HorizonLabelDy, WithAlpha(LabelCyan, 0.75f));
    }

    /// <summary>
    /// 中央档位与车速。档位 92px 大字，换挡瞬间有青/品红双影（原型 <c>s.flash &gt; 0.05</c> 时）。
    /// </summary>
    private void DrawGearAndSpeed(ID2D1RenderTarget target, in ForzaDataPacket packet, bool hasPacket)
    {
        string gearText = hasPacket ? FormatGear(packet.GearNumber) : "N";
        string speedText = hasPacket
            ? ((int)MathF.Round(packet.SpeedKmh)).ToString(CultureInfo.InvariantCulture)
            : "0";

        float gearY = Cy + GearNumberDy;

        // 换挡双影：原型在 <c>s.flash &gt; 0.05</c> 时左右各偏移 3px 画青/品红。
        if (_flash > 0.05f)
        {
            DrawCenteredText(target, _gearNumberFormat, gearText, Cx - 3f, gearY, ShiftCyanShadow);
            DrawCenteredText(target, _gearNumberFormat, gearText, Cx + 3f, gearY, ShiftMagentaShadow);
        }

        // 青色辉光：D2D 没有 canvas 的 <c>shadowBlur</c>，用「由外向内多层半透明叠画」近似 ——
        // 先画几圈大的淡青，再盖白字。层数取 3，再多会糊成一团反而看不清笔画。
        for (int layer = GlowLayers; layer >= 1; layer--)
        {
            float offset = layer * GlowStepPx;
            float alpha = GlowBaseAlpha / layer;
            Color4 glow = WithAlpha(GearGlowCyan, alpha);

            DrawCenteredText(target, _gearNumberFormat, gearText, Cx - offset, gearY, glow);
            DrawCenteredText(target, _gearNumberFormat, gearText, Cx + offset, gearY, glow);
            DrawCenteredText(target, _gearNumberFormat, gearText, Cx, gearY - offset, glow);
            DrawCenteredText(target, _gearNumberFormat, gearText, Cx, gearY + offset, glow);
        }

        DrawCenteredText(target, _gearNumberFormat, gearText, Cx, gearY, GearWhite);

        DrawCenteredText(target, _speedFormat, speedText, Cx, Cy + SpeedDy, SpeedCyan);
        DrawCenteredText(target, _kmhFormat, "km/h", Cx, Cy + KmhDy, WithAlpha(LabelCyan, 0.6f));
    }

    /// <summary>档位辉光层数。3 层够看出光晕，再多笔画会糊。</summary>
    private const int GlowLayers = 3;

    /// <summary>档位辉光每层向外偏移的像素。</summary>
    private const float GlowStepPx = 1.6f;

    /// <summary>档位辉光最内层的 alpha，逐层递减。</summary>
    private const float GlowBaseAlpha = 0.28f;

    /// <summary>档位辉光色（原型 <c>gc: "#00e5ff"</c>）。</summary>
    private static readonly Color4 GearGlowCyan = new(0x00 / 255f, 0xE5 / 255f, 0xFF / 255f, 1f);

    /// <summary>
    /// 档位文本。-1→R、0→N、1..10 原样、11 是换挡瞬间保持上一帧。
    /// <para>
    /// ⚠️ **末尾必须回写 <see cref="_stableGearText"/>**（照抄 <see cref="DriftChainScene"/> 的写法）。
    /// 漏了这行的话 "11" 永远取初值 "N" —— 编译零错误，但换挡时档位会闪成 N。
    /// </para>
    /// </summary>
    private string FormatGear(int gear)
    {
        string text = gear switch
        {
            11 => _stableGearText,
            < 0 => "R",
            0 => "N",
            <= 10 => gear.ToString(CultureInfo.InvariantCulture),
            _ => _stableGearText,
        };

        _stableGearText = text;
        return text;
    }

    private string _stableGearText = "N";

    // ── 绘制原语 ──────────────────────────────────────────────────────────

    /// <summary>角度制与其它单表同系：0° = 正右，y 轴向下，用 cos/sin。</summary>
    private static Vector2 PointOn(float radius, float angleDeg)
    {
        float rad = angleDeg * (MathF.PI / 180f);
        return new Vector2(
            Cx + (MathF.Cos(rad) * radius),
            Cy + (MathF.Sin(rad) * radius));
    }

    private void DrawArc(
        ID2D1RenderTarget target,
        float radius,
        float fromDeg,
        float toDeg,
        Color4 color,
        float width,
        ID2D1StrokeStyle stroke)
    {
        if (Math.Abs(toDeg - fromDeg) < 0.05f)
        {
            return;
        }

        using ID2D1PathGeometry geometry = BuildArcGeometry(target.Factory, radius, fromDeg, toDeg);
        target.DrawGeometry(geometry, GetBrush(target, color), width, stroke);
    }

    private static ID2D1PathGeometry BuildArcGeometry(
        ID2D1Factory factory,
        float radius,
        float fromDeg,
        float toDeg)
    {
        bool clockwise = toDeg >= fromDeg;
        float span = Math.Abs(toDeg - fromDeg);
        SweepDirection direction = clockwise ? SweepDirection.Clockwise : SweepDirection.CounterClockwise;

        Vector2 start = PointOn(radius, fromDeg);
        Vector2 end = PointOn(radius, toDeg);

        ID2D1PathGeometry geometry = factory.CreatePathGeometry();
        using (ID2D1GeometrySink sink = geometry.Open())
        {
            sink.BeginFigure(start, FigureBegin.Hollow);
            sink.AddArc(new ArcSegment
            {
                Point = end,
                Size = new Vortice.Mathematics.Size(radius, radius),
                RotationAngle = 0f,
                SweepDirection = direction,
                ArcSize = span > 180f ? ArcSize.Large : ArcSize.Small,
            });
            sink.EndFigure(FigureEnd.Open);
            sink.Close();
        }

        return geometry;
    }

    private void DrawLine(
        ID2D1RenderTarget target,
        Vector2 from,
        Vector2 to,
        Color4 color,
        float width)
    {
        target.DrawLine(from, to, GetBrush(target, color), width);
    }

    private void FillRect(
        ID2D1RenderTarget target,
        float x,
        float y,
        float w,
        float h,
        Color4 color)
    {
        // ⚠️ **必须用 `RawRectF(left, top, right, bottom)`，不要用 `Vortice.Mathematics.Rect`**。
        //    `Rect` 的构造语义是 `(x, y, width, height)`，而我这里拿到的是 x/y/w/h，
        //    一开始写成 `new Rect(x, y, x + w, y + h)` —— 等于把**右下角坐标当成了宽高**，
        //    画出来的矩形又大又偏。实测在真实 HUD 上表现为
        //    「表盘下方拖出一块半透明矩形、一直延伸到屏幕底边」（verify 截图一眼可见）。
        //    项目里其余场景（HudScene）用的都是 `RawRectF`，语义明确，照抄即可。
        target.FillRectangle(
            new RawRectF(x, y, x + w, y + h),
            GetBrush(target, color));
    }

    private void DrawFilledCircle(
        ID2D1RenderTarget target,
        float cx,
        float cy,
        float radius,
        Color4 color)
    {
        target.FillEllipse(
            new Ellipse(new Vector2(cx, cy), radius, radius),
            GetBrush(target, color));
    }

    private void DrawCenteredText(
        ID2D1RenderTarget target,
        IDWriteTextFormat? format,
        string text,
        float cx,
        float cy,
        Color4 color)
    {
        if (format is null || string.IsNullOrEmpty(text))
        {
            return;
        }

        float size = format.FontSize;

        // ⚠️ **矩形宽高必须给足**，否则 D2D 会把文字挤到一边。
        // 实测：初版按 `size × 字数 × 0.75` 算宽度，档位数字中心偏右 **36px**、
        // 车速数字直接跑出画面被切。原因是宽度不够时 TextAlignment.Center 退化成左对齐。
        // 这里统一给「字号 × 4」的保守宽度（最长的文字是「×1000 r/min」10 字符，
        // 但那个用 9 号字，4×9=36 够宽）。
        float width = size * 4f;
        float height = size * 1.6f;

        // 行高居中 → 字形居中的补偿（原型用 canvas 的 textBaseline="middle"）。
        float baselineFix = size * TextBaselineFixRatio;

        HudDraw.CenteredText(
            target,
            text,
            format,
            GetBrush(target, color),
            cx,
            cy - baselineFix,
            width,
            height);
    }

    /// <summary>
    /// 行高居中 → 字形居中的补偿系数（乘字号）。
    /// D2D 的 <c>ParagraphAlignment.Center</c> 按行盒居中，而数字字形只占行盒的一段，
    /// 整体偏下。实测未补偿时档位中心低约 5px（字号 92）、刻度数字低约 2px。
    /// 0.05 是实测定标值，不是猜的。
    /// </summary>
    private const float TextBaselineFixRatio = 0.05f;

    /// <summary>画刷缓存。**不要用 using 包住** —— 返回的是缓存对象，包住会在帧末 Dispose。</summary>
    private ID2D1SolidColorBrush GetBrush(ID2D1RenderTarget target, Color4 color)
    {
        uint key = ((uint)(color.R * 255f) << 24)
            | ((uint)(color.G * 255f) << 16)
            | ((uint)(color.B * 255f) << 8)
            | (uint)(color.A * 255f);

        if (_brushes.TryGetValue(key, out ID2D1SolidColorBrush? cached))
        {
            return cached;
        }

        ID2D1SolidColorBrush brush = target.CreateSolidColorBrush(color);
        _brushes[key] = brush;
        return brush;
    }

    private ID2D1StrokeStyle? _roundStroke;
    private ID2D1StrokeStyle? _flatStroke;

    private ID2D1StrokeStyle RoundStroke(ID2D1RenderTarget target)
    {
        _roundStroke ??= target.Factory.CreateStrokeStyle(
            new StrokeStyleProperties { StartCap = CapStyle.Round, EndCap = CapStyle.Round });
        return _roundStroke;
    }

    private ID2D1StrokeStyle FlatStroke(ID2D1RenderTarget target)
    {
        _flatStroke ??= target.Factory.CreateStrokeStyle(
            new StrokeStyleProperties { StartCap = CapStyle.Flat, EndCap = CapStyle.Flat });
        return _flatStroke;
    }

    private static Color4 WithAlpha(Color4 color, float alpha)
    {
        return new Color4(color.R, color.G, color.B, Math.Clamp(alpha, 0f, 1f));
    }

    public void Dispose()
    {
        foreach (ID2D1SolidColorBrush brush in _brushes.Values)
        {
            brush.Dispose();
        }

        _brushes.Clear();

        _roundStroke?.Dispose();
        _flatStroke?.Dispose();

        _tickNumFormat?.Dispose();
        _rpmLabelFormat?.Dispose();
        _horizonFormat?.Dispose();
        _gearNumberFormat?.Dispose();
        _speedFormat?.Dispose();
        _kmhFormat?.Dispose();
    }
}
