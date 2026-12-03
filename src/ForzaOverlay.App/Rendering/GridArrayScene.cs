using System.Globalization;
using System.Numerics;
using ForzaOverlay.Core.Configuration;
using ForzaOverlay.Core.Learning;
using ForzaOverlay.Core.Telemetry;
using ForzaOverlay.Core.Visuals;
using Vortice;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;

namespace ForzaOverlay.App.Rendering;

/// <summary>
/// 格阵 GRID-6 —— 第 13 种行驶仪表（2026-12-03 新建），也是**第一款矩形横带式**仪表。
/// <para>
/// 原型 <c>temp/格阵.html</c>：760×315 画布，橙色主题，横向铺开全部读数 ——
/// 顶栏通栏转速条 / 左中速度大读数 + 档位方框 / 左下扭矩·千瓦·增压三宫格 /
/// 右侧 2×2 四宫格收四轮温度与悬挂行程。
/// </para>
/// <para>
/// ⚠️ **基准不是原型画布**：实测内容包围盒 <c>x[8.5,750.7] y[8.6,306.4]</c> = 742×298，
/// 按用户要求「等比缩到默认高度 240」→ 系数 <see cref="K"/> = 240/297.9。
/// 若照搬 760×315 会和 Time Attack 一样出现右侧被裁（那次整圆算成 338×338 的同类错误）。
/// </para>
/// <para>
/// ⚠️ **原型三处写死值一律不搬**（2026-12-02 一天之内踩了四次的同一类坑）：
/// ① <c>MAXRPM=9000</c> → 自适应量程；② 转速条 <c>N=50</c> 固定段数 → <c>千转数 × 5</c>；
/// ③ 红区 <c>i &gt;= 45</c> / 数字 <c>i &gt;= 9</c> → 跟 <see cref="ShiftPointLearner"/> 学习红区。
/// </para>
/// <para>
/// 内部坐标**一律按原型原值书写**，靠 <see cref="K"/> + 原点平移映射到 598×240 基准 ——
/// 这样对照原型改参数时不用到处换算。
/// </para>
/// </summary>
internal sealed class GridArrayScene : IDisposable
{
    /// <summary>
    /// 基准：内容包围盒 742×298 等比缩到高 240 → 宽 597.9，向上取整 **598×240**。
    /// </summary>
    internal const float BaseWidth = 598f;

    internal const float BaseHeight = 240f;

    /// <summary>原型坐标 → 基准坐标的等比系数（= 240 / 297.9）。</summary>
    private const float K = 0.80563f;

    /// <summary>内容包围盒左上角（原型坐标，实测值），映射到基准的 (0,0)。</summary>
    private const float OriginX = 8.5f;
    private const float OriginY = 8.6f;

    // ── 原型常量（原值不换算）──

    private const float CanvasWidth = 760f;
    private const float CanvasHeight = 315f;

    /// <summary>转速条通栏宽度：原型 720 收窄 2% 到 705.6，两端各让 7.2。</summary>
    private const float BarFullWidth = 720f;
    private const float BarNarrow = 0.02f;
    private const float BarWidth = BarFullWidth * (1f - BarNarrow);

    /// <summary>转速条左边：居中摆放，原型写作 <c>20 + (720 - BW) / 2</c>。</summary>
    private const float BarLeft = 20f + ((BarFullWidth - BarWidth) / 2f);

    /// <summary>每千转几段。原型 50 段配 10 个千转数字 → 5。</summary>
    private const int SegmentsPerThousand = 5;

    private const float BarTop = 28f;
    private const float BarHeight = 16f;
    private const float BarGap = 2f;
    private const float BarNumberY = 58f;
    private const float BarNumberSize = 18f;
    private const float CursorTop = 23f;
    private const float CursorHeight = 26f;

    /// <summary>档位方框（原型 354,78,96,96）。</summary>
    private const float GearBoxX = 354f;
    private const float GearBoxY = 78f;
    private const float GearBoxSize = 96f;

    /// <summary>三宫格：原型 20 / 172 / 324，宽 146，间隙 6（实测 166 → 172）。</summary>
    private const float LowerRowY = 188f;
    private const float LowerBoxWidth = 146f;
    private const float LowerBoxHeight = 106f;
    private static readonly float[] LowerBoxX = [20f, 172f, 324f];

    /// <summary>右列分隔线与 2×2 四宫格（原型 124×104）。</summary>
    private const float ColumnDividerX = 476f;
    private const float CellWidth = 124f;
    private const float CellHeight = 104f;
    private static readonly float[] CellX = [482f, 616f];
    private static readonly float[] CellY = [76f, 190f];

    /// <summary>胎温 / 悬挂百分比的字号与「单位」偏移，全部照原型。</summary>
    private const float TempSize = 20f;
    private const float TempUnitSize = 14f;
    private const float PctSize = 16f;
    private const float PctUnitSize = 16f;

