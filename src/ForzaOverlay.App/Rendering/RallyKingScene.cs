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
/// Rally King（FH5 越野拉力）单表渲染器：28 段琥珀分段环 + 螺栓中央盘 + 左下指针式增压小表。
/// 几何来自原型 <c>temp/Rally King.html</c>。
/// <para>
/// 原型画布 460×380（增压小表左移后为守住出画布加了 PAD=80），
/// 但实际绘制内容包围盒是 <c>x=[76.7,581.2] y=[46.6,401.9]</c> ——
/// 2026-12-02 用户拍板「裁到内容紧贴」，所以对外基准取 <b>505×356</b>，
/// 内部坐标仍是原型原值，靠 <see cref="ShiftX"/> / <see cref="ShiftY"/> 平移吸收。
/// </para>
/// <para>
/// 角度制跟咬地鲨 / ES / 极简弧环同系（SVG 制）：<c>0° = 正右</c>、y 轴向下、
/// <see cref="PointOn"/> 用 <c>cos/sin</c>。不要和仿NFS19 / SHIFT TREE 的
/// 「0° 正上、sin/-cos」混用 —— 混了整条环会转偏，编译却零错误。
/// </para>
/// <para>
/// **本仪表没有呼吸辉光、没有扬尘粒子动画**（2026-12-02 用户要求：
/// 「仪表以外的动画都不要，纯属浪费性能」）。唯一随时间变化的是红区爆闪，
/// 而且它是**离散闪烁**不是连续插值，由 <see cref="RallyBlink"/> 单独驱动。
/// </para>
/// </summary>
internal sealed class RallyKingScene : IDisposable
{
    // ── 基准与坐标 ──

    /// <summary>对外基准宽：内容包围盒 416 + 左右各 5px 安全边距。</summary>
    internal const float BaseWidth = 426f;

    /// <summary>对外基准高：内容包围盒 294 + 上下各 5px 安全边距。</summary>
    internal const float BaseHeight = 304f;

    /// <summary>
    /// 内容平移量。原型绘制内容在 canvas 坐标下 bbox 为
    /// <c>x=[4.7,420.5] y=[25.5,319.5]</c>，左边界减 5px 安全边距后落到 0 附近。
    /// <para>
    /// ⚠️ **别再从渲染出来的整页截图量这个值**：页面背景是渐变暗色，
    /// 按 <c>lum&gt;25</c> 取内容会把背景边缘也算进去，实测得 504×355 的假值 ——
    /// 真实内容只有 416×294（2026-12-02 踩过）。
    /// </para>
    /// </summary>
    private const float ShiftX = 0.3f;
    private const float ShiftY = -20.5f;

    /// <summary>
    /// 原型 <c>PAD = 80</c>：绘制函数内部用 380×380 的原始坐标，
    /// 渲染时整体 <c>translate(PAD, 0)</c> 右移，给左移后的增压小表腾地方。
    /// <para>
    /// ⚠️ **这 80px 必须加进圆心**，否则整个表盘会向左偏 80px、增压小表直接出画布。
    /// 实测（2026-12-02）：漏掉时主盘跑到画布左上角、增压表消失。
    /// </para>
    /// </summary>
    private const float Pad = 80f;

    /// <summary>原型主盘圆心 (190,176) + PAD 平移 + 内容平移，最终落在 (270.3,155.5)。</summary>
    private const float Cx = 190f + Pad + ShiftX;
    private const float Cy = 176f + ShiftY;

    // ── 主盘几何（原型值，1:1 不缩放）──

    /// <summary>主环半径（原型 R=144）。28 段琥珀分段环就画在这个半径上。</summary>
    private const float DialR = 144f;

    /// <summary>分段环线宽（原型 13）。</summary>
    private const float SegRingWidth = 13f;

    /// <summary>分段数（原型 N=28）。</summary>
    private const int SegmentCount = 28;

    /// <summary>
    /// 每段两端的角度间隙（原型 0.012 rad）。
    /// </summary>
    /// <remarks>
    /// ⚠️ 这里原来还有一个 <c>RedSegmentStart = 23</c>（写死「末 5 段转红」），
    /// **2026-12-02 已删除**：它是配原型死量程 9000 的值，量程自适应后会比实际红区
    /// 早约 340 转点亮分段环。现在红区起点由 <c>redlineRatio</c> 现算，
    /// 落在哪段就把那段劈开，见 <see cref="DrawSegmentRing"/>。
    /// </remarks>
    private const float SegmentGapRad = 0.012f;

    /// <summary>中央暗盘半径（原型 84）。</summary>
    private const float FaceR = 84f;

    /// <summary>螺栓装饰圈半径（原型 70）与螺柱半径（原型 3）。</summary>
    private const float BoltR = 70f;
    private const float BoltDotR = 3f;

    /// <summary>刻度起点半径（原型 118）、大/小刻度长。</summary>
    private const float TickR = 118f;
    private const float TickLenMajor = 10f;
    private const float TickLenMinor = 5f;

