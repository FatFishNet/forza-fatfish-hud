using System.Globalization;
using System.Numerics;
using ForzaOverlay.Core.Configuration;
using ForzaOverlay.Core.Learning;
using ForzaOverlay.Core.Telemetry;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;

namespace ForzaOverlay.App.Rendering;

/// <summary>
/// 峠道 JDM（FH6 老派日系）单表渲染器：转速主盘（红区弧 + SHIFT 灯 + 七段档位窗）
/// 加左下指针式增压小表。几何来自原型 <c>temp/峠道JDM.html</c>。
/// <para>
/// 原型画布 460×380（增压小表左移后为守住出画布加了 PAD=80），
/// 但实际绘制内容包围盒是 <c>x=[-74.32,332] y=[30,316]</c> ——
/// 2026-12-02 用户拍板「裁到内容紧贴」，所以对外基准取 <b>417×296</b>，
/// 内部坐标仍是原型原值，靠 <see cref="ShiftX"/> / <see cref="ShiftY"/> 平移吸收。
/// </para>
/// <para>
/// 角度制跟咬地鲨 / ES / 极简弧环 / Rally King 同系（SVG 制）：<c>0° = 正右</c>、
/// y 轴向下、<see cref="PointOn"/> 用 <c>cos/sin</c>。不要和仿NFS19 / SHIFT TREE 的
/// 「0° 正上、sin/-cos」混用 —— 混了整条弧会转偏，编译却零错误。
/// </para>
/// <para>
/// **本仪表只有两个表盘本体**（2026-12-02 用户明确要求）：
/// 原型里那个占满盘面的「峠」水印字属于表盘以外的东西，不画 ——
/// 所以本文件不含任何中文字形，也不需要中文字体。
/// 同样没有呼吸辉光、没有换挡闪光（用户要求同 Rally King），
/// 唯一随时间变化的量**一个都没有**，每帧输出完全由遥测决定。
/// </para>
/// </summary>
internal sealed class TougeJdmScene : IDisposable
{
    // ── 基准与坐标 ──

    /// <summary>
    /// 对外基准宽：内容包围盒 406.32 + 左右各 5px 安全边距 = 416.32，向上取整 417。
    /// </summary>
    internal const float BaseWidth = 417f;

    /// <summary>
    /// 对外基准高：内容包围盒 286 + 上下各 5px 安全边距 = 296。
    /// 内容下界是增压读数（<c>by + BR + 13</c> 再下探半个字高）。
    /// </summary>
    internal const float BaseHeight = 296f;

    /// <summary>
    /// 内容平移量，相对原型 **460 画布坐标系**（已含 PAD）。
    /// <para>
    /// 内容在 460 坐标系下是 <c>x=[5.68,412] y=[30,316]</c>，把左上角挪到 (5,5) 即得
    /// <c>ShiftX = -0.68</c>、<c>ShiftY = -25</c>。
    /// </para>
    /// <para>
    /// ⚠️ **别从渲染出来的整页截图量这个值**：页面背景是渐变暗色，按 <c>lum&gt;25</c>
    /// 取「内容」会把背景边缘也算进去（Rally King 那次量出 504×355 的假值）。
    /// 这里全部按几何公式算：分段环外沿、小表圆心 ± 半径、文本基线各推一遍再取并集。
    /// </para>
    /// </summary>
    private const float ShiftX = -0.68f;
    private const float ShiftY = -25f;

    /// <summary>
    /// 原型 <c>PAD = 80</c>：绘制函数内部用 380×380 的原始坐标，
    /// 渲染时整体 <c>translate(PAD, 0)</c> 右移，给左移后的增压小表腾地方。
    /// <para>
    /// ⚠️ **这 80px 必须加进圆心**，否则整个表盘会向左偏 80px、增压小表直接出画布。
    /// </para>
    /// </summary>
    private const float Pad = 80f;

    /// <summary>原型主盘圆心 (190,172) + PAD 平移 + 内容平移，最终落在 (269.32,147)。</summary>
    private const float Cx = 190f + Pad + ShiftX;
    private const float Cy = 172f + ShiftY;

    // ── 主盘几何（原型值，1:1 不缩放）──

    /// <summary>主盘面半径（原型 R=142）。</summary>
    private const float DialR = 142f;

    /// <summary>盘内细装饰环半径差与线宽（原型 <c>R-48</c>、线宽 1）。</summary>
    private const float InnerRingInset = 48f;
    private const float InnerRingWidth = 1f;

    /// <summary>红区弧半径（原型 <c>R-4</c>）与线宽（原型 6）。</summary>
    private const float RedArcR = DialR - 4f;
    private const float RedArcWidth = 6f;

    /// <summary>
    /// 刻度起点半径（原型 <c>R-10</c>）、大/小刻度长（原型 12 / 6）、
    /// 刻度格数与「每几格一根大刻度」（原型 18 格、每 2 格 1 大）。
    /// </summary>
    private const float TickR = DialR - 10f;
    private const float TickLenMajor = 12f;
    private const float TickLenMinor = 6f;
    /// <summary>
    /// 每几个小格一根大刻度。刻度总格数由量程推导（<c>千转数 × 本值</c>），**不写死** ——
    /// 见 <see cref="DrawTicks"/>。原型 <c>TickCount = 18</c> 是配死量程 9000 的，
    /// 已于 2026-12-02 删除（与 Rally King 同一个坑）。
    /// </summary>
    private const int TickMajorEvery = 2;

    /// <summary>刻度数字圈半径（原型 <c>R-36</c>）。</summary>
    private const float NumberR = DialR - 36f;

    /// <summary>表盘起始角 135°（左下），与原型 <c>A0 = π×0.75</c> 一致。</summary>
    private const float StartAngleDeg = 135f;

    /// <summary>扫掠角 270°，与原型 <c>SW = π×1.5</c> 一致。</summary>
    private const float SweepDeg = 270f;

    // ── SHIFT 灯（原型 <c>rrect(cx-30, cy-72, 60, 20, 4)</c>）──

    private const float ShiftLampW = 60f;
    private const float ShiftLampH = 20f;

    /// <summary>SHIFT 灯纵向位置（原型 <c>cy-72</c>）。</summary>
    private const float ShiftLampTop = -72f;
    private const float ShiftLampRadius = 4f;

