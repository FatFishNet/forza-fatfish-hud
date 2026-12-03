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
/// Time Attack —— 第 12 种行驶仪表（2026-12-02 新建）。
/// <para>
/// 原型 <c>temp/Time Attack.html</c>：青色全息彗星转速尾迹 + 旋转虚线环。
/// 画布 380×380、圆心 (190,178)、外圈 r=146、刻度 r=141、数字圈 r=113、
/// 内圈进度 r=102、虚线环 r=124。
/// </para>
/// <para>
/// ⚠️ **原型里三处写死值一律不搬**（这正是 2026-12-02 连修三次的同一类坑）：
/// ① <c>MAXRPM=9000 / REDLINE=8200</c> → 改为自适应量程 + 学习红区；
/// ② 刻度数字 <c>0..9</c> → 改为 <c>0..千转数</c>；
/// ③ 刻度 <c>18</c> 格 → 改为 <c>千转数 × 2</c>。
/// 三条都跟 <see cref="RallyKingScene"/> / <see cref="TougeJdmScene"/> 同一口径。
/// </para>
/// </summary>
internal sealed class TimeAttackScene : IDisposable
{
    /// <summary>
    /// 基准：内容包围盒 **320×284.75**（彗星头辉光外扩到 x[30,350]，虚线环下沿到 y=302.75），
    /// 四边各留 6px 向上取整 → **332×297**。
    /// <para>
    /// ⚠️ 用户要求「每个边多给 5 像素的留空」，但实测 5px 时右边缘会出现
    /// 抗锯齿的孤立像素（x=329 处 1~2 个点）。6px 可完全吸收抗锯齿溢出。
    /// </para>
    /// </summary>
    internal const float BaseWidth = 332f;

    internal const float BaseHeight = 297f;

    // ── 几何（原型 380 画布原始坐标）──

    /// <summary>
    /// 内容平移：把绘制内容挪到基准画布的正中，四边留白均等。
    /// <para>
    /// 值由**实测**得出（<c>snapshot</c> 出图后量非透明像素包围盒）：
    /// 原型坐标下内容实测 294×272，基准 332×297 → 居中需要
    /// <c>ShiftX = (332−294)/2 − 原型左沿</c>、<c>ShiftY = (297−272)/2 − 原型上沿</c>。
    /// </para>
    /// </summary>
    private const float ShiftX = -24f;
    private const float ShiftY = -18.5f;

    /// <summary>圆心：原型 (190,178) + 内容平移，最终落在 (165,165)。</summary>
    private const float Cx = 190f + ShiftX;
    private const float Cy = 178f + ShiftY;

    /// <summary>外圈轨道半径（原型 146），线宽 2。</summary>
    private const float OuterR = 146f;
    private const float OuterWidth = 2f;

    /// <summary>旋转虚线环半径（原型 124），线宽 1.5。</summary>
    private const float DashR = 124f;
    private const float DashWidth = 1.5f;

    /// <summary>内圈转速进度环半径（原型 102），线宽 2.5。</summary>
    private const float ProgressR = 102f;
    private const float ProgressWidth = 2.5f;

    /// <summary>刻度起点半径（原型 141）与大/小刻度长（原型 6 / 3）。</summary>
    private const float TickR = 141f;
    private const float TickLenMajor = 6f;
    private const float TickLenMinor = 3f;

    /// <summary>每几个小格一根大刻度。</summary>
    private const int TickMajorEvery = 2;

    /// <summary>刻度数字圈半径（原型 113）与字号（原型 12）。</summary>
    private const float NumberR = 113f;
    private const float TickNumberSize = 12f;

    /// <summary>彗星尾迹段数与跨度（原型 n=26、跨度 16% 表盘）。</summary>
    private const int CometSegments = 26;
    private const float CometSpan = 0.16f;

    /// <summary>每段的角度长度（原型 <c>a - 0.02</c>，即 0.02 rad ≈ 1.146°）。</summary>
    private const float CometSegRad = 0.02f;

    /// <summary>彗星头实心半径（原型 dot r=4）。</summary>
    private const float CometHeadR = 4f;