    private const float ValueSize = 34f;
    private const float ValueUnitSize = 16f;
    private const float BoostSize = 30f;
    private const float BoostUnitSize = 15f;
    private const float SpeedSize = 96f;
    private const float KmhSize = 20f;
    private const float GearSize = 42f;

    /// <summary>原型 4 位定槽（增压那一格用带符号的定槽表，见 <see cref="_boostCells"/>）。</summary>
    private const int ValueDigits = 4;

    /// <summary>三宫格里数值的左内边距（原型 <c>x + 8</c>）。</summary>
    private const float ValueBoxInsetX = 8f;

    /// <summary>
    /// 扭矩 / 功率两格的**整体水平位移**。
    /// <para>
    /// 2026-12-03 用户要求向右 5：这两格在 4 位数（`480` 其实只有 3 位，但槽位按 4 位预留）时
    /// 左侧留白偏少，视觉上贴着框线。数字与单位共用同一锚点，一起移，间距不变。
    /// </para>
    /// <para>
    /// 同日用户又要求「继续向右移动 5」，**最新位置是 10**。像素实测：每 +5 原型坐标
    /// 在 598 基准上正好 +4px（`K = 0.80563`），所以相对原版累计已右移 **8px**。
    /// </para>
    /// <para>
    /// 单位是原型坐标，随 <see cref="K"/> 一起缩放，所以这里写的是**原型的 px**，
    /// 在 1920 实机（WR 0.40）上约为该值的 1.3 倍。
    /// </para>
    /// </summary>
    private const float ValueBoxShiftX = 10f;

    /// <summary>换挡闪烁衰减速度：原型 <c>flash -= dt * 3.2</c>。</summary>
    private const float FlashDecay = 3.2f;

    /// <summary>轮胎打滑爆闪频率（Hz），与经典面板 `DrawTireCorner` 的 5Hz 一致。</summary>
    private const float TireFlashHz = 5f;

    /// <summary>轮胎「触底预警」阈值：与经典面板的轮胎与悬挂模块同一口径（&gt; 82% 转琥珀）。</summary>
    private const float SuspensionWarnRatio = 0.82f;

    // ── 颜色 ──

    /// <summary>底板：**固定 20% 不透明**（2026-12-03 用户拍板，不走设置项）。</summary>
    private static readonly Color4 PanelFill = new(0x14 / 255f, 0x16 / 255f, 0x1a / 255f, 0.20f);

    private static readonly Color4 LineColor = new(0x26 / 255f, 0x2b / 255f, 0x31 / 255f, 1f);
    private static readonly Color4 TextColor = new(0xf2 / 255f, 0xf5 / 255f, 0xf7 / 255f, 1f);
    private static readonly Color4 Accent = new(0xff / 255f, 0x6a / 255f, 0x00 / 255f, 1f);
    private static readonly Color4 RedColor = new(0xff / 255f, 0x3b / 255f, 0x30 / 255f, 1f);

    /// <summary>胎温四档，阈值直接取 <see cref="Core.Visuals.TireVisualEvaluator"/> 的常量。</summary>
    private static readonly Color4 TireCold = new(0x4f / 255f, 0xc3 / 255f, 0xf7 / 255f, 1f);
    private static readonly Color4 TireWarm = new(0xff / 255f, 0xeb / 255f, 0x3b / 255f, 1f);
    private static readonly Color4 TireOverheat = new(0xf4 / 255f, 0x43 / 255f, 0x36 / 255f, 1f);

    /// <summary>悬挂填充色：与经典面板一致（正常 #7DFAFF / 超 82% 琥珀）。</summary>
    private static readonly Color4 SuspensionNormal = new(0.49f, 0.98f, 1f, 1f);
    private static readonly Color4 SuspensionWarn = new(1f, 0.69f, 0.13f, 1f);

    /// <summary>离屏绘制（无遥测）占位色。</summary>
    private static readonly Color4 PlaceholderColor = new(1f, 1f, 1f, 0.35f);

    // ── 依赖 ──

    private readonly IDWriteFactory? _dwrite;
    private readonly IDWriteFontCollection? _fonts;
    private readonly string _family;

    private readonly IDWriteTextFormat? _barNumberFormat;
    private readonly IDWriteTextFormat? _speedFormat;
    private readonly IDWriteTextFormat? _kmhFormat;
    private readonly IDWriteTextFormat? _gearFormat;
    private readonly IDWriteTextFormat? _valueFormat;
    private readonly IDWriteTextFormat? _valueUnitFormat;
    private readonly IDWriteTextFormat? _boostFormat;
    private readonly IDWriteTextFormat? _boostUnitFormat;
    private readonly IDWriteTextFormat? _tempFormat;
    private readonly IDWriteTextFormat? _tempUnitFormat;
    private readonly IDWriteTextFormat? _pctFormat;
    private readonly IDWriteTextFormat? _pctUnitFormat;

    /// <summary>定槽宽度（构造期实测，热路径不测量）。</summary>
    private readonly float _speedSlot;
    private readonly float _valueSlot;
    private readonly float _tempSlot;
    private readonly float _pctSlot;
    private readonly float[] _boostCells;