    /// <summary>SHIFT 字号（原型 10）与字距（原型 <c>spacing: 2</c> → 这里用 D-DIN 不加距）。</summary>
    private const float ShiftLampSize = 10f;

    /// <summary>«×1000 r/min» 字号（原型 10）与位置（原型 <c>cy-40</c>）。</summary>
    private const float RpmLabelSize = 10f;
    private const float RpmLabelOffsetY = -40f;

    // ── 速度与档位 ──

    /// <summary>速度字号（原型 45）与位置（原型 <c>cy+51</c>）。</summary>
    private const float SpeedSize = 45f;
    private const float SpeedOffsetY = 51f;

    /// <summary>«km/h» 字号（原型 10）与位置（原型 <c>cy+79</c>）。</summary>
    private const float KmhSize = 10f;
    private const float KmhOffsetY = 79f;

    /// <summary>
    /// 档位窗几何（原型 <c>BOX_K = 0.7 × 1.15</c>）：
    /// 外框 54×42 缩放后 43.47×33.81，七段字高 26 缩放后 20.93。
    /// </summary>
    private const float GearBoxScale = 0.7f * 1.15f;
    private const float GearBoxW = 54f * GearBoxScale;
    private const float GearBoxH = 42f * GearBoxScale;
    private const float GearGlyphH = 26f * GearBoxScale;

    /// <summary>档位窗中心相对盘心的纵向偏移（原型 <c>cy+111+DROP</c>，DROP=6）。</summary>
    private const float GearCenterOffsetY = 111f + 6f;

    /// <summary>七段字形的数位格宽（段面坐标 22）与格间距（段面坐标 4）。</summary>
    private const float GearCellUnits = 22f;
    private const float GearGapUnits = 4f;

    /// <summary>七段字面基准高（原型 <c>SEG_POLY</c> 的 y 跨 1~43，九宫格高 42）。</summary>
    private const float SegUnitHeight = 42f;

    // ── 增压小表几何 ──

    /// <summary>增压小表半径（原型 BR = 52.8）。</summary>
    private const float BoostR = 52.8f;

    /// <summary>增压小表圆心外推距离（原型 BD=186，沿 A0 方向）。</summary>
    private const float BoostDistance = 186f;

    /// <summary>增压小表整体左移量（原型 SHIFT=80）、上移量（原型 DY=19）。</summary>
    private const float BoostShiftX = 80f;
    private const float BoostShiftY = 19f;

    /// <summary>增压量程：-1.0 ~ 3.0 bar（与其它 5 款统一）。</summary>
    private const float BoostMin = -1.0f;
    private const float BoostMax = 3.0f;

    /// <summary>0 bar 在量程上的位置 = (0 - (-1)) / (3 - (-1)) = 0.25。</summary>
    private const float BoostZeroFraction = (0f - BoostMin) / (BoostMax - BoostMin);

    /// <summary>
    /// 增压量程数字所在半径（原型 <c>BR-26</c>）。
    /// <para>
    /// ⚠️ **不要往外挪**。2026-12-02 试过挪到 <c>BR-15</c>，数字直接贴上刻度线（内缘 <c>BR-13.2</c>），
    /// 字和刻度绞成一团、比原来更糊；又试过内收到 <c>BR-33</c> 并加底衬，
    /// 用户对比后判定「不如原型」。原型这版虽然指针会扫过数字，但整体最干净 —— 已回退。
    /// </para>
    /// </summary>
    private const float BoostNumberR = BoostR - 26f;

    /// <summary>
    /// 正压指示黄点半径。必须**盖住**「1」这个刻度数字：
    /// 11.5px 字号下「1」的墨迹约 5.2×11.5，半对角 ≈ 6.31，取 7 留 0.69px 余量。
    /// </summary>
    private const float BoostDotR = 7f;

    // ── 状态 ──

    private readonly Nfs19GlyphCache _glyphs = new();

    private readonly IDWriteFactory? _dwrite;
    private readonly IDWriteFontCollection? _fonts;
    private readonly string _family;

    private readonly IDWriteTextFormat? _speedFormat;
    private readonly IDWriteTextFormat? _kmhFormat;
    private readonly IDWriteTextFormat? _rpmLabelFormat;
    private readonly IDWriteTextFormat? _shiftFormat;
    private readonly IDWriteTextFormat? _tickNumberFormat;
    private readonly IDWriteTextFormat? _boostValueFormat;
    private readonly IDWriteTextFormat? _boostTickFormat;

    private readonly Dictionary<uint, ID2D1SolidColorBrush> _brushes = [];

    /// <summary>
    /// 速度数字的**定宽步进**（构造期按 <see cref="_speedFormat"/> 实测一次）。
    /// 用户要求「速度部分数字固定宽度」，逐位定格 + 视觉居中，数字怎么变都不抖。
    /// </summary>
    private readonly float _speedStep;

    /// <summary>
    /// 增压读数的**逐字符格宽**（符号 / 数字 / 小数点各一种）。
    /// 由 <see cref="HudDraw.BuildSignedCells"/> 生成，配 <see cref="HudDraw.FixedCells"/> 使用。
    /// </summary>
    private readonly float[] _boostCells;

    /// <summary>档位七段的缩放系数（段面单位 → 基准像素）。</summary>
    private readonly float _gearGlyphScale;

    internal TougeJdmScene(IDWriteFactory? dwrite, IDWriteFontCollection? customFonts)
    {
        _dwrite = dwrite;
        _fonts = customFonts;
        _family = FindFamilyName(customFonts) ?? "Rajdhani";

        _speedFormat = CreateFormat(SpeedSize, FontWeight.Bold);
        _kmhFormat = CreateFormat(KmhSize, FontWeight.Bold);
        _rpmLabelFormat = CreateFormat(RpmLabelSize, FontWeight.Bold);
        _shiftFormat = CreateFormat(ShiftLampSize, FontWeight.Bold);
        _tickNumberFormat = CreateFormat(TickNumberSize, FontWeight.Bold);
        _boostValueFormat = CreateFormat(BoostValueSize, FontWeight.Bold);
        _boostTickFormat = CreateFormat(BoostTickSize, FontWeight.Bold);

        // 定宽步进：**每个字号各量各的**，不能混用（速度 45px vs 增压 15.4px）。
        _speedStep = MeasureWidestDigit(dwrite, _speedFormat);
        _boostCells = HudDraw.BuildSignedCells(dwrite, _boostValueFormat, HudDraw.BoostDecimals, BoostValueSize);
        _gearGlyphScale = GearGlyphH / SegUnitHeight;
    }

