using System.Globalization;
using System.Numerics;
using ForzaOverlay.Core.Learning;
using ForzaOverlay.Core.Telemetry;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;

namespace ForzaOverlay.App.Rendering;

/// <summary>
/// 画刷缓存：按 RGBA 打包成 uint key 复用 ID2D1SolidColorBrush。
/// 各仪表共用一个实例，避免同一颜色在不同面板里重复创建画刷。
/// </summary>
internal sealed class HudBrushCache : IDisposable
{
    private readonly Dictionary<uint, ID2D1SolidColorBrush> _cache = [];

    public ID2D1SolidColorBrush Get(ID2D1RenderTarget target, Color4 color)
    {
        uint key = ((uint)(color.R * 255f) << 24)
            | ((uint)(color.G * 255f) << 16)
            | ((uint)(color.B * 255f) << 8)
            | (uint)(color.A * 255f);

        if (!_cache.TryGetValue(key, out ID2D1SolidColorBrush? brush))
        {
            brush = target.CreateSolidColorBrush(color);
            _cache[key] = brush;
        }

        return brush;
    }

    public void Invalidate()
    {
        Dispose();
    }

    public void Dispose()
    {
        foreach (ID2D1SolidColorBrush brush in _cache.Values)
        {
            brush.Dispose();
        }

        _cache.Clear();
    }
}

/// <summary>
/// 文字布局缓存：实时数值每帧都在变，缓存 IDWriteTextLayout 以避免反复排版。
/// 上限 512 条，按最近使用顺序淘汰最冷条目，不清空仍在使用的热条目。
/// 键包含文字格式的 COM 指针，避免不同字号/字体复用错误排版。
/// </summary>
internal sealed class HudTextLayoutCache(IDWriteFactory? dwrite) : IDisposable
{
    private const int MaxCapacity = 512;

    private sealed record CacheKey(string Text, float Width, float Height, nint FormatPointer);

    private readonly Dictionary<CacheKey, IDWriteTextLayout> _cache = [];
    private readonly LinkedList<CacheKey> _lru = new();

    public void Draw(
        ID2D1RenderTarget target,
        string text,
        IDWriteTextFormat? format,
        ID2D1Brush brush,
        float x,
        float y,
        float width,
        float height)
    {
        if (format is null || dwrite is null)
        {
            return;
        }

        CacheKey key = new(text, width, height, format.NativePointer);
        if (!_cache.TryGetValue(key, out IDWriteTextLayout? layout))
        {
            // 先淘汰冷条目，再创建并插入当前条目；满表命中不会触发淘汰。
            while (_cache.Count >= MaxCapacity && _lru.First is { } oldest)
            {
                IDWriteTextLayout removed = _cache[oldest.Value];
                _cache.Remove(oldest.Value);
                removed.Dispose();
                _lru.RemoveFirst();
            }

            layout = dwrite.CreateTextLayout(text, format, width, height);
            _cache[key] = layout;
            _lru.AddLast(key);
        }
        else
        {
            // 命中即提升为最近使用；Dictionary 与链表同步删除后移到尾部。
            _lru.Remove(key);
            _lru.AddLast(key);
        }

        target.DrawTextLayout(new System.Numerics.Vector2(x, y), layout, brush);
    }