    /// <summary>静态单位串的实测宽度，用于「左对齐位置 → 居中绘制」的换算。</summary>
    private readonly float _kmhWidth;
    private readonly float _valueUnitWidth;
    private readonly float _boostUnitWidth;
    private readonly float _tempUnitWidth;
    private readonly float _pctUnitWidth;

    private readonly Dictionary<uint, ID2D1SolidColorBrush> _brushes = [];

    /// <summary>换挡闪烁强度（1 → 0），原型 <c>sim.flash</c>。</summary>
    private float _flash;

    /// <summary>
    /// 轮胎打滑爆闪的相位（秒，自累积，取模 1）。
    /// <para>
    /// ⚠️ **不能用 `Environment.TickCount64`**（经典面板是那么写的）：格阵要进 snapshot 与基线，
    /// 墙钟会让同一份遥测每次画出不同亮度，基线永远对不上。snapshot 的 `deltaSeconds` 为 0，
    /// 相位恒为 0 → 波形 0.5、亮度 65%，逐帧可复现。
    /// </para>
    /// </summary>
    private float _flashPhase;

    private int _lastGear = int.MinValue;
    private string _stableGearText = "N";

    internal GridArrayScene(IDWriteFactory? dwrite, IDWriteFontCollection? customFonts)
    {
        _dwrite = dwrite;
        _fonts = customFonts;
        _family = ResolveFamilyName(customFonts) ?? "Rajdhani";

        _barNumberFormat = CreateFormat(BarNumberSize, FontWeight.SemiBold);
        _speedFormat = CreateFormat(SpeedSize, FontWeight.SemiBold);
        _kmhFormat = CreateFormat(KmhSize, FontWeight.SemiBold);
        _gearFormat = CreateFormat(GearSize, FontWeight.Medium);
        _valueFormat = CreateFormat(ValueSize, FontWeight.SemiBold);
        _valueUnitFormat = CreateFormat(ValueUnitSize, FontWeight.SemiBold);
        _boostFormat = CreateFormat(BoostSize, FontWeight.Bold);
        _boostUnitFormat = CreateFormat(BoostUnitSize, FontWeight.SemiBold);
        _tempFormat = CreateFormat(TempSize, FontWeight.Bold);
        _tempUnitFormat = CreateFormat(TempUnitSize, FontWeight.SemiBold);
        _pctFormat = CreateFormat(PctSize, FontWeight.SemiBold);
        _pctUnitFormat = CreateFormat(PctUnitSize, FontWeight.SemiBold);

        _speedSlot = MeasureWidestDigit(dwrite, _speedFormat, SpeedSize);
        _valueSlot = MeasureWidestDigit(dwrite, _valueFormat, ValueSize);
        _tempSlot = MeasureWidestDigit(dwrite, _tempFormat, TempSize);
        _pctSlot = MeasureWidestDigit(dwrite, _pctFormat, PctSize);
        _boostCells = HudDraw.BuildSignedCells(dwrite, _boostFormat, HudDraw.BoostDecimals, BoostSize);

        _kmhWidth = HudDraw.MeasureAdvance(dwrite, _kmhFormat, "km/h");
        _valueUnitWidth = Math.Max(
            HudDraw.MeasureAdvance(dwrite, _valueUnitFormat, "N·m"),
            HudDraw.MeasureAdvance(dwrite, _valueUnitFormat, "kW"));
        _boostUnitWidth = HudDraw.MeasureAdvance(dwrite, _boostUnitFormat, "bar");
        _tempUnitWidth = HudDraw.MeasureAdvance(dwrite, _tempUnitFormat, "°C");
        _pctUnitWidth = HudDraw.MeasureAdvance(dwrite, _pctUnitFormat, "%");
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
        float widthRatio = layout.WidthRatio > 0 ? (float)layout.WidthRatio : 0.40f;
        float scale = Math.Clamp(widthRatio * viewportWidth / BaseWidth, 0.05f, 20f);
        float left = viewportX + (float)(layout.X * viewportWidth);
        float top = viewportY + (float)(layout.Y * viewportHeight);

        float spanRpm = ResolveTachoSpan(maxRpm);
        float redlineRatio = ResolveRedlineRatio(learner, packet, hasPacket, maxRpm, spanRpm, useLearnedRedline);
        float rpmRatio = hasPacket ? Math.Clamp(packet.CurrentEngineRpm / spanRpm, 0f, 1f) : 0f;

        AdvanceFlash(packet, hasPacket, deltaSeconds);
        AdvanceTireFlash(deltaSeconds);

        // 原型坐标 → 基准 → 屏幕：先乘 K 再乘 scale，然后按原点平移。
        float k = scale * K;
        Matrix3x2 caller = target.Transform;
        target.Transform = Matrix3x2.CreateScale(k)
            * Matrix3x2.CreateTranslation(left - (OriginX * k), top - (OriginY * k));

        DrawPanel(target);
        DrawRpmBar(target, rpmRatio, redlineRatio, spanRpm);
        DrawSpeedAndGear(target, packet, hasPacket);
        DrawLowerRow(target, packet, hasPacket);
        DrawWheelCells(target, packet, hasPacket);

        target.Transform = caller;
    }