    private const float TickNumberSize = 16f;
    private const float BoostValueSize = 15.4f;
    private const float BoostTickSize = 11.5f;

    /// <summary>原型字族筛选：优先 Rajdhani（设计稿主字族），退到系统无衬线。</summary>
    private static string? FindFamilyName(IDWriteFontCollection? collection)
    {
        if (collection is null)
        {
            return null;
        }

        string[] candidates = ["Rajdhani", "Rajdhani SemiBold", "Rajdhani Bold", "Orbitron"];
        foreach (string candidate in candidates)
        {
            if (collection.FindFamilyName(candidate, out _))
            {
                return candidate;
            }
        }

        return null;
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
        int viewportHeight)
    {
        float widthRatio = layout.WidthRatio > 0 ? (float)layout.WidthRatio : 0.35f;
        float scale = Math.Clamp(widthRatio * viewportWidth / BaseWidth, 0.05f, 20f);
        float left = viewportX + (float)(layout.X * viewportWidth);
        float top = viewportY + (float)(layout.Y * viewportHeight);

        float spanRpm = ResolveTachoSpan(maxRpm);
        float redlineRatio = ResolveRedlineRatio(learner, packet, hasPacket, maxRpm, spanRpm, useLearnedRedline);
        float rpmRatio = hasPacket ? Math.Clamp(packet.CurrentEngineRpm / spanRpm, 0f, 1f) : 0f;
        float boostValue = hasPacket ? Math.Clamp(packet.BoostBar, BoostMin, BoostMax) : 0f;

        Matrix3x2 caller = target.Transform;
        target.Transform = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(left, top);

        DrawDialFace(target);
        DrawRedArc(target, redlineRatio);
        DrawTicks(target, spanRpm, redlineRatio);
        DrawNumbers(target, spanRpm, redlineRatio);
        DrawShiftLamp(target, rpmRatio, redlineRatio);
        DrawStaticLabels(target);
        DrawNeedle(target, rpmRatio);
        DrawSpeed(target, packet, hasPacket);
        DrawGearWindow(target, packet, hasPacket);
        DrawBoostGauge(target, boostValue);

        target.Transform = caller;
    }

    /// <summary>
    /// 转速量程：按千转向上取整（7500→8 千转），夹在 4~16。
    /// 与 ES / 极简弧环 / 漂移锁链 / 咬地鲨 / Rally King 各自维护一份 ——
    /// 单表按整数千转标数字，零头量程没法标刻度。
    /// </summary>
    private static float ResolveTachoSpan(float maxRpm)
    {
        int thousands = (int)Math.Ceiling(Math.Max(maxRpm, 1000f) / 1000f);
        thousands = Math.Clamp(thousands, 4, 16);
        return thousands * 1000f;
    }

    /// <summary>
    /// 红区起点比例（占表盘量程 <paramref name="spanRpm"/>，可直接当弧比例用）。
    /// <para>
    /// learner 返回的是「占 maxRpm」的比例，必须乘 maxRpm 换成真实转速、再除以量程。
    /// 两个分母不同（9500 转车的 spanRpm 是 10000），直接拿返回值当比例会把红区抬高约 4.3pp。
    /// 照抄 <see cref="AltezzaScene"/> 的写法，不要自己再推一遍。
    /// </para>
    /// <para>
    /// 原型把红区写死成 <c>8500/9000</c>、SHIFT 灯写死 <c>rpm &gt; 8200</c> 两套值，
    /// 2026-12-02 用户拍板「统一成项目惯例」：两处共用这一个比例，量程自适应。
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

    /// <summary>
    /// 主盘面 + 盘内细装饰环。
    /// <para>
    /// 盘面底色 <c>#0a0b0f</c>，透明度 <see cref="FaceAlpha"/> = 0.30
    /// （2026-12-02 用户要求「黑色背景 30% 透明度」，主盘与增压小表共用这一个常量）。
    /// </para>
    /// </summary>
    private void DrawDialFace(ID2D1RenderTarget target)
    {
        target.FillEllipse(
            new Ellipse(new Vector2(Cx, Cy), DialR, DialR),
            GetBrush(target, FaceFill));

        target.DrawEllipse(
            new Ellipse(new Vector2(Cx, Cy), DialR, DialR),
            GetBrush(target, FaceStroke),
            2f,
            FlatStroke(target));

        target.DrawEllipse(
            new Ellipse(new Vector2(Cx, Cy), DialR - InnerRingInset, DialR - InnerRingInset),
            GetBrush(target, InnerRingStroke),
            InnerRingWidth,
            FlatStroke(target));
    }

    /// <summary>
    /// 红区弧：从红区起点画到 270° 末端，颜色 <c>#ff2f45</c>。
    /// 原型另带 <c>shadowBlur 8</c> 的辉光，D2D 没有模糊，用一圈更宽更淡的同色描边伪造。
    /// </summary>
    private void DrawRedArc(ID2D1RenderTarget target, float redlineRatio)
    {
        float from = Deg(StartAngleDeg) + (Deg(SweepDeg) * Math.Clamp(redlineRatio, 0f, 1f));
        float to = Deg(StartAngleDeg) + Deg(SweepDeg);
        if (to - from < 0.001f)
        {
            return;
        }

        // 辉光：同一段弧用加宽 + 低透明度的两圈垫底（原型 shadowBlur 8 的近似）。
        DrawArcFrom(target, Cx, Cy, RedArcR, from, to, WithAlpha(RedRed, 0.16f), RedArcWidth + 7f);
        DrawArcFrom(target, Cx, Cy, RedArcR, from, to, WithAlpha(RedRed, 0.28f), RedArcWidth + 3f);
        DrawArcFrom(target, Cx, Cy, RedArcR, from, to, RedRed, RedArcWidth);
    }