    public void Dispose()
    {
        foreach (IDWriteTextLayout layout in _cache.Values)
        {
            layout.Dispose();
        }

        _cache.Clear();
        _lru.Clear();
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// 档位文本格式化。-1 为倒挡、1~10 为前进档，其余为换挡中的越界值；
/// 记住最后一次有效档位（<see cref="_stableGear"/>），避免换挡瞬间闪烁。
/// 空档文案与初始档位可由调用方指定，以兼容既有场景各自的显示约定。
/// </summary>
internal sealed class GearTextFormatter(bool neutralIsN = false, int initialGear = int.MinValue)
{
    private int _stableGear = initialGear;

    public string Format(int gear)
    {
        if (gear is < -1 or > 10)
        {
            return _stableGear == int.MinValue
                ? "-"
                : _stableGear < 0
                    ? "R"
                    : _stableGear == 0 && neutralIsN
                        ? "N"
                        : _stableGear.ToString(CultureInfo.InvariantCulture);
        }

        _stableGear = gear;
        return gear < 0 ? "R" : gear == 0 && neutralIsN ? "N" : gear.ToString(CultureInfo.InvariantCulture);
    }
}

/// <summary>各仪表共用的文字绘制原语与数值格式化。</summary>
internal static class HudDraw
{
    /// <summary>
    /// 增压读数统一保留两位小数。
    /// <para>
    /// 用户 2026-11-26 定的项目级标准：**凡是显示增压数字的地方都按这个来**，
    /// 包括 <c>0.00</c> 这种整值也要带两位；配合定槽绘制，数值变化时数字不跳动。
    /// 改这里等于改全部面板，不要在单个场景里另写位数。
    /// </para>
    /// </summary>
    public const int BoostDecimals = 2;

    /// <summary>转速表量程：跟随车辆最大转速并按千转向上取整，夹在 4~16 千转。</summary>
    public static float TachoSpan(float maxRpm)
    {
        int thousands = (int)Math.Ceiling(Math.Max(maxRpm, 1000f) / 1000f);
        thousands = Math.Clamp(thousands, 4, 16);
        return thousands * 1000f;
    }

    /// <summary>学习红区占表盘量程的比例；未学习/关闭校正时沿用 75%。</summary>
    public static float RedlineRatio(
        ShiftPointLearner learner,
        in ForzaDataPacket packet,
        bool hasPacket,
        float maxRpm,
        float spanRpm,
        bool useLearnedRedline)
    {
        if (!hasPacket || !useLearnedRedline || spanRpm <= 1f)
        {
            // 这里返回的是「占表盘量程的比例」，不是转速；0.75 不能交给 TachoRedline 当 rpm。
            return 0.75f;
        }

        return TachoRedline(learner, in packet, hasPacket, maxRpm, spanRpm, useLearnedRedline, 0.75f)
            / spanRpm;
    }

    /// <summary>
    /// 把「占 maxRpm 的学习比例」换算成真实红区转速；调用方通过回退转速保留各自视觉口径。
    /// 算法与阈值不变：比例夹在 0.5~1.0，结果夹在 0~spanRpm。
    /// </summary>
    public static float TachoRedline(
        ShiftPointLearner learner,
        in ForzaDataPacket packet,
        bool hasPacket,
        float maxRpm,
        float spanRpm,
        bool useLearnedRedline,
        float fallbackRpm)
    {
        if (!hasPacket || !useLearnedRedline)
        {
            return spanRpm <= 1f ? fallbackRpm : Math.Clamp(fallbackRpm, 0f, spanRpm);
        }

        double ratio = Math.Clamp(learner.GetRedlineRatio(packet), 0.5, 1.0);
        return Math.Clamp((float)ratio * maxRpm, 0f, spanRpm);
    }

    /// <summary>SVG 角制极坐标：0° 正右、y 轴向下、角度顺时针增大。</summary>
    public static Vector2 PointOn(float cx, float cy, float radius, float angleDeg)
    {
        double radians = angleDeg * Math.PI / 180.0;
        return new Vector2(
            cx + (float)(radius * Math.Cos(radians)),
            cy + (float)(radius * Math.Sin(radians)));
    }

    /// <summary>弧度极坐标：0 为正右、y 轴向下；保留弧度场景原有 float 运算顺序。</summary>
    public static Vector2 PointOnRadians(float cx, float cy, float radius, float angleRad)
    {
        return new Vector2(
            cx + (MathF.Cos(angleRad) * radius),
            cy + (MathF.Sin(angleRad) * radius));
    }

    /// <summary>SVG 角制圆弧几何；顺逆与跨角阈值沿用各场景原实现。</summary>
    public static ID2D1PathGeometry BuildArcGeometry(
        ID2D1Factory factory,
        float radius,
        float fromDeg,
        float toDeg)
    {
        bool clockwise = toDeg >= fromDeg;
        float span = Math.Abs(toDeg - fromDeg);
        Vector2 start = PointOn(0f, 0f, radius, fromDeg);
        Vector2 end = PointOn(0f, 0f, radius, toDeg);

        ID2D1PathGeometry geometry = factory.CreatePathGeometry();
        using (ID2D1GeometrySink sink = geometry.Open())
        {
            sink.BeginFigure(start, FigureBegin.Hollow);
            sink.AddArc(new ArcSegment
            {
                Point = end,
                Size = new Size(radius, radius),
                RotationAngle = 0f,
                SweepDirection = clockwise ? SweepDirection.Clockwise : SweepDirection.CounterClockwise,
                ArcSize = span > 180f ? ArcSize.Large : ArcSize.Small,
            });
            sink.EndFigure(FigureEnd.Open);
            sink.Close();
        }

        return geometry;
    }

    /// <summary>绝对圆心的弧度圆弧几何；0 为正右，y 轴向下。</summary>
    public static ID2D1PathGeometry BuildArcGeometry(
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
                Size = new Size(radius, radius),
                RotationAngle = 0f,
                SweepDirection = clockwise ? SweepDirection.Clockwise : SweepDirection.CounterClockwise,
                ArcSize = span > MathF.PI ? ArcSize.Large : ArcSize.Small,
            });
            sink.EndFigure(FigureEnd.Open);
            sink.Close();
        }