    /// <summary>转速量程：按千转向上取整，夹 4~16。与其它单表同一口径。</summary>
    private static float ResolveTachoSpan(float maxRpm)
    {
        int thousands = (int)Math.Ceiling(Math.Max(maxRpm, 1000f) / 1000f);
        thousands = Math.Clamp(thousands, 4, 16);
        return thousands * 1000f;
    }

    /// <summary>
    /// 红区比例。⚠️ <see cref="ShiftPointLearner.GetRedlineRatio"/> 的契约是「占 maxRpm」，
    /// 而本表转速条按 spanRpm 铺，两者分母不同，必须换回转速再除。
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

    /// <summary>换挡瞬间档位框闪一下（原型 <c>sim.flash = 1</c> 后按 3.2/s 衰减）。</summary>
    private void AdvanceFlash(in ForzaDataPacket packet, bool hasPacket, double deltaSeconds)
    {
        int gear = hasPacket ? packet.GearNumber : int.MinValue;
        if (gear != _lastGear)
        {
            if (_lastGear != int.MinValue)
            {
                _flash = 1f;
            }

            _lastGear = gear;
        }

        if (_flash > 0f)
        {
            _flash = Math.Max(0f, _flash - ((float)deltaSeconds * FlashDecay));
        }
    }

    /// <summary>
    /// 轮胎爆闪相位：5 Hz，与经典面板的闪烁频率一致。
    /// <para>
    /// 取模到 [0,1) 而不是无限累加 —— float 累加久了精度会掉，且正弦只需要相位。
    /// </para>
    /// </summary>
    private void AdvanceTireFlash(double deltaSeconds)
    {
        _flashPhase = (float)((_flashPhase + (deltaSeconds * TireFlashHz)) % 1.0);
    }

    // ── 绘制 ──

    /// <summary>内容包围盒右下角（原型坐标，实测值）。</summary>
    private const float BoundsRight = 750.7f;
    private const float BoundsBottom = 306.4f;

    /// <summary>底板 + 外框 + 四角橙色 L 标（原型装饰，用户要求全保留）。</summary>
    private void DrawPanel(ID2D1RenderTarget target)
    {
        // ⚠️ 底板只铺**内容包围盒**，不铺原型整张 760×315 画布。
        // 基准 598×240 是内容包围盒等比缩出来的，铺整张画布会让暗板比布局框大一圈
        // （实测贴边满 alpha、布局编辑器里框比图形小）。
        Fill(target, OriginX, OriginY, BoundsRight, BoundsBottom, PanelFill);
        Box(target, 10.5f, 10.5f, CanvasWidth - 21f, CanvasHeight - 21f, LineColor, 1f, 1f);

        (float x, float y, float dx, float dy)[] corners =
        [
            (10f, 10f, 1f, 1f),
            (CanvasWidth - 10f, 10f, -1f, 1f),
            (10f, CanvasHeight - 10f, 1f, -1f),
            (CanvasWidth - 10f, CanvasHeight - 10f, -1f, -1f),
        ];

        ID2D1SolidColorBrush accent = GetBrush(target, WithAlpha(Accent, 0.9f));
        foreach ((float x, float y, float dx, float dy) in corners)
        {
            target.DrawLine(new Vector2(x, y), new Vector2(x + (dx * 14f), y), accent, 2f);
            target.DrawLine(new Vector2(x, y), new Vector2(x, y + (dy * 14f)), accent, 2f);
        }
    }

    /// <summary>
    /// 顶栏通栏转速条 + 千转数字 + 当前值游标。
    /// <para>
    /// ⚠️ 段数与红区**都跟量程/学习红区现算**：原型写死 <c>N=50</c>（配 9000 量程）、
    /// 红区 <c>i &gt;= 45</c>（= 90%）、数字 <c>0..10</c>，搬到自适应量程后三者会互相错开。
    /// </para>
    /// </summary>
    private void DrawRpmBar(ID2D1RenderTarget target, float rpmRatio, float redlineRatio, float spanRpm)
    {
        int top = Math.Max(1, (int)Math.Round(spanRpm / 1000f));
        int segments = top * SegmentsPerThousand;
        float segWidth = BarWidth / segments;

        for (int i = 0; i < segments; i++)
        {
            float fraction = (float)i / segments;
            bool lit = fraction < rpmRatio;
            bool red = fraction >= redlineRatio;
            Color4 color = WithAlpha(red ? RedColor : TextColor, lit ? 0.95f : 0.10f);

            float x = BarLeft + (i * segWidth);
            Fill(target, x, BarTop, x + segWidth - BarGap, BarTop + BarHeight, color);
        }

        // 千转数字 0..千转数：落在红区比例内的转红，与刻度条同一阈值。
        for (int i = 0; i <= top; i++)
        {
            float fraction = (float)i / top;
            bool red = fraction >= redlineRatio;
            Color4 color = WithAlpha(red ? RedColor : TextColor, red ? 0.9f : 0.5f);
            float x = BarLeft + (BarWidth * i / top);

            DrawCentered(target, _barNumberFormat, i.ToString(CultureInfo.InvariantCulture), x, BarNumberY, 18f, 12f, color);
        }

        // 当前值游标：跨过整条的高度，压在数字行上方。
        float cursorX = BarLeft + (BarWidth * rpmRatio);
        Fill(target, cursorX - 1f, CursorTop, cursorX + 1f, CursorTop + CursorHeight, Accent);

        Line(target, 20f, 72f, CanvasWidth - 20f, 72f, LineColor, 1f, 1f);
    }