    /// <summary>
    /// 刻度：格数**跟量程走**（<c>千转数 × 2</c>），每 2 格 1 大格，越过红区的刻度转红。
    /// 原型大刻度 alpha .95、小刻度 .4（这里用颜色自带 alpha 表达）。
    /// <para>
    /// ⚠️ **不能写死 18**（2026-12-02 修，与 Rally King / 东京霓虹同源）。
    /// 原型 18 格 = 9 个数字 × 2，那是配死量程 9000 的。数字改成跟量程走后，
    /// 10000 量程有 11 个数字（0..10）、间隔 10，而写死的 18 格只有 10 个大刻度、间隔 9 ——
    /// **大刻度与数字逐级错开**，表现为「数字和刻度对不上」（用户实机截图反馈）。
    /// 修法与 <see cref="RallyKingScene"/> 一致：<c>tickCount = 千转数 × 2</c>，
    /// 与 <see cref="DrawNumbers"/> 的 <c>top</c> 同源。
    /// </para>
    /// </summary>
    private void DrawTicks(ID2D1RenderTarget target, float spanRpm, float redlineRatio)
    {
        int top = Math.Max(1, (int)Math.Round(spanRpm / 1000f));
        int steps = top * TickMajorEvery;

        for (int i = 0; i <= steps; i++)
        {
            float fraction = (float)i / steps;
            float angle = Deg(StartAngleDeg) + (Deg(SweepDeg) * fraction);
            bool isMajor = i % TickMajorEvery == 0;
            float len = isMajor ? TickLenMajor : TickLenMinor;

            Color4 color = fraction >= redlineRatio
                ? TickRed
                : (isMajor ? TickMajor : TickMinor);

            Vector2 outer = PointOn(TickR, angle);
            Vector2 inner = PointOn(TickR - len, angle);
            target.DrawLine(outer, inner, GetBrush(target, color), isMajor ? 2.4f : 1.1f);
        }
    }

    /// <summary>
    /// 刻度数字 0…N，N = 量程千转数。
    /// <para>
    /// ⚠️ **数字个数必须跟量程走**：原型写死 <c>0..9</c> 是配死量程 9000 的，
    /// 量程自适应后 8000 的车会多出一个 10、16000 的车会只剩半圈数字。
    /// </para>
    /// <para>
    /// 变色规则：**数字所在位置的比例 ≥ 红区起点就转红**（2026-12-02 用户拍板），
    /// 与刻度线、红区弧、SHIFT 灯同一套口径 —— 不再照抄原型写死的 <c>i &gt;= 9</c>。
    /// </para>
    /// </summary>
    private void DrawNumbers(ID2D1RenderTarget target, float spanRpm, float redlineRatio)
    {
        int top = Math.Max(1, (int)Math.Round(spanRpm / 1000f));

        for (int i = 0; i <= top; i++)
        {
            float fraction = (float)i / top;
            float angle = Deg(StartAngleDeg) + (Deg(SweepDeg) * fraction);
            Vector2 pos = PointOn(NumberR, angle);

            Color4 color = fraction >= redlineRatio ? TickRed : TickNumber;
            DrawCenteredText(target, _tickNumberFormat, i.ToString(CultureInfo.InvariantCulture), pos, color, 24f, 22f);
        }
    }

    /// <summary>
    /// SHIFT 灯：转速进入红区就亮琥珀，未亮时是暗棕底。
    /// <para>
    /// 原型判定是写死的 <c>rpm &gt; 8200</c>，2026-12-02 用户拍板统一成
    /// 「与刻度、红区弧同一个红区比例」，所以这里直接比 <paramref name="redlineRatio"/>。
    /// </para>
    /// </summary>
    private void DrawShiftLamp(ID2D1RenderTarget target, float rpmRatio, float redlineRatio)
    {
        bool lit = rpmRatio >= redlineRatio;
        float x = Cx - (ShiftLampW / 2f);
        float y = Cy + ShiftLampTop;
        var rect = new System.Drawing.RectangleF(x, y, ShiftLampW, ShiftLampH);

        if (lit)
        {
            // 辉光：先垫一层加大的低透明度琥珀，再画本体（原型 shadowBlur 14 的近似）。
            target.FillRoundedRectangle(
                new RoundedRectangle(
                    new System.Drawing.RectangleF(x - 3f, y - 3f, ShiftLampW + 6f, ShiftLampH + 6f),
                    ShiftLampRadius + 2f,
                    ShiftLampRadius + 2f),
                GetBrush(target, WithAlpha(AmberGlow, 0.30f)));
        }

        target.FillRoundedRectangle(
            new RoundedRectangle(rect, ShiftLampRadius, ShiftLampRadius),
            GetBrush(target, lit ? ShiftLampOn : ShiftLampOff));

        DrawCenteredText(
            target,
            _shiftFormat,
            "SHIFT",
            new Vector2(Cx, y + (ShiftLampH / 2f)),
            lit ? ShiftLampTextOn : ShiftLampTextOff,
            ShiftLampW,
            22f);
    }

    /// <summary>固定标签 «×1000 r/min»（原型 y = cy-40）。</summary>
    private void DrawStaticLabels(ID2D1RenderTarget target)
    {
        DrawCenteredText(target, _rpmLabelFormat, "×1000 r/min", new Vector2(Cx, Cy + RpmLabelOffsetY), LabelDim, 120f, 20f);
    }

    /// <summary>转速指针：长 <c>R-32</c>、尾 22、粗 4，颜色 <c>#ff2f45</c>。</summary>
    private void DrawNeedle(ID2D1RenderTarget target, float rpmRatio)
    {
        float angle = Deg(StartAngleDeg) + (Deg(SweepDeg) * Math.Clamp(rpmRatio, 0f, 1f));

        // 原型 shadowBlur 10：垫两圈低透明度粗线伪造辉光。
        DrawNeedleLine(target, angle, DialR - 32f, 22f, 9f, WithAlpha(RedRed, 0.18f));
        DrawNeedleLine(target, angle, DialR - 32f, 22f, 6f, WithAlpha(RedRed, 0.30f));
        DrawNeedleLine(target, angle, DialR - 32f, 22f, 4f, RedRed);

        target.FillEllipse(
            new Ellipse(new Vector2(Cx, Cy), 8f, 8f),
            GetBrush(target, HubFill));

        target.DrawEllipse(
            new Ellipse(new Vector2(Cx, Cy), 8f, 8f),
            GetBrush(target, RedRed),
            2f,
            FlatStroke(target));
    }