    /// <summary>
    /// 每几个小格一根大刻度。刻度总格数由量程推导（<c>千转数 × 本值</c>），**不写死** ——
    /// 见 <see cref="DrawTicks"/>。
    /// </summary>
    private const int TickMajorEvery = 2;

    /// <summary>数字圈半径（原型 96）。</summary>
    private const float NumberR = 96f;

    /// <summary>表盘起始角 135°（左下），与原型 <c>A0 = π×0.75</c> 一致。</summary>
    private const float StartAngleDeg = 135f;

    /// <summary>扫掠角 270°，与原型 <c>SW = π×1.5</c> 一致。</summary>
    private const float SweepDeg = 270f;

    // ── 增压小表几何 ──

    /// <summary>增压小表半径（原型 BR = 48 × 1.1 = 52.8）。</summary>
    private const float BoostR = 52.8f;

    /// <summary>增压小表圆心外推距离（原型 BD=186，沿 A0 方向）。</summary>
    private const float BoostDistance = 186f;

    /// <summary>增压小表整体左移量（原型 SHIFT=80）。</summary>
    private const float BoostShiftX = 80f;

    /// <summary>增压小表整体上移量（原型 DY=25）。</summary>
    private const float BoostShiftY = 25f;

    /// <summary>增压量程：-1.0 ~ 3.0 bar（2026-12-02 用户确认，与其它 4 款统一）。</summary>
    private const float BoostMin = -1.0f;
    private const float BoostMax = 3.0f;

    /// <summary>0 bar 在量程上的位置 = (0 - (-1)) / (3 - (-1)) = 0.25。</summary>
    private const float BoostZeroFraction = (0f - BoostMin) / (BoostMax - BoostMin);

    /// <summary>指针推进环半径（原型 BR - 9.9）、线宽（原型 5）。</summary>
    private const float BoostArcR = BoostR - 9.9f;
    private const float BoostArcWidth = 5f;

    // ── 动画 ──

    /// <summary>
    /// 红区爆闪频率（次/秒）。原型是 <c>floor(t*10) % 2</c> 即每秒 5 次，
    /// 2026-12-02 用户要求降到 **每秒 4 次**（更稳、不晃眼）。
    /// </summary>
    private const float BlinkHz = 4f;

    /// <summary>爆闪时压到的亮度（原型 0.4）。</summary>
    private const float BlinkDimAlpha = 0.4f;

    /// <summary>
    /// 爆闪起始点：**红区段内 25% 处**。
    /// 2026-12-02 用户举例：「红区从 7000 转开始、9000 转结束，那就从 7500 转开始闪」。
    /// 即 <c>redlineRatio + (1 - redlineRatio) × 0.25</c>。
    /// </summary>
    private const float BlinkStartFraction = 0.25f;

    private float _blinkPhase;

    // ── 状态 ──

    private readonly IDWriteFactory? _dwrite;
    private readonly IDWriteFontCollection? _fonts;
    private readonly string _family;

    private readonly IDWriteTextFormat? _gearFormat;
    private readonly IDWriteTextFormat? _speedFormat;
    private readonly IDWriteTextFormat? _gearLabelFormat;
    private readonly IDWriteTextFormat? _kmhFormat;
    private readonly IDWriteTextFormat? _rpmLabelFormat;
    private readonly IDWriteTextFormat? _tickNumberFormat;
    private readonly IDWriteTextFormat? _boostValueFormat;
    private readonly IDWriteTextFormat? _boostTickFormat;

    private readonly Dictionary<uint, ID2D1SolidColorBrush> _brushes = [];

    /// <summary>
    /// 数值的**定宽格宽**（构造期按字体实测一次）。
    /// <para>
    /// 2026-12-02 用户反馈「增压数字和速度数字一直在晃动」：不同数字宽窄不同，
    /// 整串居中时每换一个数就重新居中，肉眼就是在抖。
    /// 项目里 <see cref="HudDraw.FixedCells"/> 已经解决过同一个问题（增压读数不跳动），
    /// 这里沿用同一套做法：逐字符占固定格，**总宽恒定**，数字怎么变都不重新居中。
    /// </para>
    /// </summary>
    private float _digitCell;

    /// <summary>
    /// <summary>
    /// 速度数字的**步进宽度**（构造期按 `_speedFormat` 实测）。
    /// </summary>
    private float _speedStep;

    /// <summary>
    /// 增压读数的**步进宽度**（构造期按 `_boostValueFormat` 实测）。
    /// <para>
    /// ⚠️ **必须单独量**：速度字号 38px、增压字号 15.4px，差 2.5 倍。
    /// 2026-12-02 我错用了速度的 `_digitCell` 去排增压读数，
    /// 结果 `+0.00` 被摊成 `+ 0 . 0 0` —— 字距是按 38px 字号算的，对 15.4px 的字太宽了。
    /// </para>
    /// </summary>

    /// <summary>
    /// 增压读数的**逐字符格宽**（符号 / 数字 / 小数点各一种，构造期实测一次）。
    /// 由 <see cref="HudDraw.BuildSignedCells"/> 生成，配合 <see cref="HudDraw.FixedCells"/>
    /// 使用 —— 这是项目 2026-11-26 为增压读数专门定的方案，总宽恒定且字距均匀。
    /// </summary>
    private float[] _boostCells = [];