    /// <summary>速度大读数 + km/h + 档位方框（十位幽灵 0 与原型一致）。</summary>
    private void DrawSpeedAndGear(ID2D1RenderTarget target, in ForzaDataPacket packet, bool hasPacket)
    {
        // 原型 3 位定槽，右边缘钉在 70 + SW，读数变宽变窄都不会左右挪。
        float rightEdge = 70f + (3f * _speedSlot);
        string speedText = hasPacket
            ? Math.Round(packet.SpeedKmh).ToString(CultureInfo.InvariantCulture)
            : "--";
        DrawSlots(target, _speedFormat, speedText, rightEdge, 126f, _speedSlot, SpeedSize * 0.62f, TextColor);

        DrawLeftAligned(target, _kmhFormat, "km/h", rightEdge + 12f, 148f, _kmhWidth, KmhSize, WithAlpha(TextColor, 0.5f));

        float flashAlpha = _flash > 0f ? 0.5f + (0.5f * _flash) : 1f;
        Box(
            target,
            GearBoxX,
            GearBoxY,
            GearBoxSize,
            GearBoxSize,
            _flash > 0f ? Accent : LineColor,
            1.5f,
            flashAlpha);

        DrawGear(target, packet, hasPacket);
    }

    /// <summary>档位：1~10 两位定槽（十位幽灵 0），0 → N，-1 → R，11 → 沿用上一档。</summary>
    private void DrawGear(ID2D1RenderTarget target, in ForzaDataPacket packet, bool hasPacket)
    {
        string gearText = hasPacket ? FormatGear(packet.GearNumber) : "N";
        float centerX = GearBoxX + (GearBoxSize / 2f);
        float centerY = 126f;

        if (gearText is "N" or "R" or "-")
        {
            DrawCentered(target, _gearFormat, gearText, centerX, centerY, 48f, GearSize * 0.62f, TextColor);
            return;
        }

        if (!int.TryParse(gearText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int gear))
        {
            DrawCentered(target, _gearFormat, gearText, centerX, centerY, 48f, GearSize * 0.62f, TextColor);
            return;
        }

        // 十位：只有 10 档才是实心 1，其余档位画幽灵 0（alpha 0.16）。
        int tens = gear / 10;
        int ones = gear % 10;
        DrawCentered(target, _gearFormat, tens.ToString(CultureInfo.InvariantCulture), centerX - 16f, centerY, 24f, GearSize * 0.62f, WithAlpha(TextColor, tens != 0 ? 1f : 0.16f));
        DrawCentered(target, _gearFormat, ones.ToString(CultureInfo.InvariantCulture), centerX + 16f, centerY, 24f, GearSize * 0.62f, TextColor);
    }

    /// <summary>第二行三宫格：扭矩 N·m / 功率 kW / 增压 bar（**只要数字，不要进度条**）。</summary>
    private void DrawLowerRow(ID2D1RenderTarget target, in ForzaDataPacket packet, bool hasPacket)
    {
        string torqueText = hasPacket
            ? HudDraw.Truncate(Math.Max(0f, packet.TorqueNm), 0)
            : "--";
        DrawValueBox(target, LowerBoxX[0], torqueText, "N·m");

        string powerText = hasPacket
            ? HudDraw.Truncate(Math.Max(0f, packet.PowerKw), 0)
            : "--";
        DrawValueBox(target, LowerBoxX[1], powerText, "kW");

        // 增压：项目级标准是「带符号 + 两位小数」，走定槽绘制，正负切换整串宽度不变。
        float boostX = LowerBoxX[2];
        float boostY = LowerRowY;
        Box(target, boostX, boostY, LowerBoxWidth, LowerBoxHeight, LineColor, 1.5f, 1f);

        Color4 boostColor = Accent;
        if (hasPacket)
        {
            string boostText = HudDraw.Signed(packet.BoostBar, HudDraw.BoostDecimals);
            HudDraw.FixedCellsRightAligned(
                target,
                boostText,
                _boostFormat,
                GetBrush(target, boostColor),
                boostX + 92f,
                241f,
                _boostCells,
                BoostSize * 0.62f);
        }
        else
        {
            DrawSlots(target, _boostFormat, "--", boostX + 60f, 241f, BoostSize * 0.6f, BoostSize * 0.62f, PlaceholderColor);
        }

        DrawLeftAligned(target, _boostUnitFormat, "bar", boostX + 100f, 241f, _boostUnitWidth, BoostUnitSize, WithAlpha(boostColor, 0.85f));
    }