    /// <summary>
    /// 速度数字（45px 白）+ «km/h»。
    /// <para>
    /// **定宽逐位 + 视觉居中**（用户明确要求「速度部分数字固定宽度」）：
    /// 格宽固定用 <see cref="_speedStep"/>，锚点按实际位数居中 —— 1 位也居中，不偏左。
    /// </para>
    /// </summary>
    private void DrawSpeed(ID2D1RenderTarget target, in ForzaDataPacket packet, bool hasPacket)
    {
        string speedText = hasPacket
            ? ((int)MathF.Round(packet.SpeedKmh)).ToString(CultureInfo.InvariantCulture)
            : "0";

        DrawFixedWidthValue(target, speedText, new Vector2(Cx, Cy + SpeedOffsetY));
        DrawCenteredText(target, _kmhFormat, "km/h", new Vector2(Cx, Cy + KmhOffsetY), LabelDim, 60f, 20f);
    }

    /// <summary>
    /// 定宽逐位绘制 + 视觉居中。矩形宽度给足（<c>step × 2</c>）——
    /// 给正好格宽会把 45px 的字裁掉（Rally King 实测速度数字整个消失过）。
    /// </summary>
    private void DrawFixedWidthValue(ID2D1RenderTarget target, string text, Vector2 center)
    {
        if (_speedFormat is null || text.Length == 0)
        {
            return;
        }

        float totalWidth = text.Length * _speedStep;
        float startX = center.X - (totalWidth / 2f);

        for (int i = 0; i < text.Length; i++)
        {
            HudDraw.CenteredText(
                target,
                text[i].ToString(),
                _speedFormat,
                GetBrush(target, SpeedWhite),
                startX + (i * _speedStep) + (_speedStep / 2f),
                center.Y,
                _speedStep * 2f,
                66f);
        }
    }

    /// <summary>
    /// 档位窗：琥珀实底 + 两个等宽七段数位格。
    /// <para>
    /// 原型只考虑数字档位，但接遥测必须处理 <c>0 → N</c>、<c>-1 → R</c>、<c>11 → 上一档</c>。
    /// 2026-12-02 用户拍板「用 NFS19 那套七段」（N=abcef、R=abefg），
    /// 所以直接走 <see cref="Nfs19GlyphCache.SegmentsOf"/> —— 那份段映射与原型
    /// <c>SEG_POLY</c> 是同一组坐标，字形与仿NFS19 完全一致。
    /// </para>
    /// <para>
    /// 两个数位格**等宽且关于中心对称**：十位格永远是整格七段残影（不亮），
    /// 只有 ≥10 才叠一个点亮的「1」。这样一位数与两位数切换时整块不横向跳动。
    /// </para>
    /// </summary>
    private void DrawGearWindow(ID2D1RenderTarget target, in ForzaDataPacket packet, bool hasPacket)
    {
        string gearText = hasPacket ? FormatGear(packet.GearNumber) : "N";

        float centerY = Cy + GearCenterOffsetY;
        float lx = Cx - (GearBoxW / 2f);
        float ly = centerY - (GearBoxH / 2f);
        var box = new System.Drawing.RectangleF(lx, ly, GearBoxW, GearBoxH);

        target.FillRoundedRectangle(
            new RoundedRectangle(box, 4f, 4f),
            GetBrush(target, GearWindowFill));

        target.DrawRoundedRectangle(
            new RoundedRectangle(box, 4f, 4f),
            GetBrush(target, GearWindowStroke),
            1f,
            FlatStroke(target));

        // 两个等宽数位格：左右各一格，中间留 4 段面单位的间隙。
        float cellW = GearCellUnits * _gearGlyphScale;
        float gap = GearGapUnits * _gearGlyphScale;
        float total = (cellW * 2f) + gap;
        float tensCx = Cx - (total / 2f) + (cellW / 2f);
        float onesCx = Cx + (total / 2f) - (cellW / 2f);

        // 十位格：整格七段残影（等同空位），≥10 时才点亮「1」（段 b、c）。
        bool twoDigit = gearText.Length >= 2;
        DrawSegments(target, tensCx, centerY, "abcdefg", lit: false);
        if (twoDigit)
        {
            DrawSegments(target, tensCx, centerY, Nfs19GlyphCache.SegmentsOf('1'), lit: true);
        }

        // 个位格：一位数时画完整七段；两位时只取个位字符。
        char onesChar = gearText[^1];
        DrawSegments(target, onesCx, centerY, Nfs19GlyphCache.SegmentsOf(onesChar), lit: true);
    }

    /// <summary>
    /// 在数位格中心画一组七段。字形原点在段面坐标 (14, 22)，
    /// 所以先 <c>translate(中心 - 14k, 中心 - 22k)</c> 再按 <c>k</c> 缩放。
    /// </summary>
    private void DrawSegments(ID2D1RenderTarget target, float cellCx, float cellCy, string segments, bool lit)
    {
        float k = _gearGlyphScale;
        Matrix3x2 caller = target.Transform;
        target.Transform = Matrix3x2.CreateScale(k)
            * Matrix3x2.CreateTranslation(cellCx - (14f * k), cellCy - (22f * k))
            * caller;

        ID2D1SolidColorBrush onBrush = GetBrush(target, GearSegmentOn);
        ID2D1SolidColorBrush offBrush = GetBrush(target, GearSegmentOff);

        foreach (char segment in "abcdefg")
        {
            ID2D1PathGeometry? geometry = _glyphs.Segment(target, segment);
            if (geometry is null)
            {
                continue;
            }

            bool isOn = lit && segments.Contains(segment, StringComparison.Ordinal);
            // 熄灭段保留残影（原型 alpha 0.12），让数位格的骨架始终可辨。
            target.FillGeometry(geometry, isOn ? onBrush : offBrush);
        }

        target.Transform = caller;
    }