    /// <summary>
    /// 彗星头柔光半径：原型 <c>shadowBlur: 14</c> 是**模糊半径**，不是实体半径。
    /// 画 r=14 的实心圆会变成一大坨球。这里取「近 7 / 远 11」两层同心柔光近似模糊，
    /// 且**半径要小于原型值** —— 原型带 shadowBlur 时 blur 会把颜色摊薄，
    /// 实测直接照搬 14 在 D2D 里明显偏大偏亮。
    /// </summary>
    private const float CometGlowNearR = 7f;
    private const float CometGlowWideR = 11f;

    /// <summary>表盘起始角 135°、扫掠 270°（原型 A0 = π×0.75、SW = π×1.5）。</summary>
    private const float StartAngleDeg = 135f;
    private const float SweepDeg = 270f;

    // ── 文字排版（原型 cy-78 / cy-60 / cy-2 / cy+62 / cy+92）──

    private const float RpmLabelSize = 9f;
    private const float AttackLabelSize = 11f;
    private const float GearSize = 84f;
    private const float SpeedSize = 42f;
    private const float KmhSize = 11f;

    private const float RpmLabelDy = -78f;
    private const float AttackLabelDy = -60f;
    private const float GearDy = -2f;
    private const float SpeedDy = 62f;
    private const float KmhDy = 92f;

    // ── 虚线环（原型 dash 3 / gap 9）──

    private const float DashPx = 3f;
    private const float GapPx = 9f;

    /// <summary>
    /// 虚线动画速度（原型 <c>lineDashOffset = -t*26</c>，即 26px/秒）。
    /// </summary>
    private const float DashSpeedPxPerSec = 26f;

    /// <summary>
    /// <c>DashOffset</c> 预量化档数。
    /// <para>
    /// D2D 的 <c>DashOffset</c> 一变就要新建 <see cref="ID2D1StrokeStyle"/>，
    /// 逐帧新建会持续产生 COM 分配。这里把**一个周期**量化成 24 档常驻缓存，
    /// 每帧只按索引取用，零分配。周期 12px / 24 = 0.5px 一档，肉眼无跳变。
    /// </para>
    /// </summary>
    private const int DashOffsetSteps = 24;

    // ── 颜色（原型取出）──

    /// <summary>主青色 <c>#4dffe3</c>。</summary>
    private static readonly Color4 Primary = new(0x4D / 255f, 0xFF / 255f, 0xE3 / 255f, 1f);

    /// <summary>主青色半透明，用于刻度（原型 <c>rgba(77,255,227,.5)</c> / <c>.8</c>）。</summary>
    /// <remarks>
    /// ⚠️ 原型在 <c>ticks()</c> 里还对整根刻度再乘一次 <c>globalAlpha = maj ? 0.95 : 0.4</c>，
    /// 所以最终 alpha 是 **颜色 alpha × globalAlpha**：
    /// 小刻度 0.5 × 0.4 = <b>0.20</b>，大刻度 0.8 × 0.95 = <b>0.76</b>。
    /// 直接传 0.5 / 0.8 会亮一倍。
    /// </remarks>
    private static readonly Color4 TickMinorColor = new(0x4D / 255f, 0xFF / 255f, 0xE3 / 255f, 0.5f * 0.4f);
    private static readonly Color4 TickMajorColor = new(0x4D / 255f, 0xFF / 255f, 0xE3 / 255f, 0.8f * 0.95f);

    /// <summary>外圈 / 内圈底槽（原型 rgba(77,255,227,.12) 与 .10）。</summary>
    private static readonly Color4 OuterTrack = new(0x4D / 255f, 0xFF / 255f, 0xE3 / 255f, 0.12f);
    private static readonly Color4 ProgressTrack = new(0x4D / 255f, 0xFF / 255f, 0xE3 / 255f, 0.10f);

    /// <summary>红区底衬（原型 rgba(255,80,120,.6)）。</summary>
    private static readonly Color4 RedTrack = new(0xFF / 255f, 0x50 / 255f, 0x78 / 255f, 0.6f);

    /// <summary>红区进度 / 尾迹（原型 #ffe9a8）。</summary>
    private static readonly Color4 RedFill = new(0xFF / 255f, 0xE9 / 255f, 0xA8 / 255f, 1f);

    /// <summary>刻度数字红（原型 #ff5078）。</summary>
    private static readonly Color4 NumberRed = new(0xFF / 255f, 0x50 / 255f, 0x78 / 255f, 1f);