    /// <summary>三宫格里「数值 + 单位」的共用画法（扭矩 / 功率）。</summary>
    private void DrawValueBox(ID2D1RenderTarget target, float boxX, string valueText, string unit)
    {
        Box(target, boxX, LowerRowY, LowerBoxWidth, LowerBoxHeight, LineColor, 1.5f, 1f);

        // 数值到 4 位数时左侧显得挤（2026-12-03 用户要求），数字与单位**整体**右移 5。
        // 只挪锚点一次，数字与单位共用同一个 `rightEdge`，两者间距不受影响。
        float rightEdge = boxX + ValueBoxInsetX + (ValueDigits * _valueSlot) + ValueBoxShiftX;
        Color4 color = valueText == "--" ? PlaceholderColor : TextColor;
        DrawSlots(target, _valueFormat, valueText, rightEdge, 241f, _valueSlot, ValueSize * 0.62f, color);

        DrawLeftAligned(
            target,
            _valueUnitFormat,
            unit,
            rightEdge + 8f,
            241f,
            _valueUnitWidth,
            ValueUnitSize,
            WithAlpha(TextColor, 0.6f));
    }

    /// <summary>右侧 2×2：每格「轮胎形 + 悬挂微条 + 胎温 + 悬挂%」（左右两列镜像）。</summary>
    private void DrawWheelCells(ID2D1RenderTarget target, in ForzaDataPacket packet, bool hasPacket)
    {
        Line(target, ColumnDividerX, 76f, ColumnDividerX, 294f, LineColor, 1f, 1f);

        float[] temps = hasPacket
            ? [
                (packet.TireTempFrontLeft - 32f) * 5f / 9f,
                (packet.TireTempFrontRight - 32f) * 5f / 9f,
                (packet.TireTempRearLeft - 32f) * 5f / 9f,
                (packet.TireTempRearRight - 32f) * 5f / 9f,
            ]
            : [float.NaN, float.NaN, float.NaN, float.NaN];

        float[] suspensions = hasPacket
            ? [
                packet.NormalizedSuspensionTravelFrontLeft,
                packet.NormalizedSuspensionTravelFrontRight,
                packet.NormalizedSuspensionTravelRearLeft,
                packet.NormalizedSuspensionTravelRearRight,
            ]
            : [0f, 0f, 0f, 0f];

        // 四轮合成滑移：与经典面板的轮胎与悬挂模块同一输入，用于打滑描边与爆闪。
        float[] slips = hasPacket
            ? [
                packet.TireCombinedSlipFrontLeft,
                packet.TireCombinedSlipFrontRight,
                packet.TireCombinedSlipRearLeft,
                packet.TireCombinedSlipRearRight,
            ]
            : [0f, 0f, 0f, 0f];

        int index = 0;
        foreach (float cellY in CellY)
        {
            foreach (float cellX in CellX)
            {
                DrawWheelCell(target, cellX, cellY, index, temps[index], suspensions[index], slips[index]);
                index++;
            }
        }
    }