    /// <summary>
    /// 左下指针式增压小表（-1.0~3.0 bar）。
    /// <para>
    /// 圆心：沿 <see cref="StartAngleDeg"/> 外推 <see cref="BoostDistance"/>，
    /// 再左移 <see cref="BoostShiftX"/>；纵向由 <c>Cy + DialR - BoostR - BoostShiftY</c> 定，
    /// 与原型 <c>by = cy + R - BR - DY</c> 逐字一致。
    /// </para>
    /// <para>
    /// 小表盘面与主盘**共用 <see cref="FaceAlpha"/> = 0.30**（用户要求两处一起调）。
    /// </para>
    /// </summary>
    private void DrawBoostGauge(ID2D1RenderTarget target, float boost)
    {
        float bx = Cx + (MathF.Cos(Deg(StartAngleDeg)) * BoostDistance) - BoostShiftX;
        float by = Cy + DialR - BoostR - BoostShiftY;

        target.FillEllipse(
            new Ellipse(new Vector2(bx, by), BoostR, BoostR),
            GetBrush(target, BoostFaceFill));

        target.DrawEllipse(
            new Ellipse(new Vector2(bx, by), BoostR, BoostR),
            GetBrush(target, BoostFaceStroke),
            2f,
            FlatStroke(target));

        // 5 格 = 4 等分 → -1 / 0 / 1 / 2 / 3 bar，每格 1.0 bar。
        for (int i = 0; i <= 4; i++)
        {
            float angle = Deg(StartAngleDeg) + (Deg(SweepDeg) * (i / 4f));
            Vector2 outer = PointOnFrom(bx, by, BoostR - 6.6f, angle);
            Vector2 inner = PointOnFrom(bx, by, BoostR - 13.2f, angle);
            target.DrawLine(outer, inner, GetBrush(target, BoostTickColor), 2.3f);
        }

        // 0 bar 分界线：真空段与正压段交界，更长更亮。
        {
            float angle = Deg(StartAngleDeg) + (Deg(SweepDeg) * BoostZeroFraction);
            Vector2 outer = PointOnFrom(bx, by, BoostR - 4.4f, angle);
            Vector2 inner = PointOnFrom(bx, by, BoostR - 15.4f, angle);
            target.DrawLine(outer, inner, GetBrush(target, BoostZeroColor), 2.8f);
        }

        // 量程数字 -1 / 0 / 1 / 2 / 3（原型 BR-26），**画在指针之前** —— 与原型一致，
        // 指针压在数字上方。原型注释对此的解释：「小表本来就该这样，真车增压表的数字就在指针底下」。
        for (int i = 0; i <= 4; i++)
        {
            float angle = Deg(StartAngleDeg) + (Deg(SweepDeg) * (i / 4f));
            Vector2 pos = PointOnFrom(bx, by, BoostNumberR, angle);
            Color4 color = i == 1 ? BoostZeroColor : BoostTickNumber;
            DrawCenteredText(target, _boostTickFormat, (i - 1).ToString(CultureInfo.InvariantCulture), pos, color, 24f, 20f);
        }

        // 小黄点：增压转正（>0 bar）才点亮，位置与半径必须**完全盖住**「1」那个刻度数字。
        // 「1」的墨迹约 5.2×11.5、半对角 6.31px，所以实体半径取 7（留 0.69px 余量）；
        // 若按 5 画只盖住中间一截、上下两端会露出来 —— 实测出图确认过。
        // 画在数字之后、指针之前：盖住数字的同时不挡指针。
        if (boost > 0f)
        {
            Vector2 dotPos = PointOnFrom(bx, by, BoostNumberR, Deg(StartAngleDeg) + (Deg(SweepDeg) * 0.5f));
            target.FillEllipse(
                new Ellipse(dotPos, BoostDotR * 1.36f, BoostDotR * 1.36f),
                GetBrush(target, WithAlpha(AmberGlow, 0.30f)));
            target.FillEllipse(new Ellipse(dotPos, BoostDotR, BoostDotR), GetBrush(target, AmberGlow));
        }

        float valueAngle = Deg(StartAngleDeg) + (Deg(SweepDeg) * Math.Clamp((boost - BoostMin) / (BoostMax - BoostMin), 0f, 1f));
        DrawNeedleLine(target, bx, by, valueAngle, BoostR - 19.8f, 4.4f, 3.3f, RedRed);

        target.FillEllipse(
            new Ellipse(new Vector2(bx, by), 5.5f, 5.5f),
            GetBrush(target, HubFill));

        target.DrawEllipse(
            new Ellipse(new Vector2(bx, by), 5.5f, 5.5f),
            GetBrush(target, RedRed),
            1.6f,
            FlatStroke(target));

        DrawBoostValue(target, bx, by, boost);
    }

    /// <summary>
    /// 增压读数 <c>+0.40 bar</c>：**定宽**，且「数值 + 单位」作为一个**整体**居中于小表圆心。
    /// <para>
    /// 项目 2026-11-26 定的标准：恒两位小数、正数带 <c>+</c>、字符数恒为 5。
    /// 用户这次也明确要求「增压部分数字固定宽度」，所以走
    /// <see cref="HudDraw.BuildSignedCells"/> + <see cref="HudDraw.FixedCells"/>。
    /// </para>
    /// <para>
    /// ⚠️ 两条踩过的坑：
    /// ① 别整串 <c>DrawText</c> —— <c>-0.76</c>(56px) 与 <c>+0.00</c>(60px) 宽度不同，整块会左右浮动；
    /// ② 别只让数值居中、把 <c>bar</c> 贴右边 —— 整行重心偏右，
    ///    用户当时原话是「`+0.00 bar` 是一个整体，要和增压表居中对齐」。
    /// </para>
    /// </summary>
    private void DrawBoostValue(ID2D1RenderTarget target, float bx, float by, float boost)
    {
        if (_boostCells.Length == 0)
        {
            return;
        }

        string boostText = HudDraw.Signed(boost, HudDraw.BoostDecimals);

        float valueWidth = 0f;
        foreach (float cell in _boostCells)
        {
            valueWidth += cell;
        }

        const float UnitGap = 5f;
        float unitWidth = HudDraw.MeasureAdvance(_dwrite, _boostValueFormat, "bar");
        float groupWidth = valueWidth + UnitGap + unitWidth;
        float groupLeft = bx - (groupWidth / 2f);
        float textY = by + BoostR + 13f;

        HudDraw.FixedCells(
            target,
            boostText,
            _boostValueFormat,
            GetBrush(target, BoostValueColor),
            groupLeft + (valueWidth / 2f),
            textY,
            _boostCells,
            24f);

        HudDraw.Text(
            target,
            "bar",
            _boostValueFormat,
            GetBrush(target, BoostUnitColor),
            groupLeft + valueWidth + UnitGap,
            textY - 12f,
            unitWidth + 6f,
            24f);
    }

    /// <summary>档位文本：0 → N、-1 → R、1..10 原样、11 → 沿用上一档（换挡中）。</summary>
    private string _stableGearText = "N";