        return geometry;
    }

    /// <summary>仪表数字统一字体候选；保留各场景原有候选顺序。</summary>
    public static readonly string[] NumberFontCandidates =
        ["Rajdhani", "Rajdhani SemiBold", "Rajdhani Bold", "Orbitron", "D-DIN"];

    /// <summary>基础 Rajdhani 候选；保持极简弧环与漂移锁链的原有解析顺序。</summary>
    public static readonly string[] BasicNumberFontCandidates =
        ["Rajdhani", "Rajdhani SemiBold", "Rajdhani-SemiBold"];

    /// <summary>档位大字优先 Orbitron；仅东京霓虹的档位大字使用。</summary>
    public static readonly string[] GearFontCandidates = ["Orbitron", "Rajdhani", "Rajdhani Bold"];

    /// <summary>在字体集合里按候选顺序解析字族；集合为空时返回 null。</summary>
    public static string? ResolveFamilyName(
        IDWriteFontCollection? collection,
        params string[] candidates)
    {
        if (collection is null)
        {
            return null;
        }

        foreach (string candidate in candidates)
        {
            if (collection.FindFamilyName(candidate, out _))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>角度转弧度；保持调用方原有 float 运算顺序。</summary>
    public static float Radians(float degrees) => degrees * MathF.PI / 180f;

    /// <summary>弧度转角度；与 SVG 角制的 PointOn / BuildArcGeometry 配套。</summary>
    public static float Degrees(float radians) => radians * 180f / MathF.PI;

    /// <summary>量 0~9 的最宽 advance；度量不可用时按字号兜底，避免定槽宽度塌成 0。</summary>
    public static float MeasureWidestDigit(IDWriteFactory? dwrite, IDWriteTextFormat? format, float fallbackSize)
    {
        float widest = 0f;
        for (char digit = '0'; digit <= '9'; digit++)
        {
            widest = Math.Max(widest, MeasureAdvance(dwrite, format, digit.ToString()));
        }

        return widest > 0.1f ? widest : fallbackSize * 0.6f;
    }

    /// <summary>返回同色相与 RGB、仅替换 alpha 的颜色副本。</summary>
    public static Color4 WithAlpha(Color4 color, float alpha) => new(color.R, color.G, color.B, alpha);

    public static void Text(
        ID2D1RenderTarget target,
        string text,
        IDWriteTextFormat? format,
        ID2D1Brush brush,
        float x,
        float y,
        float width,
        float height)
    {
        if (format is null)
        {
            return;
        }

        target.DrawText(text, format, new Rect(x, y, width, height), brush);
    }

    public static void CenteredText(
        ID2D1RenderTarget target,
        string text,
        IDWriteTextFormat? format,
        ID2D1Brush brush,
        float centerX,
        float centerY,
        float width,
        float height)
    {
        if (format is null)
        {
            return;
        }

        Rect rect = new(centerX - width / 2f, centerY - height / 2f, width, height);
        target.DrawText(text, format, rect, brush);
    }

    /// <summary>逐位定槽绘制：数字按固定槽宽排布，避免比例字体随数值宽度抖动。</summary>
    public static void FixedDigits(
        ID2D1RenderTarget target,
        string text,
        IDWriteTextFormat? format,
        ID2D1Brush brush,
        float centerX,
        float centerY,
        float slotWidth,
        float height)
        => FixedDigits(target, text, format, brush, centerX, centerY, slotWidth, height, 1f);

    /// <summary>定槽绘制；文字框宽度可按既有仪表的视觉标定放大，不改变槽位落点。</summary>
    public static void FixedDigits(
        ID2D1RenderTarget target,
        string text,
        IDWriteTextFormat? format,
        ID2D1Brush brush,
        float centerX,
        float centerY,
        float slotWidth,
        float height,
        float cellWidthScale)
    {
        if (format is null || text.Length == 0)
        {
            return;
        }

        float totalWidth = text.Length * slotWidth;
        float startX = centerX - totalWidth / 2f;

        for (int i = 0; i < text.Length; i++)
        {
            CenteredText(
                target,
                text[i].ToString(),
                format,
                brush,
                startX + i * slotWidth + slotWidth / 2f,
                centerY,
                slotWidth * cellWidthScale,
                height);
        }
    }

    /// <summary>
    /// 按「字符格」逐位绘制：每个字符占一格，格宽由调用方给定（可不相等）。
    /// <para>
    /// 与 <see cref="HudDraw.FixedDigits(ID2D1RenderTarget, string, IDWriteTextFormat?, ID2D1Brush, float, float, float, float)"/> 的区别是允许符号格、小数点格与数字格取不同宽度 ——
    /// 换算成等宽后小数点不该和数字一样宽，但**总宽必须恒定**，
    /// 这样数值怎么变整块都不会重新居中（2026-11-26 用户要求增压读数不跳动）。
    /// </para>
    /// </summary>
    public static void FixedCells(
        ID2D1RenderTarget target,
        string text,
        IDWriteTextFormat? format,
        ID2D1Brush brush,
        float centerX,
        float centerY,
        ReadOnlySpan<float> cellWidths,
        float height)
    {
        if (format is null || text.Length == 0 || cellWidths.Length != text.Length)
        {
            return;
        }

        float totalWidth = 0f;
        for (int i = 0; i < cellWidths.Length; i++)
        {
            totalWidth += cellWidths[i];
        }

        FixedCellsRightAligned(target, text, format, brush, centerX + (totalWidth / 2f), centerY, cellWidths, height);
    }

    /// <summary>同 <see cref="FixedCells"/>，但以**右边缘**为锚点 —— 用于原本右对齐的数值列。</summary>
    public static void FixedCellsRightAligned(
        ID2D1RenderTarget target,
        string text,
        IDWriteTextFormat? format,
        ID2D1Brush brush,
        float rightEdge,
        float centerY,
        ReadOnlySpan<float> cellWidths,
        float height)
    {
        if (format is null || text.Length == 0 || cellWidths.Length != text.Length)
        {
            return;
        }

        float totalWidth = 0f;
        for (int i = 0; i < cellWidths.Length; i++)
        {
            totalWidth += cellWidths[i];
        }

        float cursor = rightEdge - totalWidth;
        for (int i = 0; i < text.Length; i++)
        {
            float cell = cellWidths[i];
            CenteredText(target, text[i].ToString(), format, brush, cursor + cell / 2f, centerY, cell, height);
            cursor += cell;
        }
    }

    /// <summary>按「符号 + 数字 + 小数点 + N 位数字」的固定格宽建一张表。</summary>
    public static float[] BuildSignedCells(
        IDWriteFactory? dwrite,
        IDWriteTextFormat? format,
        int decimals,
        float fallbackEm)
    {
        float signWidth = Math.Max(
            MeasureAdvance(dwrite, format, "+"),
            MeasureAdvance(dwrite, format, "-"));
        float dotWidth = MeasureAdvance(dwrite, format, ".");
        float widestDigit = MeasureWidestDigit(dwrite, format, fallbackEm);

        if (signWidth <= 0f)
        {
            signWidth = fallbackEm * 0.55f;
        }

        if (dotWidth <= 0f)
        {
            dotWidth = fallbackEm * 0.20f;
        }

        float[] cells = new float[decimals + 3];
        cells[0] = signWidth;
        cells[1] = widestDigit;
        cells[2] = dotWidth;
        for (int i = 0; i < decimals; i++)
        {
            cells[3 + i] = widestDigit;
        }

        return cells;
    }

    /// <summary>
    /// 量一段文字在当前格式下的排版宽度。**只在初始化期调用**（构造时算一次存下来）：
    /// 每帧新建 <c>IDWriteTextLayout</c> 会持续分配，与「热路径禁止分配」的约定冲突。
    /// </summary>
    public static float MeasureAdvance(IDWriteFactory? dwrite, IDWriteTextFormat? format, string text)
    {
        if (dwrite is null || format is null || text.Length == 0)
        {
            return 0f;
        }

        using IDWriteTextLayout layout = dwrite.CreateTextLayout(text, format, 4096f, 4096f);
        return layout.Metrics.WidthIncludingTrailingWhitespace;
    }

    /// <summary>
    /// 截断而非四舍五入——用户明确要求保持截断口径，不要改成 Math.Round。
    /// </summary>
    public static string Truncate(double value, int decimals)
    {
        double factor = Math.Pow(10, decimals);
        double truncated = Math.Truncate(value * factor) / factor;
        return truncated.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 带正负号的定点小数：**恒为「符号 + 整数 + 小数点 + decimals 位」**，字符数固定。
    /// <para>
    /// 增压读数专用（2026-11-26 用户要求）：定宽后配合定槽绘制，数值怎么变整块都不重新居中。
    /// 整数段只有 1 位是增压量程决定的（-1.0~3.0 bar），换量程需同步改定槽常量。
    /// </para>
    /// <para>
    /// **截断前先消浮点误差**：遥测的 `BoostBar` 是 float，界面输入的 -0.35 实际存成
    /// -0.34999999…，直接截断会显示 -0.34（用户 2026-11-26 出图发现）。
    /// 这里按量级加一个极小的偏移再截断，只抵消 1e-7 级别的二进制表示误差，
    /// 不影响「截断不四舍五入」的口径 —— 真实值 0.3499 仍会显示 0.34。
    /// </para>
    /// <para>
    /// 截断后为 0 时统一取「+」而不是「-」，否则会出现毫无意义的 <c>-0.00</c>。
    /// </para>
    /// </summary>
    public static string Signed(double value, int decimals)
    {
        // 偏移量与量级挂钩：数值越大，float 的有效位越粗，需要的补偿也越大。
        // 1e-6 对增压量级（个位以下）足够，又远小于任何有意义的读数变化。
        double epsilon = Math.Max(Math.Abs(value), 1.0) * 1e-6;

        double oriented = value >= 0 ? value + epsilon : value - epsilon;
        string body = Truncate(Math.Abs(oriented), decimals);
        bool negative = oriented < 0 && body.Any(digit => digit is >= '1' and <= '9');
        return (negative ? "-" : "+") + body;
    }
}