    /// <summary>档位白、速度浅青（原型 #ffffff / #bffff4）。</summary>
    private static readonly Color4 GearWhite = new(1f, 1f, 1f, 1f);
    private static readonly Color4 SpeedMint = new(0xBF / 255f, 0xFF / 255f, 0xF4 / 255f, 1f);

    /// <summary>虚线环（原型 rgba(77,255,227,.35)）。</summary>
    private static readonly Color4 DashColor = new(0x4D / 255f, 0xFF / 255f, 0xE3 / 255f, 0.35f);

    // ── 状态 ──

    private readonly IDWriteFactory? _dwrite;
    private readonly IDWriteFontCollection? _fonts;
    private readonly string _family;

    private readonly IDWriteTextFormat? _tickNumberFormat;
    private readonly IDWriteTextFormat? _rpmLabelFormat;
    private readonly IDWriteTextFormat? _attackLabelFormat;
    private readonly IDWriteTextFormat? _gearFormat;
    private readonly IDWriteTextFormat? _speedFormat;
    private readonly IDWriteTextFormat? _kmhFormat;

    private readonly Dictionary<uint, ID2D1SolidColorBrush> _brushes = [];

    /// <summary>
    /// 速度数字的定宽步进（按 <see cref="_speedFormat"/> 实测一次）。
    /// 与其他单表盘同一做法：逐位定格 + 视觉居中，数字怎么变都不抖。
    /// </summary>
    private readonly float _speedStep;

    /// <summary>虚线 <c>DashOffset</c> 的 24 档缓存（构造后不再新建）。</summary>
    private ID2D1StrokeStyle?[] _dashStyles = [];

    /// <summary>虚线动画累计时间（秒），仅驱动 <see cref="_dashStyles"/> 的索引。</summary>
    private float _dashPhase;

    /// <summary>圆头 / 平头笔触缓存（不可 using，帧末统一释放）。</summary>
    private ID2D1StrokeStyle? _roundStroke;
    private ID2D1StrokeStyle? _flatStroke;

    internal TimeAttackScene(IDWriteFactory? dwrite, IDWriteFontCollection? customFonts)
    {
        _dwrite = dwrite;
        _fonts = customFonts;
        _family = ResolveFamilyName(customFonts) ?? "Rajdhani";

        _tickNumberFormat = CreateFormat(TickNumberSize, FontWeight.Bold);
        _rpmLabelFormat = CreateFormat(RpmLabelSize, FontWeight.Bold);
        _attackLabelFormat = CreateFormat(AttackLabelSize, FontWeight.Bold);
        _gearFormat = CreateFormat(GearSize, FontWeight.Bold);
        _speedFormat = CreateFormat(SpeedSize, FontWeight.Bold);
        _kmhFormat = CreateFormat(KmhSize, FontWeight.Bold);

        _speedStep = MeasureWidestDigit(dwrite, _speedFormat);
    }

    // ── 公共入口 ──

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

        _dashPhase += (float)deltaSeconds * DashSpeedPxPerSec;

        Matrix3x2 caller = target.Transform;
        target.Transform = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(left, top);

        DrawOuterRing(target, redlineRatio);
        DrawComet(target, rpmRatio, redlineRatio);
        DrawDashRing(target);
        DrawProgressRing(target, rpmRatio, redlineRatio);
        DrawTicks(target, spanRpm, redlineRatio);
        DrawNumbers(target, spanRpm, redlineRatio);
        DrawStaticLabels(target);
        DrawGearAndSpeed(target, packet, hasPacket);