    private string FormatGear(int gearNumber)
    {
        // 档位 11 表示「换挡中」，绘制侧一律沿用上一档；单帧发 11 只会读到初值。
        if (gearNumber is >= 1 and <= 10)
        {
            _stableGearText = gearNumber.ToString(CultureInfo.InvariantCulture);
        }
        else if (gearNumber == 0)
        {
            _stableGearText = "N";
        }
        else if (gearNumber < 0)
        {
            _stableGearText = "R";
        }

        return _stableGearText;
    }

    // ── 绘制原语 ──────────────────────────────────────────────────────────

    private static float Deg(float degrees) => degrees * MathF.PI / 180f;

    private static Vector2 PointOn(float radius, float angleRad)
        => new(Cx + (MathF.Cos(angleRad) * radius), Cy + (MathF.Sin(angleRad) * radius));

    private static Vector2 PointOnFrom(float cx, float cy, float radius, float angleRad)
        => new(cx + (MathF.Cos(angleRad) * radius), cy + (MathF.Sin(angleRad) * radius));

    private void DrawArcFrom(
        ID2D1RenderTarget target,
        float cx,
        float cy,
        float radius,
        float fromRad,
        float toRad,
        Color4 color,
        float width)
    {
        if (Math.Abs(toRad - fromRad) < 0.001f)
        {
            return;
        }

        // 弧几何每帧现建-销。**不做缓存是刻意的**：实测东京霓虹加角度量化几何缓存后
        // draw 中位数一点没降，而量化会引入转速死区（0.5° ≈ 14.8rpm）。本仪表同理不值得缓存。
        using ID2D1PathGeometry geometry = BuildArcGeometry(target.Factory, cx, cy, radius, fromRad, toRad);
        target.DrawGeometry(geometry, GetBrush(target, color), width, FlatStroke(target));
    }

    private static ID2D1PathGeometry BuildArcGeometry(
        ID2D1Factory factory,
        float cx,
        float cy,
        float radius,
        float fromRad,
        float toRad)
    {
        bool clockwise = toRad >= fromRad;
        float span = Math.Abs(toRad - fromRad);

        Vector2 start = new(cx + (MathF.Cos(fromRad) * radius), cy + (MathF.Sin(fromRad) * radius));
        Vector2 end = new(cx + (MathF.Cos(toRad) * radius), cy + (MathF.Sin(toRad) * radius));

        ID2D1PathGeometry geometry = factory.CreatePathGeometry();
        using (ID2D1GeometrySink sink = geometry.Open())
        {
            sink.BeginFigure(start, FigureBegin.Hollow);
            sink.AddArc(new ArcSegment
            {
                Point = end,
                Size = new Vortice.Mathematics.Size(radius, radius),
                RotationAngle = 0f,
                SweepDirection = clockwise ? SweepDirection.Clockwise : SweepDirection.CounterClockwise,
                ArcSize = span > MathF.PI ? ArcSize.Large : ArcSize.Small,
            });
            sink.EndFigure(FigureEnd.Open);
            sink.Close();
        }

        return geometry;
    }

    private void DrawNeedleLine(
        ID2D1RenderTarget target,
        float angleRad,
        float length,
        float tail,
        float width,
        Color4 color)
        => DrawNeedleLine(target, Cx, Cy, angleRad, length, tail, width, color);

    private void DrawNeedleLine(
        ID2D1RenderTarget target,
        float cx,
        float cy,
        float angleRad,
        float length,
        float tail,
        float width,
        Color4 color)
    {
        Vector2 dir = new(MathF.Cos(angleRad), MathF.Sin(angleRad));
        Vector2 from = new(cx - (dir.X * tail), cy - (dir.Y * tail));
        Vector2 to = new(cx + (dir.X * length), cy + (dir.Y * length));
        target.DrawLine(from, to, GetBrush(target, color), width, RoundStroke(target));
    }

    private void DrawCenteredText(
        ID2D1RenderTarget target,
        IDWriteTextFormat? format,
        string text,
        Vector2 center,
        Color4 color,
        float halfWidth,
        float halfHeight)
    {
        if (format is null)
        {
            return;
        }

        target.DrawText(
            text,
            format,
            new Vortice.Mathematics.Rect(
                center.X - halfWidth,
                center.Y - halfHeight,
                halfWidth * 2f,
                halfHeight * 2f),
            GetBrush(target, color));
    }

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
        => new(color.R, color.G, color.B, Math.Clamp(alpha, 0f, 1f));

    /// <summary>
    /// 量 0~9 里最宽的字符宽度。
    /// <para>
    /// ⚠️ **必须把 <paramref name="dwrite"/> 传进去** —— <see cref="HudDraw.MeasureAdvance"/>
    /// 在 dwrite 为 null 时直接返回 0，步进会全变 0、文字挤成一坨或不显示。
    /// </para>
    /// </summary>
    private static float MeasureWidestDigit(IDWriteFactory? dwrite, IDWriteTextFormat? format)
    {
        float widest = 0f;
        for (char c = '0'; c <= '9'; c++)
        {
            widest = Math.Max(widest, HudDraw.MeasureAdvance(dwrite, format, c.ToString()));
        }

        return widest;
    }

    private IDWriteTextFormat? CreateFormat(float size, FontWeight weight)
    {
        if (_dwrite is null)
        {
            return null;
        }

        // 7 参重载必须显式给字体集合（第 2 参）；自定义字体没加载时传 null! 走系统回退。
        // 少写一个参数编译器会按位置错配，把 weight 当集合用。
        IDWriteTextFormat format = _fonts is not null
            ? _dwrite.CreateTextFormat(_family, _fonts, weight, FontStyle.Normal, FontStretch.Normal, size, "zh-CN")
            : _dwrite.CreateTextFormat(_family, null!, weight, FontStyle.Normal, FontStretch.Normal, size, "zh-CN");

        format.TextAlignment = TextAlignment.Center;
        format.ParagraphAlignment = ParagraphAlignment.Center;
        format.WordWrapping = WordWrapping.NoWrap;
        return format;
    }

    // ── 配色（原型值）──────────────────────────────────────────────

    /// <summary>
    /// 主盘面底色 <c>#0a0b0f</c>，透明度 <see cref="FaceAlpha"/>。
    /// </summary>
    private static readonly Color4 FaceFill = new(0x0A / 255f, 0x0B / 255f, 0x0F / 255f, FaceAlpha);