    /// <summary>增压读数字符数：符号 + 1 位整数 + 小数点 + 2 位小数 = 5（恒为 5）。</summary>

    /// <summary>
    /// 螺栓盘的 4 颗装饰螺柱位置，构造期算一次（角度恒定，每帧不变）。
    /// </summary>
    private readonly Vector2[] _bolts = new Vector2[4];

    internal RallyKingScene(IDWriteFactory? dwrite, IDWriteFontCollection? customFonts)
    {
        _dwrite = dwrite;
        _fonts = customFonts;
        _family = FindFamilyName(customFonts) ?? "Rajdhani";

        _gearFormat = CreateFormat(GearSize, FontWeight.Bold);
        _speedFormat = CreateFormat(SpeedSize, FontWeight.Bold);
        _gearLabelFormat = CreateFormat(GearLabelSize, FontWeight.Bold);
        _kmhFormat = CreateFormat(KmhSize, FontWeight.Bold);
        _rpmLabelFormat = CreateFormat(RpmLabelSize, FontWeight.Bold);
        _tickNumberFormat = CreateFormat(TickNumberSize, FontWeight.Bold);
        _boostValueFormat = CreateFormat(BoostValueSize, FontWeight.Bold);
        _boostTickFormat = CreateFormat(BoostTickSize, FontWeight.Bold);

        for (int i = 0; i < _bolts.Length; i++)
        {
            _bolts[i] = PointOn(BoltR, (MathF.PI / 4f) + (i * MathF.PI / 2f));
        }

        // 定宽步进：**每个字号各量各的**，不能混用（速度 38px vs 增压 15.4px）。
        // 系数 1.0 = 字体自然 advance，逐格居中即等宽数字。
        _digitCell = MeasureWidestDigit(dwrite, _speedFormat);
        _speedStep = _digitCell * DigitStepRatio;

        // 增压读数定槽：符号格 / 数字格 / 小数点格各用自己的实测宽度。
        _boostCells = HudDraw.BuildSignedCells(dwrite, _boostValueFormat, HudDraw.BoostDecimals, BoostValueSize);
    }

    /// <summary>
    /// 数字步进系数：**1.0 = 用字体自身的自然 advance**，也就是等宽数字的标准做法。
    /// <para>
    /// ⚠️ 2026-12-02 这里踩过两次：
    /// ① 先用 0.62 想把字距收窄，结果 38px 的数字只占 13.6px 步进，**互相压住挤成一坨**
    ///    （用户实拍反馈「速度和增压数字挤得比较严重」）；
    /// ② 更早还错用过速度的 advance 去排增压读数（字号差 2.5 倍），被摊成 `+ 0 . 0 0`。
    /// </para>
    /// <para>
    /// 正确做法就是 **1.0**：每格 = 该字号的数字自然宽度，逐格居中即得等宽数字，
    /// 既不会挤也不会散。想调字距再动这个值，但 1.0 才是常态。
    /// </para>
    /// </summary>
    private const float DigitStepRatio = 1.0f;

    /// <summary>
    /// 量 0~9 里最宽的字符宽度。
    /// <para>
    /// ⚠️ **必须把 <paramref name="dwrite"/> 传进去** —— `MeasureAdvance` 在 dwrite 为 null 时
    /// 直接返回 0，步进会全变 0、文字挤成一坨或不显示。2026-12-02 这里差点写错。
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

    // ── 字号（原型值）──