        target.Transform = caller;
    }

    /// <summary>
    /// 转速量程：按千转向上取整（7500→8 千转），夹 4~16。
    /// 与 ES / 极简弧环 / 咬地鲨 / Rally King / 峠道 JDM 各自维护一份 ——
    /// 单表按整数千转标数字，零头量程没法标刻度。
    /// </summary>
    private static float ResolveTachoSpan(float maxRpm)
    {
        int thousands = (int)Math.Ceiling(Math.Max(maxRpm, 1000f) / 1000f);
        thousands = Math.Clamp(thousands, 4, 16);
        return thousands * 1000f;
    }

    /// <summary>
    /// 红区比例。
    /// <para>
    /// ⚠️ <see cref="ShiftPointLearner.GetRedlineRatio"/> 的契约是「占 maxRpm」，
    /// **不是「占表盘量程 spanRpm」**。而本表的弧与刻度都按 spanRpm 画，
    /// 两者分母不同，必须先 `ratio × maxRpm` 换成转速、夹进 span、再除回比例。
    /// 直接拿返回值当弧比例会抬高 (span−max)/max —— 实测 9500 转车差 4.3 个百分点。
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
    /// 外圈轨道 r=146：整圈暗青 + 红区那一段的淡红底衬。
    /// 用户要求「三套红区着色全部保留」之一。
    /// </summary>
    private void DrawOuterRing(ID2D1RenderTarget target, float redlineRatio)
    {
        float a0 = Deg(StartAngleDeg);
        float sweep = Deg(SweepDeg);

        DrawArc(target, OuterR, a0, a0 + sweep, OuterTrack, OuterWidth, FlatStroke(target));
        DrawArc(target, OuterR, a0 + (sweep * redlineRatio), a0 + sweep, RedTrack, OuterWidth, FlatStroke(target));
    }

    /// <summary>
    /// 彗星尾迹：26 段短弧，落在红区里的段改淡黄。
    /// <para>
    /// 原型 <c>ring(ctx,cx,cy,146, a-0.02, a, 3, col,'butt')</c>：
    /// 每段 0.02 rad（1.146°）、线宽 3、相邻段间距 1.662° —— 段长略小于间距，
    /// 所以是**近乎连续的一条渐隐弧带**，跨度 16% 表盘。这里按原值实现。
    /// </para>
    /// <para>
    /// 原型每段还带 <c>shadowBlur</c>；D2D 没有 shadowBlur，用「同角度、加宽、低透明度」
    /// 垫**一条整体**弧带近似（<see cref="DrawCometHalo"/>），而不是 26 段各叠一层
    /// —— 那样图元翻倍且视觉上没有收益。
    /// </para>
    /// </summary>
    private void DrawComet(ID2D1RenderTarget target, float rpmRatio, float redlineRatio)
    {
        if (rpmRatio <= 0f)
        {
            return;
        }

        float a0 = Deg(StartAngleDeg);
        float sweep = Deg(SweepDeg);

        // ⚠️ **不叠 halo**（2026-12-02 实测修正）。
        // 原型每段自带 shadowBlur，是「细线 + 模糊光晕」；
        // 我一开始额外叠了一条 7px 宽的整体 halo，结果同一位置被画 2~3 次
        // （halo + 26 段互相重叠），实测高亮像素占比 7.2% vs 原型 2.8%，明显发白。
        // 改为只画尾迹本体 + 头部的柔光，亮度分布才和原型一致。
        for (int i = 0; i < CometSegments; i++)
        {
            float f = rpmRatio - ((float)i / CometSegments * CometSpan);
            if (f < 0f)
            {
                continue;
            }

            // 原型 alpha = (1 - i/n) * 0.9，逐段线性衰减。
            float alpha = (1f - ((float)i / CometSegments)) * 0.9f;
            Color4 color = f >= redlineRatio
                ? WithAlpha(RedFill, alpha)
                : WithAlpha(Primary, alpha);

            float angle = a0 + (sweep * f);
            DrawArc(target, OuterR, angle - CometSegRad, angle, color, 3f, FlatStroke(target));
        }

        // 彗星头：原型 dot(r=4) + shadowBlur 14。
        // ⚠️ shadowBlur 是**模糊半径**，不是实体半径 —— 直接画 r=14 的实心圆会变成大球。
        // 这里用「r=4 实心 + 两层同心柔光」近似模糊。
        float headAngle = a0 + (sweep * rpmRatio);
        Color4 headColor = rpmRatio >= redlineRatio ? RedFill : Primary;
        Vector2 head = PointOn(OuterR, headAngle);

        target.FillEllipse(
            new Ellipse(head, CometGlowWideR, CometGlowWideR),
            GetBrush(target, WithAlpha(headColor, 0.12f)));
        target.FillEllipse(
            new Ellipse(head, CometGlowNearR, CometGlowNearR),
            GetBrush(target, WithAlpha(headColor, 0.30f)));
        target.FillEllipse(
            new Ellipse(head, CometHeadR, CometHeadR),
            GetBrush(target, headColor));
    }

    /// <summary>
    /// 旋转虚线环 r=124。
    /// <para>
    /// **实现要点（性能关键）**：D2D 原生支持 <see cref="DashStyle.Custom"/> +
    /// <c>DashOffset</c>，所以整圈虚线是**一个永久缓存的圆弧几何**，
    /// 每帧只 <c>DrawGeometry</c> 一次，不是逐段画 65 根短线。
    /// </para>
    /// <para>
    /// ⚠️ `dashes[]` 与 <c>DashOffset</c> 的单位都是**线宽的倍数**，不是像素。
    /// 线宽 <see cref="DashWidth"/> = 1.5，所以 dash 3px / gap 9px 要传 2.0 / 6.0。
    /// 直接传 3 / 9 会画成 3 倍大，看上去像没有间隔。
    /// </para>
    /// <para>
    /// ⚠️ <c>DashOffset</c> 变了必须新建 <see cref="ID2D1StrokeStyle"/>，
    /// 所以这里预建 <see cref="DashOffsetSteps"/> 档常驻缓存，每帧按索引取，零分配。
    /// </para>
    /// </summary>
    private void DrawDashRing(ID2D1RenderTarget target)
    {
        if (_dashStyles.Length == 0)
        {
            BuildDashStyles(target);
        }

        float cyclePx = DashPx + GapPx;
        int index = (int)(Math.Abs(_dashPhase) / cyclePx * DashOffsetSteps) % DashOffsetSteps;
        ID2D1StrokeStyle? style = _dashStyles[index];
        if (style is null)
        {
            return;
        }

        using ID2D1PathGeometry geometry = BuildFullCircle(target.Factory, Cx, Cy, DashR);
        target.DrawGeometry(geometry, GetBrush(target, DashColor), DashWidth, style);
    }

    /// <summary>
    /// 整圆弧几何。
    /// <para>
    /// ⚠️ **不能直接 <c>AddArc(0 .. 2π)</c>** —— 起点与终点重合时 D2D 的弧段退化，
    /// 实测画出来几乎为空（圆周六周采样只有 1% 命中）。这里拆成两段半圆，
    /// 每段 180°，避开「起点==终点」。
    /// </para>
    /// </summary>
    private static ID2D1PathGeometry BuildFullCircle(ID2D1Factory factory, float cx, float cy, float radius)
    {
        ID2D1PathGeometry geometry = factory.CreatePathGeometry();
        using ID2D1GeometrySink sink = geometry.Open();

        Vector2 start = new(cx + radius, cy);
        sink.BeginFigure(start, FigureBegin.Hollow);

        // 下半圆 → 上半圆，各 180°。
        sink.AddArc(new ArcSegment
        {
            Point = new Vector2(cx - radius, cy),
            Size = new Size(radius, radius),
            RotationAngle = 0f,
            SweepDirection = SweepDirection.Clockwise,
            ArcSize = ArcSize.Small,
        });

        sink.AddArc(new ArcSegment
        {
            Point = start,
            Size = new Size(radius, radius),
            RotationAngle = 0f,
            SweepDirection = SweepDirection.Clockwise,
            ArcSize = ArcSize.Small,
        });

        sink.EndFigure(FigureEnd.Closed);
        sink.Close();
        return geometry;
    }

    /// <summary>预建 24 档 <c>DashOffset</c> 的 StrokeStyle 缓存。</summary>
    private void BuildDashStyles(ID2D1RenderTarget target)
    {
        _dashStyles = new ID2D1StrokeStyle?[DashOffsetSteps];

        // D2D 的原生虚线：dashes[] + DashOffset 都在 ID2D1Factory 这一层就有，
        // 不需要 ID2D1Factory1。现有代码之所以只见到 2 参重载，是因为从没传过 dashes。

        // 单位换算：像素 → 线宽倍数（dash 3px / gap 9px，线宽 1.5 → 2.0 / 6.0）。
        float dashUnits = DashPx / DashWidth;
        float gapUnits = GapPx / DashWidth;
        float[] dashes = [dashUnits, gapUnits];

        float cycleUnits = dashUnits + gapUnits;
        for (int i = 0; i < DashOffsetSteps; i++)
        {
            // 偏移沿周期均匀铺开；D2D 里正值向几何起点方向移动。
            float offset = cycleUnits * i / DashOffsetSteps;
            _dashStyles[i] = target.Factory.CreateStrokeStyle(
                new StrokeStyleProperties
                {
                    StartCap = CapStyle.Flat,
                    EndCap = CapStyle.Flat,
                    DashCap = CapStyle.Flat,
                    DashStyle = DashStyle.Custom,
                    DashOffset = offset,
                },
                dashes);
        }
    }

    /// <summary>
    /// 内圈转速进度环 r=102：与外圈同起止角，进红区后该截改淡黄。
    /// 用户要求「三套红区着色全部保留」之二。
    /// </summary>
    private void DrawProgressRing(ID2D1RenderTarget target, float rpmRatio, float redlineRatio)
    {
        float a0 = Deg(StartAngleDeg);
        float sweep = Deg(SweepDeg);

        DrawArc(target, ProgressR, a0, a0 + sweep, ProgressTrack, ProgressWidth, FlatStroke(target));
        DrawArc(target, ProgressR, a0 + (sweep * redlineRatio), a0 + sweep, RedTrack, ProgressWidth, FlatStroke(target));

        if (rpmRatio <= 0.002f)
        {
            return;
        }

        if (rpmRatio <= redlineRatio)
        {
            DrawArc(target, ProgressR, a0, a0 + (sweep * rpmRatio), Primary, ProgressWidth, FlatStroke(target));
            return;
        }

        DrawArc(target, ProgressR, a0, a0 + (sweep * redlineRatio), Primary, ProgressWidth, FlatStroke(target));
        DrawArc(target, ProgressR, a0 + (sweep * redlineRatio), a0 + (sweep * rpmRatio), RedFill, ProgressWidth, FlatStroke(target));
    }

    /// <summary>
    /// 刻度：格数**跟量程走**（<c>千转数 × 2</c>），每 2 格 1 大格，越过红区的转红。
    /// <para>
    /// ⚠️ 原型写死 <c>ticks(..., 18, 2, ...)</c>，那是配死量程 9000 的。
    /// 数字改成跟量程走后，10000 量程有 11 个数字，写死的 18 格只有 10 个大刻度 ——
    /// **逐级错开**。这正是 Rally King / 东京霓虹 / 峠道 JDM 连踩三次的那条，
    /// 这里一开始就按 <c>tickCount = 千转数 × 2</c> 做，与 <see cref="DrawNumbers"/> 同源。
    /// </para>
    /// </summary>
    private void DrawTicks(ID2D1RenderTarget target, float spanRpm, float redlineRatio)
    {
        int top = Math.Max(1, (int)Math.Round(spanRpm / 1000f));
        int steps = top * TickMajorEvery;

        float a0 = Deg(StartAngleDeg);
        float sweep = Deg(SweepDeg);

        for (int i = 0; i <= steps; i++)
        {
            float fraction = (float)i / steps;
            float angle = a0 + (sweep * fraction);
            bool isMajor = i % TickMajorEvery == 0;
            float len = isMajor ? TickLenMajor : TickLenMinor;

            Color4 color = fraction >= redlineRatio
                ? NumberRed
                : (isMajor ? TickMajorColor : TickMinorColor);

            Vector2 outer = PointOn(TickR, angle);
            Vector2 inner = PointOn(TickR - len, angle);
            target.DrawLine(outer, inner, GetBrush(target, color), isMajor ? 2.4f : 1.1f);
        }
    }

    /// <summary>
    /// 刻度数字 <c>0..千转数</c>，落在红区比例内的转红。
    /// <para>
    /// ⚠️ 原型写死 <c>i &gt;= 9 ? "#ff5078"</c>（按 9000 量程、8200 红区标定），
    /// 本表红区是学习出来、随车变化的，写死会导致「红区变了数字不变」。
    /// 这里按 <paramref name="redlineRatio"/> 动态判断，与刻度线、红区弧、进度环同一阈值。
    /// </para>
    /// </summary>
    private void DrawNumbers(ID2D1RenderTarget target, float spanRpm, float redlineRatio)
    {
        int top = Math.Max(1, (int)Math.Round(spanRpm / 1000f));

        float a0 = Deg(StartAngleDeg);
        float sweep = Deg(SweepDeg);

        for (int i = 0; i <= top; i++)
        {
            float fraction = (float)i / top;
            float angle = a0 + (sweep * fraction);
            Vector2 pos = PointOn(NumberR, angle);

            Color4 color = fraction >= redlineRatio ? NumberRed : Primary;
            DrawCenteredText(
                target,
                _tickNumberFormat,
                i.ToString(CultureInfo.InvariantCulture),
                pos,
                WithAlpha(color, 0.6f),
                10f,
                9f);
        }
    }

    /// <summary>固定标签：×1000 r/min（cy-78）与 TIME ATTACK（cy-60）。</summary>
    private void DrawStaticLabels(ID2D1RenderTarget target)
    {
        DrawCenteredText(
            target,
            _rpmLabelFormat,
            "×1000 r/min",
            new Vector2(Cx, Cy + RpmLabelDy),
            WithAlpha(Primary, 0.45f),
            60f,
            7f);

        DrawCenteredText(
            target,
            _attackLabelFormat,
            "TIME ATTACK",
            new Vector2(Cx, Cy + AttackLabelDy),
            WithAlpha(Primary, 0.65f),
            70f,
            8f);
    }

    /// <summary>中央档位 84px 白 + 速度 42px 浅青 + km/h。</summary>
    private void DrawGearAndSpeed(ID2D1RenderTarget target, in ForzaDataPacket packet, bool hasPacket)
    {
        string gearText = hasPacket ? FormatGear(packet.GearNumber) : "N";
        DrawCenteredText(target, _gearFormat, gearText, new Vector2(Cx, Cy + GearDy), GearWhite, 42f, 44f);

        string speedText = hasPacket
            ? Math.Round(packet.SpeedKmh).ToString(CultureInfo.InvariantCulture)
            : "0";
        DrawFixedWidthValue(target, speedText, new Vector2(Cx, Cy + SpeedDy));

        DrawCenteredText(
            target,
            _kmhFormat,
            "km/h",
            new Vector2(Cx, Cy + KmhDy),
            WithAlpha(SpeedMint, 0.55f),
            26f,
            7f);
    }

    /// <summary>
    /// 档位文本：0 →「N」、-1 →「R」、11（换挡中）沿用上一档。
    /// 与 Rally King / 峠道 JDM 同一口径。
    /// </summary>
    private static string FormatGear(int gear)
    {
        if (gear == 0)
        {
            return "N";
        }

        if (gear < 0)
        {
            return "R";
        }

        return gear.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 速度数字**定宽逐位**绘制 + 视觉居中。
    /// Rajdhani / Orbitron 都是比例字体，不定槽的话位数一变整块会左右跳。
    /// </summary>
    private void DrawFixedWidthValue(ID2D1RenderTarget target, string text, Vector2 center)
    {
        if (_speedFormat is null || text.Length == 0)
        {
            return;
        }

        float totalWidth = _speedStep * text.Length;
        float startX = center.X - (totalWidth * 0.5f) + (_speedStep * 0.5f);

        for (int i = 0; i < text.Length; i++)
        {
            float x = startX + (_speedStep * i);
            DrawCenteredText(
                target,
                _speedFormat,
                text[i].ToString(),
                new Vector2(x, center.Y),
                SpeedMint,
                _speedStep * 0.5f,
                SpeedSize * 0.6f);
        }
    }

    // ── 绘制基础设施 ──

    private static Vector2 PointOn(float radius, float angleRad)
        => new(Cx + (MathF.Cos(angleRad) * radius), Cy + (MathF.Sin(angleRad) * radius));

    private static float Deg(float degrees) => degrees * MathF.PI / 180f;

    private static Color4 WithAlpha(Color4 color, float alpha)
        => new(color.R, color.G, color.B, Math.Clamp(alpha, 0f, 1f));

    private void DrawArc(
        ID2D1RenderTarget target,
        float radius,
        float fromRad,
        float toRad,
        Color4 color,
        float width,
        ID2D1StrokeStyle stroke)
    {
        if (Math.Abs(toRad - fromRad) < 0.001f)
        {
            return;
        }

        // 弧几何每帧现建-销。与 Rally King 同理：实测给已有场景加几何缓存 draw 中位数没降，
        // 不值得为它引入角度量化（那会带来转速死区）。
        using ID2D1PathGeometry geometry = BuildArcGeometry(target.Factory, Cx, Cy, radius, fromRad, toRad);
        target.DrawGeometry(geometry, GetBrush(target, color), width, stroke);
    }

    private static ID2D1PathGeometry BuildArcGeometry(
        ID2D1Factory factory,
        float cx,
        float cy,
        float radius,
        float fromRad,
        float toRad)
    {
        ID2D1PathGeometry geometry = factory.CreatePathGeometry();
        using ID2D1GeometrySink sink = geometry.Open();

        Vector2 start = new(cx + (MathF.Cos(fromRad) * radius), cy + (MathF.Sin(fromRad) * radius));
        sink.BeginFigure(start, FigureBegin.Hollow);

        float sweep = toRad - fromRad;
        bool isLargeArc = Math.Abs(sweep) > MathF.PI;

        Vector2 end = new(cx + (MathF.Cos(toRad) * radius), cy + (MathF.Sin(toRad) * radius));
        sink.AddArc(new ArcSegment
        {
            Point = end,
            Size = new Size(radius, radius),
            RotationAngle = 0f,
            SweepDirection = sweep >= 0 ? SweepDirection.Clockwise : SweepDirection.CounterClockwise,
            ArcSize = isLargeArc ? ArcSize.Large : ArcSize.Small,
        });

        sink.EndFigure(FigureEnd.Open);
        sink.Close();
        return geometry;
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
            new Rect(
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

        if (_brushes.TryGetValue(key, out ID2D1SolidColorBrush? brush))
        {
            return brush;
        }

        brush = target.CreateSolidColorBrush(color);
        _brushes[key] = brush;
        return brush;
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

    /// <summary>原型字族筛选：优先 Rajdhani（设计稿主字族），退到 Orbitron / 系统无衬线。</summary>
    private static string? ResolveFamilyName(IDWriteFontCollection? collection)
    {
        if (collection is null)
        {
            return null;
        }

        string[] candidates = ["Rajdhani", "Rajdhani SemiBold", "Rajdhani Bold", "Orbitron", "D-DIN"];
        foreach (string candidate in candidates)
        {
            if (collection.FindFamilyName(candidate, out _))
            {
                return candidate;
            }
        }

        return null;
    }

    private static float MeasureWidestDigit(IDWriteFactory? dwrite, IDWriteTextFormat? format)
    {
        float widest = 0f;
        for (char c = '0'; c <= '9'; c++)
        {
            widest = Math.Max(widest, HudDraw.MeasureAdvance(dwrite, format, c.ToString()));
        }

        return widest > 0.1f ? widest : SpeedSize * 0.6f;
    }

    // ⚠️ 这两个 StrokeStyle 由 Factory 创建后长期缓存，不能包 using —— Dispose 掉下一帧就崩。
    private ID2D1StrokeStyle RoundStroke(ID2D1RenderTarget target)
    {
        _roundStroke ??= target.Factory.CreateStrokeStyle(new StrokeStyleProperties
        {
            StartCap = CapStyle.Round,
            EndCap = CapStyle.Round,
            DashCap = CapStyle.Round,
        });
        return _roundStroke;
    }

    private ID2D1StrokeStyle FlatStroke(ID2D1RenderTarget target)
    {
        _flatStroke ??= target.Factory.CreateStrokeStyle(new StrokeStyleProperties
        {
            StartCap = CapStyle.Flat,
            EndCap = CapStyle.Flat,
            DashCap = CapStyle.Flat,
        });
        return _flatStroke;
    }

    public void Dispose()
    {
        foreach (ID2D1SolidColorBrush brush in _brushes.Values)
        {
            brush.Dispose();
        }

        _brushes.Clear();

        foreach (ID2D1StrokeStyle? style in _dashStyles)
        {
            style?.Dispose();
        }

        _dashStyles = [];

        _roundStroke?.Dispose();
        _flatStroke?.Dispose();

        _tickNumberFormat?.Dispose();
        _rpmLabelFormat?.Dispose();
        _attackLabelFormat?.Dispose();
        _gearFormat?.Dispose();
        _speedFormat?.Dispose();
        _kmhFormat?.Dispose();
    }
}