    /// <summary>
    /// 盘面底色不透明度。0 = 全透，1 = 不透明。
    /// <para>
    /// 2026-12-02 用户要求「这个仪表和增压小表需要黑色背景 30% 透明度」，
    /// 主盘与增压小表**共用这一个常量**（同 Rally King 的做法，用户要求两处一起调）。
    /// </para>
    /// </summary>
    private const float FaceAlpha = 0.30f;

    /// <summary>盘面描边 <c>rgba(255,255,255,.25)</c>。</summary>
    private static readonly Color4 FaceStroke = new(1f, 1f, 1f, 0.25f);

    /// <summary>盘内细装饰环 <c>rgba(255,255,255,.06)</c>。</summary>
    private static readonly Color4 InnerRingStroke = new(1f, 1f, 1f, 0.06f);

    /// <summary>主色红 <c>#ff2f45</c>（红区弧、指针、轴心描边）。</summary>
    private static readonly Color4 RedRed = new(0xFF / 255f, 0x2F / 255f, 0x45 / 255f, 1f);

    /// <summary>刻度红 <c>#ff3b5c</c>（原型红区刻度单独一种红）。</summary>
    private static readonly Color4 TickRed = new(0xFF / 255f, 0x3B / 255f, 0x5C / 255f, 1f);

    private static readonly Color4 TickMajor = new(1f, 1f, 1f, 0.95f);
    private static readonly Color4 TickMinor = new(1f, 1f, 1f, 0.40f);
    private static readonly Color4 TickNumber = new(1f, 1f, 1f, 0.92f);
    private static readonly Color4 LabelDim = new(1f, 1f, 1f, 0.50f);
    private static readonly Color4 SpeedWhite = new(1f, 1f, 1f, 1f);

    /// <summary>轴心暗底 <c>#111318</c>。</summary>
    private static readonly Color4 HubFill = new(0x11 / 255f, 0x13 / 255f, 0x18 / 255f, 1f);

    /// <summary>琥珀 <c>#ffb02e</c>（SHIFT 灯亮起、增压正压指示点）。</summary>
    private static readonly Color4 AmberGlow = new(0xFF / 255f, 0xB0 / 255f, 0x2E / 255f, 1f);

    /// <summary>SHIFT 灯未亮时的暗棕底 <c>#241d10</c>。</summary>
    private static readonly Color4 ShiftLampOff = new(0x24 / 255f, 0x1D / 255f, 0x10 / 255f, 1f);

    private static readonly Color4 ShiftLampOn = new(0xFF / 255f, 0xB0 / 255f, 0x2E / 255f, 1f);

    /// <summary>SHIFT 灯文字：亮起时深墨 <c>#1a1206</c>、未亮时暗棕 <c>#5a4a28</c>。</summary>
    private static readonly Color4 ShiftLampTextOn = new(0x1A / 255f, 0x12 / 255f, 0x06 / 255f, 1f);
    private static readonly Color4 ShiftLampTextOff = new(0x5A / 255f, 0x4A / 255f, 0x28 / 255f, 1f);

    /// <summary>档位窗琥珀底（原型与 SHIFT 亮起同色）。</summary>
    private static readonly Color4 GearWindowFill = new(0xFF / 255f, 0xB0 / 255f, 0x2E / 255f, 1f);

    /// <summary>档位窗外框 <c>rgba(255,224,176,.55)</c>。</summary>
    private static readonly Color4 GearWindowStroke = new(0xFF / 255f, 0xE0 / 255f, 0xB0 / 255f, 0.55f);

    /// <summary>七段点亮色（深墨 <c>#1a1206</c>）。</summary>
    private static readonly Color4 GearSegmentOn = new(0x1A / 255f, 0x12 / 255f, 0x06 / 255f, 1f);

    /// <summary>
    /// 七段熄灭残影 <c>#7a5410</c> 的 **12% 透明度**（原型 <c>alpha * .12</c>，alpha 取 0.95）。
    /// <para>
    /// ⚠️ **不能直接用实色**：十位格平时画「整格七段残影」，若按实色 #7a5410 画满，
    /// 那一格看上去就是一个完整的亮「8」，档位 3 会被读成「83」—— 实测出图确认过。
    /// 残影的作用只是给数位格一个骨架，必须压得很淡。
    /// </para>
    /// </summary>
    private static readonly Color4 GearSegmentOff = new(0x7A / 255f, 0x54 / 255f, 0x10 / 255f, 0.95f * 0.12f);

    /// <summary>增压小表盘面 <c>#0a0b0f</c>，与主盘共用 <see cref="FaceAlpha"/>。</summary>
    private static readonly Color4 BoostFaceFill = new(0x0A / 255f, 0x0B / 255f, 0x0F / 255f, FaceAlpha);

    /// <summary>增压小表描边 <c>rgba(255,255,255,.25)</c>（与主盘同一档）。</summary>
    private static readonly Color4 BoostFaceStroke = new(1f, 1f, 1f, 0.25f);

    private static readonly Color4 BoostTickColor = new(1f, 1f, 1f, 0.70f);    private static readonly Color4 BoostZeroColor = new(0xFF / 255f, 0xB0 / 255f, 0x2E / 255f, 0.95f);

    /// <summary>增压量程数字：0 那一格加重（琥珀），其余半透白。</summary>
    private static readonly Color4 BoostTickNumber = new(1f, 1f, 1f, 0.50f);

    private static readonly Color4 BoostValueColor = new(0xF2 / 255f, 0xF3 / 255f, 0xF7 / 255f, 0.85f);

    /// <summary>增压读数的单位 `bar`，比数值暗一档。</summary>
    private static readonly Color4 BoostUnitColor = new(0xF2 / 255f, 0xF3 / 255f, 0xF7 / 255f, 0.55f);

    public void Dispose()
    {
        foreach (ID2D1SolidColorBrush brush in _brushes.Values)
        {
            brush.Dispose();
        }

        _brushes.Clear();

        _roundStroke?.Dispose();
        _flatStroke?.Dispose();

        _speedFormat?.Dispose();
        _kmhFormat?.Dispose();
        _rpmLabelFormat?.Dispose();
        _shiftFormat?.Dispose();
        _tickNumberFormat?.Dispose();
        _boostValueFormat?.Dispose();
        _boostTickFormat?.Dispose();
    }
}