    private void DrawWheelCell(
        ID2D1RenderTarget target,
        float x,
        float y,
        int index,
        float tempCelsius,
        float suspension,
        float combinedSlip)
    {
        Box(target, x + 0.5f, y + 0.5f, CellWidth - 1f, CellHeight - 1f, LineColor, 1f, 1f);

        // 右半屏镜像：悬挂微条在轮胎形左侧、读数值靠左。
        bool mirrored = index % 2 == 1;
        float tireX = mirrored ? x + 90f : x + 10f;

        // 轮胎形：**填充色跟胎温、描边色跟滑移、临界打滑 5Hz 闪烁**，
        // 与经典面板的轮胎与悬挂模块（`HudScene.DrawTireCorner`）同一套 TireVisualEvaluator。
        // 2026-12-03 用户反馈「轮胎没随温度改变填充色、打滑也不闪烁」—— 上一版只拿它给数字取色，
        // 轮胎形还是写死的白描边，等于没用上这套评估器。
        bool hasTemp = !float.IsNaN(tempCelsius);
        Color4 tireFill;
        Color4 tireBorder;

        if (hasTemp)
        {
            TireVisualState state = TireVisualEvaluator.Evaluate(tempCelsius, combinedSlip);

            float alphaFactor = 1f;
            if (state.Effect == TireGripEffect.Critical)
            {
                // ⚠️ 闪烁相位用**本场景自累积**的 `_flashPhase`，不用 `Environment.TickCount64`。
                // 经典面板用的是 TickCount64，但它是真机面板、不进 snapshot；
                // 格阵要进 snapshot 与基线，用墙钟会让同一份遥测每次画出不同亮度，
                // 基线永远对不上。snapshot 的 deltaSeconds 恒为 0 → 相位固定在 0，
                // 波形取 0.5、亮度 65%，逐帧可复现。
                double wave = 0.5 + (0.5 * Math.Sin(_flashPhase * 2.0 * Math.PI));
                alphaFactor = (float)(1.0 - (0.7 * wave * state.FlashIntensity));
            }

            tireFill = ToColor4(state.BaseColor, alphaFactor);
            tireBorder = ToColor4(state.BorderColor, alphaFactor);
        }
        else
        {
            tireFill = new Color4(1f, 1f, 1f, 0x40 / 255f);
            tireBorder = new Color4(1f, 1f, 1f, 0x99 / 255f);
        }

        System.Drawing.RectangleF tireRect = new(tireX, y + 30f, 24f, 46f);
        RoundedRectangle tireRounded = new(tireRect, 5f, 5f);
        target.FillRoundedRectangle(tireRounded, GetBrush(target, tireFill));
        target.DrawRoundedRectangle(tireRounded, GetBrush(target, tireBorder), 1.5f);

        for (int k = 0; k < 3; k++)
        {
            float lineY = y + 40f + (k * 12f);
            target.DrawLine(
                new Vector2(tireX + 5f, lineY),
                new Vector2(tireX + 19f, lineY),
                GetBrush(target, WithAlpha(TextColor, 0.35f)),
                1f);
        }

        // 胎温：数字颜色仍按四档，与填充色同一套阈值（正常档用白色，见 TireTempColor 注释）。
        Color4 tempColor = hasTemp ? TireTempColor(tempCelsius) : PlaceholderColor;
        string tempText = hasTemp
            ? Math.Round(tempCelsius).ToString(CultureInfo.InvariantCulture)
            : "--";

        float tempRightEdge = mirrored ? x + 10f + (3f * _tempSlot) : x + 54f + (3f * _tempSlot);
        DrawSlots(target, _tempFormat, tempText, tempRightEdge, y + 44f, _tempSlot, TempSize * 0.62f, tempColor);
        DrawLeftAligned(
            target,
            _tempUnitFormat,
            "°C",
            tempRightEdge + 3f,
            y + 44f,
            _tempUnitWidth,
            TempUnitSize,
            tempColor);

        // 悬挂百分比：定槽 3 位，右边缘与胎温同一套镜像规则。
        float ratio = Math.Clamp(suspension, 0f, 1f);
        string pctText = Math.Round(ratio * 100f).ToString(CultureInfo.InvariantCulture);
        float pctRightEdge = mirrored ? x + 14f + (3f * _pctSlot) : x + 58f + (3f * _pctSlot);
        DrawSlots(target, _pctFormat, pctText, pctRightEdge, y + 72f, _pctSlot, PctSize * 0.62f, WithAlpha(TextColor, 0.6f));
        DrawLeftAligned(
            target,
            _pctUnitFormat,
            "%",
            pctRightEdge + 3f,
            y + 72f,
            _pctUnitWidth,
            PctUnitSize,
            WithAlpha(TextColor, 0.6f));

        // 悬挂微条 5 格：从下往上点亮，超过 82% 整条转琥珀（与经典面板同一口径）。
        int lit = (int)Math.Round(ratio * 5f);
        float barX = mirrored ? x + 75f : x + 42f;
        Color4 litColor = ratio > SuspensionWarnRatio ? SuspensionWarn : SuspensionNormal;

        for (int k = 0; k < 5; k++)
        {
            bool on = k < lit;
            float cellTop = y + 30f + ((4 - k) * 10f);
            Fill(target, barX, cellTop, barX + 7f, cellTop + 8f, on ? WithAlpha(litColor, 0.9f) : WithAlpha(TextColor, 0.12f));
        }
    }

    /// <summary>胎温四档。正常档在 <see cref="TireVisualEvaluator"/> 里是「透明 = 不填充」，这里取白色。</summary>
    private static Color4 TireTempColor(float celsius)
    {
        if (celsius <= TireVisualEvaluator.ColdMaxCelsius)
        {
            return TireCold;
        }

        if (celsius <= TireVisualEvaluator.NormalMaxCelsius)
        {
            return TextColor;
        }

        if (celsius <= TireVisualEvaluator.OverheatMaxCelsius)
        {
            return TireWarm;
        }

        return TireOverheat;
    }