    private const float GearSize = 74f;
    private const float SpeedSize = 38f;
    private const float GearLabelSize = 10f;
    private const float KmhSize = 11f;
    private const float RpmLabelSize = 9f;
    private const float TickNumberSize = 12f;
    private const float BoostValueSize = 15.4f;
    private const float BoostTickSize = 8.5f;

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
        int viewportHeight,
        double deltaSeconds)
    {
        float widthRatio = layout.WidthRatio > 0 ? (float)layout.WidthRatio : 0.35f;
        float scale = Math.Clamp(widthRatio * viewportWidth / BaseWidth, 0.05f, 20f);
        float left = viewportX + (float)(layout.X * viewportWidth);
        float top = viewportY + (float)(layout.Y * viewportHeight);

        float spanRpm = ResolveTachoSpan(maxRpm);
        float redlineRatio = ResolveRedlineRatio(learner, packet, hasPacket, maxRpm, spanRpm, useLearnedRedline);
        float rpmRatio = hasPacket ? Math.Clamp(packet.CurrentEngineRpm / spanRpm, 0f, 1f) : 0f;
        float boostValue = hasPacket ? Math.Clamp(packet.BoostBar, BoostMin, BoostMax) : 0f;

        _blinkPhase += (float)deltaSeconds * BlinkHz;

        Matrix3x2 caller = target.Transform;
        target.Transform = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(left, top);

        DrawSegmentRing(target, rpmRatio, redlineRatio);
        DrawCenterFace(target);
        DrawTicks(target, spanRpm, redlineRatio);
        DrawNumbers(target, spanRpm, redlineRatio);
        DrawStaticLabels(target);
        DrawGearAndSpeed(target, packet, hasPacket);
        DrawBoostGauge(target, boostValue);

        target.Transform = caller;
    }

    /// <summary>
    /// 转速量程：按千转向上取整（7500→8 千转），夹在 4~16。
    /// 与 ES / 极简弧环 / 咬地鲨各自维护一份 —— 单表按整数千转标数字，零头量程没法标刻度。
    /// </summary>
    private static float ResolveTachoSpan(float maxRpm)
    {
        int thousands = (int)Math.Ceiling(Math.Max(maxRpm, 1000f) / 1000f);
        thousands = Math.Clamp(thousands, 4, 16);
        return thousands * 1000f;
    }

    /// <summary>
    /// 红区起点比例（占表盘量程 <paramref name="spanRpm"/>，可直接当环比例用）。
    /// <para>
    /// learner 返回的是「占 maxRpm」的比例，必须乘 maxRpm 换成真实转速、再除以量程。
    /// 两个分母不同（9500 转车的 spanRpm 是 10000），直接拿返回值当比例会把红区抬高约 4.3pp。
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

    /// <summary>
    /// 28 段琥珀分段环。
    /// <para>
    /// 原型是「百分比连续填充」：每段按 <c>segFill = clamp((f - i/N) * N, 0, 1)</c>
    /// 画到它被覆盖的比例，所以走起来连续、看上去仍是一格格。
    /// 暗底每段永远画满，未点亮部分就是它。
    /// </para>
    /// <para>
    /// 段色：**红区起点落在哪就在哪变色，不认段号**（2026-12-02 修，第三个坑）。
    /// 红区起点恰好落在某段中间时，那一段被**劈成两截**：前半琥珀、后半红。
    /// 这样分段环与刻度线、刻度数字、爆闪起点用的是**同一个** <paramref name="redlineRatio"/>，
    /// 四条视觉线索严格同阈值，不会「分段环先红、刻度后红」。
    /// </para>
    /// <para>
    /// ⚠️ 原来写死 `i &gt;= 23`（= 23/28 ≈ 82.14%），那是配原型死量程 9000 的。
    /// 量程与红区都自适应后，实测同一辆车红区在 8553 转（85.5%），
    /// 而写死的段号在第 8214 转就红 —— 早 339 转，表现为
    /// 「Rally King 的红区比其他带刻度的仪表提前点亮」（用户实测反馈）。
    /// 这正是 <c>agent_docs/lessons/rendering.md</c>「原型写死值是配它那份固定量程的」那条。
    /// </para>
    /// <para>
    /// 爆闪仍从「红区段内 25%」开始，只影响**已经点亮的红段**，不改变哪部分红。
    /// </para>
    /// </summary>
    private void DrawSegmentRing(ID2D1RenderTarget target, float rpmRatio, float redlineRatio)
    {
        float blinkStart = redlineRatio + ((1f - redlineRatio) * BlinkStartFraction);
        // 离散闪烁：BlinkPhase 落在奇数半周期时压暗，不是插值。
        bool blinkOn = _blinkPhase % 2f >= 1f;
        bool shouldBlink = rpmRatio >= blinkStart && blinkOn;

        // 红区起点的**实际角度**：整条弧按比例取，不吸附到段边界。
        float redAngle = Deg(StartAngleDeg) + (Deg(SweepDeg) * redlineRatio);

        for (int i = 0; i < SegmentCount; i++)
        {
            float a0 = Deg(StartAngleDeg) + Deg(SweepDeg) * ((float)i / SegmentCount) + SegmentGapRad;
            float a1 = Deg(StartAngleDeg) + Deg(SweepDeg) * ((float)(i + 1) / SegmentCount) - SegmentGapRad;

            // 暗底：每段都画满，未点亮就是它。
            DrawArc(target, DialR, a0, a1, SegTrack, SegRingWidth, FlatStroke(target));

            float segFill = Math.Clamp((rpmRatio - ((float)i / SegmentCount)) * SegmentCount, 0f, 1f);
            if (segFill <= 0f)
            {
                continue;
            }

            float aEnd = a0 + ((a1 - a0) * segFill);

            // 把本段被点亮的部分按红区起点劈开：两边可能有一边是空的。
            float amberEnd = Math.Min(aEnd, redAngle);
            float redStart = Math.Max(a0, redAngle);

            if (amberEnd > a0)
            {
                DrawArc(target, DialR, a0, amberEnd, SegAmber, SegRingWidth, FlatStroke(target));
            }

            if (aEnd > redStart)
            {
                Color4 red = shouldBlink
                    ? WithAlpha(SegRed, SegRed.A * BlinkDimAlpha)
                    : SegRed;
                DrawArc(target, DialR, redStart, aEnd, red, SegRingWidth, FlatStroke(target));
            }
        }
    }

    /// <summary>中央暗盘 + 4 颗螺栓装饰。</summary>
    private void DrawCenterFace(ID2D1RenderTarget target)
    {
        target.FillEllipse(
            new Ellipse(new Vector2(Cx, Cy), FaceR, FaceR),
            GetBrush(target, FaceFill));

        target.DrawEllipse(
            new Ellipse(new Vector2(Cx, Cy), FaceR, FaceR),
            GetBrush(target, FaceStroke),
            2f,
            FlatStroke(target));

        // ⚠️ `_bolts` 里存的是 **PointOn 返回的绝对坐标**（已含 Cx/Cy），
        //    这里不能再加一次 —— 2026-12-02 就是加了两次，四颗螺栓被推到 (590,360)，
        //    整个跑出 426×304 画布，肉眼看就是「背景里没有那四个小圆点」。
        foreach (Vector2 bolt in _bolts)
        {
            target.FillEllipse(
                new Ellipse(bolt, BoltDotR, BoltDotR),
                GetBrush(target, BoltColor));
        }
    }

    /// <summary>
    /// 刻度：格数**跟量程走**（<c>千转数 × 2</c>），每 2 格 1 大格，越过红区的刻度转红。
    /// 原型里大刻度 alpha .95、小刻度 .4（这里用颜色自带 alpha 表达）。
    /// <para>
    /// ⚠️ **不能写死 18**（2026-12-02 修，这是第二个坑）。原型 18 格 = 9 个数字 × 2，
    /// 那是配死量程 9000 的。数字改成跟量程走后，10000 量程有 11 个数字、间隔 10，
    /// 而写死的 18 格只有 10 个大刻度、间隔 9 —— **大刻度与数字逐级错开**，
    /// 表现为「转速大刻度和对应的数字有点歪」（用户实测反馈）。
    /// 与 <see cref="DriftChainScene"/> / <see cref="RingScene"/> 同一个修法：
    /// <c>tickCount = 数字间隔数 × 2</c>，与 <see cref="DrawNumbers"/> 的 <c>top</c> 同源。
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
    /// 刻度数字 0…N，N = 量程千转数（10000 量程标到 10）。
    /// <para>
    /// ⚠️ **数字个数必须跟量程走**（2026-12-02 修）。原实现写死 <c>0..9</c>，
    /// 是照原型「死量程 9000、9 个数字 ×1000」搬过来的。量程自适应后，
    /// 10000 量程的车满刻度处标的是 **9**，按「×1000 r/min」读就成了 9000 ——
    /// 表底看着少 1000 转（用户实测反馈「Rally King 表底 9000，其它表 10000」）。
    /// 指针位置一直是对的，错的只是那个数字。
    /// </para>
    /// <para>
    /// 变色规则：**数字所在位置的比例 ≥ 红区起点就转红**，与刻度线、分段环同一套口径。
    /// </para>
    /// <para>
    /// ⚠️ 原型写的是写死的 <c>i &gt;= 9 ? 红 : 白</c>（按 9000 量程、8200 红区标定的），
    /// 但本仪表的红区是**学习出来的、随车变化**，写死会导致「红区变了数字不变」。
    /// 2026-12-02 用户从游戏实拍反馈「红区对应的刻度数字也需要变成红色」，改为按
    /// <paramref name="redlineRatio"/> 动态判断 —— 与 <see cref="DrawTicks"/> 完全同口径，
    /// 保证刻度线和数字**同时**变色，不会一个红一个白。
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

            bool inRed = fraction >= redlineRatio;
            Color4 color = inRed ? TickRed : TickNumber;
            DrawCenteredText(target, _tickNumberFormat, i.ToString(CultureInfo.InvariantCulture), pos, color);
        }
    }

    /// <summary>固定标签 «×1000 r/min»（原型 y = cy-62）。</summary>
    private void DrawStaticLabels(ID2D1RenderTarget target)
    {
        DrawCenteredText(target, _rpmLabelFormat, "×1000 r/min", new Vector2(Cx, Cy - 62f), LabelDim);
    }

    /// <summary>
    /// 中央档位（74px 琥珀）+ GEAR 标签 + 车速 + km/h。
    /// 行距取自原型注释：GEAR 从档位上方移到下方（cy+58），km/h 下移到 cy+138 避免重叠。
    /// </summary>
    private void DrawGearAndSpeed(ID2D1RenderTarget target, in ForzaDataPacket packet, bool hasPacket)
    {
        string gearText = hasPacket ? FormatGear(packet.GearNumber) : "N";
        string speedText = hasPacket
            ? ((int)MathF.Round(packet.SpeedKmh)).ToString(CultureInfo.InvariantCulture)
            : "0";

        DrawCenteredText(target, _gearFormat, gearText, new Vector2(Cx, Cy + 4f), GearAmber);
        DrawCenteredText(target, _gearLabelFormat, "GEAR", new Vector2(Cx, Cy + 58f), LabelDim);

        // 速度走**定宽逐位绘制 + 视觉居中**：
        // 格宽固定（等宽数字不挤），锚点按实际位数居中（1 位也居中，不偏左）。
        DrawSpeedValue(
            target,
            _speedFormat,
            speedText,
            new Vector2(Cx, Cy + 112f),
            SpeedWhite);

        DrawCenteredText(target, _kmhFormat, "km/h", new Vector2(Cx, Cy + 138f), LabelDim);
    }

    /// <summary>
    /// 速度定宽绘制：**按实际位数居中**，但格宽用固定的 <see cref="_speedStep"/>。
    /// <para>
    /// 2026-12-02 用户先要「不晃动」、后要「居中」，两者并不冲突：
    /// **居中锚点跟着实际位数走（视觉居中），格宽保持固定（数字本身等宽不挤）。**
    /// 早期版本为了让左缘固定用了左锚，视觉上偏左（用户实拍反馈「需要居中，你选的是对齐」）。
    /// </para>
    /// <para>
    /// ⚠️ 若把 <c>count</c> 固定成 3 槽来居中，1 位数字会明显偏右 ——
    /// 那是「格位居中」不是「视觉居中」。这里用 <c>text.Length</c> 才是视觉居中。
    /// </para>
    /// </summary>
    private void DrawSpeedValue(
        ID2D1RenderTarget target,
        IDWriteTextFormat? format,
        string text,
        Vector2 center,
        Color4 color)
    {
        if (format is null || text.Length == 0)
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
                format,
                GetBrush(target, color),
                startX + (i * _speedStep) + (_speedStep / 2f),
                center.Y,
                // 矩形给足 —— 给正好格宽会把 38px 的字裁掉（实测速度数字整个消失）。
                _speedStep * 2f,
                60f);
        }
    }

    /// <summary>
    /// 左下指针式增压小表（-1.0~3.0 bar）。
    /// <para>
    /// 三处位置调整来自原型注释的累加：外推 BD=186 定基础圆心 → 左移 SHIFT=80 → 上移 DY=25。
    /// 所有长度都从 <see cref="BoostR"/> 派生，以后缩放只改那一个数。
    /// </para>
    /// <para>
    /// 推进环**从零位起长**：真空往左、正压往右。真空用灰调、正压用琥珀 ——
    /// 颜色本身表达正负压，是状态语义而不是换配色。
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

        // 底环：整圈 270° 淡底。
        DrawArcFrom(target, bx, by, BoostArcR, Deg(StartAngleDeg),
            Deg(StartAngleDeg) + Deg(SweepDeg), BoostTrack, BoostArcWidth);

        float zeroAngle = Deg(StartAngleDeg) + (Deg(SweepDeg) * BoostZeroFraction);
        float boostFraction = Math.Clamp((boost - BoostMin) / (BoostMax - BoostMin), 0f, 1f);
        float valueAngle = Deg(StartAngleDeg) + (Deg(SweepDeg) * boostFraction);

        if (boost < 0f)
        {
            DrawArcFrom(target, bx, by, BoostArcR, valueAngle, zeroAngle, BoostVacuum, BoostArcWidth);
        }
        else if (boost > 0.02f)
        {
            DrawArcFrom(target, bx, by, BoostArcR, zeroAngle, valueAngle, BoostPositive, BoostArcWidth);
        }

        // 量程数字 -1 / 0 / 1 / 2 / 3，放在刻度内圈、指针尖以内，指针扫过不会压字。
        for (int i = 0; i <= 4; i++)
        {
            float angle = Deg(StartAngleDeg) + (Deg(SweepDeg) * (i / 4f));
            Vector2 pos = PointOnFrom(bx, by, BoostR - 24f, angle);
            Color4 color = i == 1 ? BoostZeroColor : BoostTickNumber;
            DrawCenteredText(target, _boostTickFormat, (i - 1).ToString(CultureInfo.InvariantCulture), pos, color);
        }

        // 指针：长度 BR-19.8、尾部 3.3、粗细 3.3。
        DrawNeedle(target, bx, by, valueAngle, BoostR - 19.8f, 3.3f, 3.3f, NeedleColor);

        target.FillEllipse(
            new Ellipse(new Vector2(bx, by), 4.4f, 4.4f),
            GetBrush(target, SegAmber));

        // 增压读数：**直接用项目现成的定槽方案 `HudDraw.BuildSignedCells` + `FixedCells`**。
        // <para>
        // 这是 2026-11-26 项目级统一时为增压读数专门写的：符号格 / 数字格 / 小数点格
        // **各用自己的实测宽度**，总宽恒定、字距均匀 —— 正好解决这里的两个问题。
        // </para>
        // <para>
        // ⚠️ 2026-12-02 我在这个仪表里手搓了两版都失败：
        //  ① 整串 `DrawText` —— `-0.76`(56px) 与 `+0.00`(60px) 宽度不同，整块左右浮动；
        //  ② 逐位 + 统一格宽 —— 小数点很窄却占满一个数字格，出现 `+0. 00` 的空隙。
        // **教训：项目里已有现成方案时别再手搓。**
        // </para>
        if (_boostCells.Length > 0)
        {
            string boostText = FormatBoost(boost);
            float valueWidth = 0f;
            foreach (float cell in _boostCells)
            {
                valueWidth += cell;
            }

            // ⚠️ **「数值 + bar」要作为一个整体居中于小表圆心 `bx`**，不能只让数值居中。
            // 2026-12-02 用户指出「`+0.00 bar` 是一个整体，要和增压表居中对齐」——
            // 之前数值居中 + bar 贴右边，整体重心明显偏右。
            // 这里先量出 `bar` 的实测宽，再按 (数值宽 + 间隙 + 单位宽) 算整体中心。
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

            // 单位用小写 `bar`，紧接数值右缘（同一个整体内）。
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
    }


    /// <summary>
    /// 增压读数格式：**直接用项目级标准 <see cref="HudDraw.Signed"/>**，
    /// 恒两位小数、正数带 <c>+</c>、字符数恒为 5（`+0.90` / `-0.35` / `+3.00`）。
    /// <para>
    /// ⚠️ **不要照抄 HTML 原型的 <c>toFixed(1)</c>**：原型是 <c>+0.9</c> 一位小数，
    /// 而本项目 2026-11-26 统一定过口径（见 AGENTS.md「增压数值显示标准」），
    /// 唯一来源是 <see cref="HudDraw.BoostDecimals"/>。
    /// 2026-12-02 用户指出「HTML 原型的一位数是原型的失误，改回来」——
    /// 我第一版照抄原型写成了 <c>"F1"</c>，违背了项目标准。
    /// </para>
    /// </summary>
    private static string FormatBoost(float boost)
        => HudDraw.Signed(boost, HudDraw.BoostDecimals);

    /// <summary>档位文本：0 → N、-1 → R、11 → 沿用上一档（换挡中）。</summary>
    private string _stableGearText = "N";
    private int _lastGear = int.MinValue;

    private string FormatGear(int gearNumber)
    {
        // 档位 11 表示「换挡中」，绘制侧一律沿用上一档；单帧发 11 只会读到初值。
        if (gearNumber is >= 1 and <= 10)
        {
            _stableGearText = gearNumber.ToString(CultureInfo.InvariantCulture);
            _lastGear = gearNumber;
        }
        else if (gearNumber == 0)
        {
            _stableGearText = "N";
            _lastGear = 0;
        }
        else if (gearNumber < 0)
        {
            _stableGearText = "R";
            _lastGear = gearNumber;
        }

        return _stableGearText;
    }

    // ── 绘制原语 ──

    private static float Deg(float degrees) => degrees * MathF.PI / 180f;

    private static Vector2 PointOn(float radius, float angleRad)
        => new(Cx + (MathF.Cos(angleRad) * radius), Cy + (MathF.Sin(angleRad) * radius));

    private static Vector2 PointOnFrom(float cx, float cy, float radius, float angleRad)
        => new(cx + (MathF.Cos(angleRad) * radius), cy + (MathF.Sin(angleRad) * radius));

    private void DrawArc(
        ID2D1RenderTarget target,
        float radius,
        float fromRad,
        float toRad,
        Color4 color,
        float width,
        ID2D1StrokeStyle stroke)
    {
        DrawArcFrom(target, Cx, Cy, radius, fromRad, toRad, color, width);
    }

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

        // ⚠️ 弧几何每帧现建-销。这里**不做缓存**是刻意的：
        //    实测（2026-12-01）给东京霓虹加角度量化几何缓存后 draw 中位数一点没降，
        //    而量化会引入转速死区。本仪表每帧弧段更多（28+），但同理不值得缓存；
        //    真要优化应先量，不要凭「别处这样做」就搬。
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

    private void DrawNeedle(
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
        Color4 color)
    {
        if (format is null)
        {
            return;
        }

        // 用「实测字宽」再居中，format 本身已是 Center 对齐；
        // 这里只需要一个足够宽的矩形，避免文字被裁。
        float half = 60f;
        target.DrawText(
            text,
            format,
            new Vortice.Mathematics.Rect(center.X - half, center.Y - 40f, half * 2f, 80f),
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

    private IDWriteTextFormat? CreateFormat(float size, FontWeight weight)
    {
        if (_dwrite is null)
        {
            return null;
        }

        // 7 参重载必须显式给字体集合（第 2 参）；自定义字体没加载时传 null! 走系统回退。
        // 少写一个参数编译器会按位置错配，把 weight 当集合用 —— LSP 会报一串 CS1503。
        IDWriteTextFormat format = _fonts is not null
            ? _dwrite.CreateTextFormat(_family, _fonts, weight, FontStyle.Normal, FontStretch.Normal, size, "zh-CN")
            : _dwrite.CreateTextFormat(_family, null!, weight, FontStyle.Normal, FontStretch.Normal, size, "zh-CN");

        format.TextAlignment = TextAlignment.Center;
        format.ParagraphAlignment = ParagraphAlignment.Center;
        format.WordWrapping = WordWrapping.NoWrap;
        return format;
    }

    // ── 配色（原型值）──────────────────────────────────────────────

    /// <summary>分段环暗底（原型 <c>rgba(255,255,255,.08)</c>）。</summary>
    private static readonly Color4 SegTrack = new(1f, 1f, 1f, 0.08f);

    /// <summary>琥珀主体 <c>#ffb02e</c>。</summary>
    private static readonly Color4 SegAmber = new(0xFF / 255f, 0xB0 / 255f, 0x2E / 255f, 1f);

    /// <summary>红区段 <c>#ff4d4d</c>。</summary>
    private static readonly Color4 SegRed = new(0xFF / 255f, 0x4D / 255f, 0x4D / 255f, 1f);

    /// <summary>
    /// 中央盘面底色 <c>#14161d</c>，不透明度 <see cref="FaceAlpha"/>。
    /// <para>
    /// 2026-12-02 用户从游戏实拍反馈：原设计是**完全不透明**的实底，
    /// 叠在游戏画面上一整块死黑，和越野路面的质感脱节。降到 0.65 让路面能透一点上来。
    /// </para>
    /// </summary>
    private static readonly Color4 FaceFill = new(0x14 / 255f, 0x16 / 255f, 0x1D / 255f, FaceAlpha);

    /// <summary>
    /// 中央盘与增压小表共用的底色不透明度。0 = 全透，1 = 不透明。
    /// <para>
    /// 2026-12-02：原型是**完全不透明**实底 → 先降到 0.65（用户第一次反馈太死黑）
    /// → 再降到 <b>0.40</b>（第二次反馈「进一步降低到 40%」）。两处共用这一个常量。
    /// </para>
    /// </summary>
    private const float FaceAlpha = 0.40f;

    /// <summary>中央盘描边 <c>rgba(255,255,255,.15)</c>。</summary>
    private static readonly Color4 FaceStroke = new(1f, 1f, 1f, 0.15f);

    /// <summary>螺柱 <c>#2a2e3a</c>。</summary>
    private static readonly Color4 BoltColor = new(0x2A / 255f, 0x2E / 255f, 0x3A / 255f, 1f);

    private static readonly Color4 TickMajor = new(1f, 1f, 1f, 0.8f);
    private static readonly Color4 TickMinor = new(1f, 1f, 1f, 0.5f);
    private static readonly Color4 TickRed = new(0xFF / 255f, 0x3B / 255f, 0x5C / 255f, 1f);
    private static readonly Color4 TickNumber = new(1f, 1f, 1f, 0.65f);
    private static readonly Color4 LabelDim = new(1f, 1f, 1f, 0.5f);
    private static readonly Color4 SpeedWhite = new(1f, 1f, 1f, 1f);
    private static readonly Color4 GearAmber = new(0xFF / 255f, 0xB0 / 255f, 0x2E / 255f, 1f);

    /// <summary>增压小表盘面 <c>#101218</c>，与中央盘同用 <see cref="FaceAlpha"/>（2026-12-02 用户要求一起调）。</summary>
    private static readonly Color4 BoostFaceFill = new(0x10 / 255f, 0x12 / 255f, 0x18 / 255f, FaceAlpha);

    /// <summary>增压小表描边 <c>rgba(255,176,46,.4)</c>。</summary>
    private static readonly Color4 BoostFaceStroke = new(0xFF / 255f, 0xB0 / 255f, 0x2E / 255f, 0.4f);

    private static readonly Color4 BoostTickColor = new(0xFF / 255f, 0xE0 / 255f, 0xB0 / 255f, 0.7f);
    private static readonly Color4 BoostZeroColor = new(0xFF / 255f, 0xE0 / 255f, 0xB0 / 255f, 1f);
    private static readonly Color4 BoostTrack = new(1f, 1f, 1f, 0.12f);

    /// <summary>真空段（负压）灰调 <c>#8a93a8</c>。</summary>
    private static readonly Color4 BoostVacuum = new(0x8A / 255f, 0x93 / 255f, 0xA8 / 255f, 1f);

    /// <summary>正压段琥珀。</summary>
    private static readonly Color4 BoostPositive = new(0xFF / 255f, 0xB0 / 255f, 0x2E / 255f, 1f);

    private static readonly Color4 BoostTickNumber = new(1f, 1f, 1f, 0.5f);
    private static readonly Color4 BoostValueColor = new(0xFF / 255f, 0xE0 / 255f, 0xB0 / 255f, 1f);

    /// <summary>增压读数的单位 `bar`，比数值暗一档（原型里两者同色，这里拉开层次）。</summary>
    private static readonly Color4 BoostUnitColor = new(0xFF / 255f, 0xE0 / 255f, 0xB0 / 255f, 0.65f);
    private static readonly Color4 NeedleColor = new(0xFF / 255f, 0xE0 / 255f, 0xB0 / 255f, 1f);

    public void Dispose()
    {
        foreach (ID2D1SolidColorBrush brush in _brushes.Values)
        {
            brush.Dispose();
        }

        _brushes.Clear();

        _roundStroke?.Dispose();
        _flatStroke?.Dispose();

        _gearFormat?.Dispose();
        _speedFormat?.Dispose();
        _gearLabelFormat?.Dispose();
        _kmhFormat?.Dispose();
        _rpmLabelFormat?.Dispose();
        _tickNumberFormat?.Dispose();
        _boostValueFormat?.Dispose();
        _boostTickFormat?.Dispose();
    }
}