    /// <summary>档位文本：0 →「N」、-1 →「R」、11（换挡中）沿用上一档。与其它单表同一口径。</summary>
    private string FormatGear(int gearNumber)
    {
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

    // ── 绘制原语 ──

    /// <summary>⚠️ 填充一律 <see cref="RawRectF"/>(l,t,r,b)，不是 (x,y,w,h)。</summary>
    private void Fill(ID2D1RenderTarget target, float left, float top, float right, float bottom, Color4 color)
    {
        if (right <= left || bottom <= top)
        {
            return;
        }

        target.FillRectangle(new RawRectF(left, top, right, bottom), GetBrush(target, color));
    }

    private void Box(
        ID2D1RenderTarget target,
        float x,
        float y,
        float width,
        float height,
        Color4 color,
        float strokeWidth,
        float alpha)
    {
        target.DrawRectangle(
            new RawRectF(x, y, x + width, y + height),
            GetBrush(target, WithAlpha(color, alpha)),
            strokeWidth);
    }

    private void Line(
        ID2D1RenderTarget target,
        float x1,
        float y1,
        float x2,
        float y2,
        Color4 color,
        float strokeWidth,
        float alpha)
    {
        target.DrawLine(
            new Vector2(x1, y1),
            new Vector2(x2, y2),
            GetBrush(target, WithAlpha(color, alpha)),
            strokeWidth);
    }

    /// <summary>逐位定槽右对齐。比例字体逐字居中在等宽槽里，读数变化时整块不跳。</summary>
    private void DrawSlots(
        ID2D1RenderTarget target,
        IDWriteTextFormat? format,
        string text,
        float rightEdge,
        float centerY,
        float slotWidth,
        float height,
        Color4 color)
    {
        if (format is null || text.Length == 0)
        {
            return;
        }

        ID2D1SolidColorBrush brush = GetBrush(target, color);
        for (int i = 0; i < text.Length; i++)
        {
            float cellCenter = rightEdge - ((text.Length - 1 - i) * slotWidth) - (slotWidth / 2f);
            HudDraw.CenteredText(
                target,
                text[i].ToString(),
                format,
                brush,
                cellCenter,
                centerY,
                slotWidth,
                height);
        }
    }

    /// <summary>把「左边缘 + 实测宽度」换算成居中绘制，省掉一批 Lead 对齐的 TextFormat。</summary>
    private void DrawLeftAligned(
        ID2D1RenderTarget target,
        IDWriteTextFormat? format,
        string text,
        float left,
        float centerY,
        float measuredWidth,
        float size,
        Color4 color)
    {
        DrawCentered(target, format, text, left + (measuredWidth / 2f), centerY, measuredWidth, size, color);
    }

    private void DrawCentered(
        ID2D1RenderTarget target,
        IDWriteTextFormat? format,
        string text,
        float centerX,
        float centerY,
        float halfWidth,
        float height,
        Color4 color)
    {
        if (format is null)
        {
            return;
        }

        HudDraw.CenteredText(target, text, format, GetBrush(target, color), centerX, centerY, halfWidth * 2f, height);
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

    private static Color4 WithAlpha(Color4 color, float alpha)
        => new(color.R, color.G, color.B, Math.Clamp(alpha, 0f, 1f));

    /// <summary>`TireColor`（字节分量）→ D2D 画刷颜色；alpha 乘一个衰减系数用于爆闪。</summary>
    private static Color4 ToColor4(TireColor color, float alphaFactor)
    {
        return new Color4(
            color.R / 255f,
            color.G / 255f,
            color.B / 255f,
            Math.Clamp(color.A / 255f * alphaFactor, 0f, 1f));
    }

    private IDWriteTextFormat? CreateFormat(float size, FontWeight weight)
    {
        if (_dwrite is null)
        {
            return null;
        }

        IDWriteTextFormat format = _fonts is not null
            ? _dwrite.CreateTextFormat(_family, _fonts, weight, FontStyle.Normal, FontStretch.Normal, size, "zh-CN")
            : _dwrite.CreateTextFormat(_family, null!, weight, FontStyle.Normal, FontStretch.Normal, size, "zh-CN");

        format.TextAlignment = TextAlignment.Center;
        format.ParagraphAlignment = ParagraphAlignment.Center;
        format.WordWrapping = WordWrapping.NoWrap;
        return format;
    }

    /// <summary>字族筛选：优先 Rajdhani（原型主字族），退到 Orbitron / D-DIN。</summary>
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

    private static float MeasureWidestDigit(IDWriteFactory? dwrite, IDWriteTextFormat? format, float fallbackSize)
    {
        float widest = 0f;
        for (char c = '0'; c <= '9'; c++)
        {
            widest = Math.Max(widest, HudDraw.MeasureAdvance(dwrite, format, c.ToString()));
        }

        return widest > 0.1f ? widest : fallbackSize * 0.6f;
    }

    public void Dispose()
    {
        foreach (ID2D1SolidColorBrush brush in _brushes.Values)
        {
            brush.Dispose();
        }

        _brushes.Clear();

        _barNumberFormat?.Dispose();
        _speedFormat?.Dispose();
        _kmhFormat?.Dispose();
        _gearFormat?.Dispose();
        _valueFormat?.Dispose();
        _valueUnitFormat?.Dispose();
        _boostFormat?.Dispose();
        _boostUnitFormat?.Dispose();
        _tempFormat?.Dispose();
        _tempUnitFormat?.Dispose();
        _pctFormat?.Dispose();
        _pctUnitFormat?.Dispose();
    }
}
