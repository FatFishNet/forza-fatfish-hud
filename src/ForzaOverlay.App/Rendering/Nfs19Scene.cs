using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Numerics;
using ForzaOverlay.Core.Configuration;
using ForzaOverlay.Core.Learning;
using ForzaOverlay.Core.Telemetry;
using SharpGen.Runtime;
using Vortice;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;

namespace ForzaOverlay.App.Rendering;

/// <summary>
/// 仿NFS19 仪表渲染器。几何来自最终版原型 <c>temp/panel-speedo-nfs19</c>，内部坐标按原型 640×479 书写。
/// 对外基准尺寸是 601×416（图形包围盒 + 5px 安全边距），差异由 <see cref="ContentShiftX"/> 平移吸收。
/// 由 <see cref="HudScene"/> 委派调用，本类只负责画，不参与遥测采集与布局调度。
/// </summary>
internal sealed class Nfs19Scene : IDisposable
{
    private const float BaseWidth = 601f;
    private const float BaseHeight = 416f;

    // 原型画布 640×479，但图形实际只占 590.16×405.72（左上角在 7.84,43）。
    // 内部坐标仍按原型写，绘制时整体平移，让内容左上角落到 (5,5) 的 5px 安全边距上——
    // 这样基准尺寸等于图形包围盒，布局编辑器的框才不会被空白撑大。
    private const float ContentShiftX = -2.84f;
    private const float ContentShiftY = -38f;

    // 主表：圆心、扫掠、刻度与底带半径
    private const float CenterX = 236f;
    private const float CenterY = 237f;
    private const float AngleStart = 235f;
    private const float AngleSweep = 251f;
    private const float TickOuter = 183f;
    private const float TickMajor = 158f;
    private const float TickMinor = 170f;
    private const float LabelRadius = 131f;
    private const float GlyphScaleX = 0.98f;
    private const float GlyphScaleY = 1.05f;
    private const float GlyphAdvance = 23f;
    private const float GlyphBoxWidth = 20f;
    private const float GlyphBaseline = 9.45f;
    private const float BandOuter = 189f;
    private const float BandInner = 131f;
    private const float BandPad = 5f;

    // 增压小表：整组 translate(-80 -74) scale(1.44)
    private const float BoostTranslateX = -80f;
    private const float BoostTranslateY = -74f;
    private const float BoostScale = 1.44f;
    private const float BoostCenterX = 128f;
    private const float BoostCenterY = 296f;
    private const float BoostRadius = 58f;
    private const float BoostAngle = 120f;
    private const float BoostTickMajor = 53.1f;
    private const float BoostTickMinor = 54.8f;
    private const float BoostBandOuter = 63f;
    private const float BoostBandInner = 41f;
    private const float BoostBandPad = 4f;
    private const float BoostBandRedWidth = 15f;
    private const float BoostLabelRadius = 41f;
    private const float BoostZeroScale = 0.55f;
    /// <summary>增压表量程：0 居中，左右各到此值占满 120°。超出即爆表外摆。</summary>
    private const float BoostFullScaleBar = 2.0f;
    private const float MainOffsetX = 168f;
    private const float NeedleTipY = 59f;
    private const float NeedleTailY = 271f;

    // 液晶窗与数字槽位
    private const float LcdX = 159f;
    private const float LcdY = 343.5f;
    private const float LcdWidth = 154f;
    private const float LcdHeight = 57f;
    private const float LcdRadius = 4f;
    private const float SpeedSlotX = 187.5f;
    private const float SpeedSlotStep = 33.09f;
    private const float SpeedSlotY = 347.8f;
    /// <summary>时速七段缩放：数字高 44×1.0545 ≈ 46.4，比 1.10 时小 2 个设计像素。</summary>
    private const float SpeedSlotScale = 1.0545f;
    private const float GearSlotY = 275f;
    private const float GearSlotScale = 1.02f;
    private const float GearGap = 4f;
    /// <summary>单个档位槽的宽度（含字形两侧留白），两位数字总宽 = 2×此值 + 间距。</summary>
    private const float GearSlotWidth = 26f * GearSlotScale;

    // 配色（来自原型 CSS）
    private static readonly Color4 TickColor = new(0xC4 / 255f, 0xED / 255f, 0xFF / 255f, 1f);
    private static readonly Color4 RedColor = new(0xFF / 255f, 0x3A / 255f, 0x2F / 255f, 1f);
    private static readonly Color4 GlyphColor = new(0xBD / 255f, 0xE8 / 255f, 0xFF / 255f, 1f);
    private static readonly Color4 CaptionColor = new(0xB4 / 255f, 0xE4 / 255f, 0xFF / 255f, 1f);
    private static readonly Color4 UnitColor = new(0xBD / 255f, 0xE8 / 255f, 0xFF / 255f, 1f);
    private static readonly Color4 BandBlueColor = new(139f / 255f, 220f / 255f, 255f / 255f, 0.035f);
    private static readonly Color4 BandRedColor = new(1f, 64f / 255f, 72f / 255f, 0.05f);
    private static readonly Color4 SpeedOnColor = new(0x16 / 255f, 0x28 / 255f, 0x3F / 255f, 1f);
    private static readonly Color4 SpeedOffColor = new(0x3A / 255f, 0x55 / 255f, 0x66 / 255f, 0.14f);
    private static readonly Color4 GearOnColor = new(1f, 0x62 / 255f, 0x3C / 255f, 1f);
    /// <summary>
    /// 档位熄灭段的"幽灵色"：与亮段同色（#FF623C），仅靠低透明度压暗，
    /// 使未点亮的笔画保留同色系的淡淡轮廓，数字整体形状始终可辨。
    /// 与原型（熄灭段完全隐藏）不同，属于有意调整。
    /// </summary>
    private static readonly Color4 GearOffColor = new(1f, 0x62 / 255f, 0x3C / 255f, 0.21f);

    // 时速固定 000..999，档位固定 R/N/1..10；静态查表避免每帧格式化短命字符串。
    private static readonly string[] SpeedTexts = CreateSpeedTexts();

    private readonly Nfs19GlyphCache _glyphs = new();
    private IDWriteTextFormat? _captionFormat;
    private IDWriteTextFormat? _captionSmallFormat;
    private IDWriteTextFormat? _unitFormat;
    private IDWriteTextFormat? _boostCaptionFormat;
    private IDWriteTextFormat? _boostSignFormat;

    private ID2D1StrokeStyle? _roundStroke;
    private ID2D1PathGeometry? _needleBody;
    private ID2D1PathGeometry? _needleCore;
    private ID2D1PathGeometry? _boostNeedleBody;
    private ID2D1PathGeometry? _boostNeedleCore;
    private readonly GearTextFormatter _gearFormatter = new(neutralIsN: true, initialGear: 0);
    private ID2D1PathGeometry? _mainBandBlue;
    private ID2D1PathGeometry? _mainBandRed;
    private ID2D1PathGeometry? _boostBandBlue;
    private ID2D1PathGeometry? _boostBandRed;

    // 几何按 (spanRpm, redlineRpm) 缓存，换车时重建一次
    private float _cachedSpanRpm;
    private float _cachedRedlineRpm;
    private bool _geometryBuilt;

    // ── 渐变资源缓存（2026-12-08）────────────────────────────────────
    //
    // 这些渐变画刷原来每帧在 Draw 路径里新建 + 立即 Dispose。微软 Direct2D
    // 官方性能文档明确写着「Resource creation and deletion on hardware are
    // expensive（需要与显卡通信）」「Reuse resources when possible」，并给出
    // 「渲染相同内容时应缓存」的指引。
    //
    // 实测口径：每帧约 6 组 GradientStopCollection + 6 个渐变画刷 = 12 个
    // D2D 资源对象；60fps 下约 720 次/秒。这正是「只有仿NFS19 一款仪表会让
    // GPU / CPU 同时升高」的根因 —— 其余仪表（AltezzaScene / EsScene /
    // TokyoNeonScene 等）本来就把渐变存成字段只建一次。
    //
    // 不能做成 static：D2D 画刷绑定具体的 ID2D1RenderTarget，设备重建
    // （GpuOverlayWindow.ReleaseD3D）后会变成野引用。所以走「实例字段 +
    // 惰性创建 + Dispose 释放」，与 AltezzaScene.GetFaceBrush 完全同构。
    private ID2D1RadialGradientBrush? _needleHaloBrush;
    private ID2D1LinearGradientBrush? _needleBodyBrush;
    private ID2D1LinearGradientBrush? _needleCoreBrush;
    private ID2D1RadialGradientBrush? _boostNeedleHaloBrush;
    private ID2D1LinearGradientBrush? _boostNeedleBrush;
    private ID2D1LinearGradientBrush? _lcdBacklightBrush;
    private ID2D1LinearGradientBrush? _lcdShadeBrush;
    private ID2D1LinearGradientBrush? _lcdRimBrush;

    // ── 静态层烘焙（2026-12-08）──────────────────────────────────────
    //
    // 仪表里**不会随每帧变化**的部分（刻度线、千转标签字形及其辉光、扇形色带、
    // 液晶窗外框三渐变、RPM / x1000 / km/h / BOOST / ± 文案、指针根部红晕与轴心盘、
    // 增压刻度与"0"字形）一次性烘焙进一张位图，每帧只贴一次。
    //
    // 每帧仍然逐帧绘制的只剩四样：主指针针体、增压指针针体、时速数字、档位数字。
    //
    // 依据：微软 Direct2D 官方性能文档「Full scene caching using a color bitmap」——
    // 「渲染静态内容时，创建另一个全彩色位图……把静态内容渲染进去……然后切回原
    // 目标，把中间位图贴上去」。该文档同时要求「Reuse resources when possible」。
    //
    // 缓存键 = (spanRpm, redlineRpm, scale)：量程/红区变了要重画几何，缩放变了
    // 位图分辨率必须跟着变（位图不是矢量，放大后会糊）。
    private ID2D1BitmapRenderTarget? _staticLayerTarget;
    private ID2D1Bitmap? _staticLayer;
    private int _staticLayerWidth;
    private int _staticLayerHeight;

    /// <summary>
    /// 几何代际：<see cref="EnsureGeometry"/> 每真正重建一次就 +1。
    /// 静态层用「代际 + scale」做缓存键，**而不是直接用 redlineRpm 数值** ——
    /// 红区随驾驶持续微调，用数值做键会导致每帧重烘焙（实测崩溃）。
    /// 用代际键则与几何重建严格同频，抖动问题从根上消失。
    /// </summary>
    private int _geometryGeneration;
    private int _bakedGeneration = -1;
    private float _bakedScale;
    private bool _staticLayerValid;
    private bool _disposed;

    internal Nfs19Scene(IDWriteFactory? dwrite)
    {
        if (dwrite is null)
        {
            return;
        }

        // RPM / x1000 两行字号与行距按同一比例缩放，相对大小保持不变；
        // km/h 与主标签 RPM 同级同字号
        _captionFormat = CreateFormat(dwrite, 17.82f, FontWeight.Bold);
        _captionSmallFormat = CreateFormat(dwrite, 13.77f, FontWeight.Bold);
        _unitFormat = CreateFormat(dwrite, 17.82f, FontWeight.Bold);
        _boostCaptionFormat = CreateFormat(dwrite, 15f, FontWeight.Bold);
        _boostSignFormat = CreateFormat(dwrite, 28f, FontWeight.Bold);
    }

    private static string[] CreateSpeedTexts()
    {
        string[] texts = new string[1000];
        for (int i = 0; i < texts.Length; i++)
        {
            texts[i] = i.ToString("D3", CultureInfo.InvariantCulture);
        }

        return texts;
    }

    private static IDWriteTextFormat? CreateFormat(IDWriteFactory dwrite, float size, FontWeight weight)
    {
        // 原型文字统一居中、不换行；与 HudScene.CreateFormat 保持同一套参数顺序
        IDWriteTextFormat format = dwrite.CreateTextFormat("Microsoft YaHei UI", null, weight, FontStyle.Normal, FontStretch.Normal, size, "zh-CN");
        format.TextAlignment = TextAlignment.Center;
        format.ParagraphAlignment = ParagraphAlignment.Center;
        format.WordWrapping = WordWrapping.NoWrap;
        return format;
    }

    internal void Draw(
        ID2D1RenderTarget target,
        HudModuleLayout layout,
        in ForzaDataPacket packet,
        bool hasPacket,
        ShiftPointLearner learner,
        float maxRpm,
        bool hasBoost,
        int viewportX,
        int viewportY,
        int viewportWidth,
        int viewportHeight)
    {
        if (_disposed)
        {
            return;
        }

        float widthRatio = layout.WidthRatio > 0 ? (float)layout.WidthRatio : 0.3962f;
        float scale = Math.Clamp(widthRatio * viewportWidth / BaseWidth, 0.05f, 20f);
        float left = viewportX + (float)(layout.X * viewportWidth);
        float top = viewportY + (float)(layout.Y * viewportHeight);

        // 表盘量程抬到整千：盘面数字是整千读数，量程必须能被 1000 整除才对得齐。
        // 例：9500 转的车 → span=10000，画 0~10 且刻度均匀；不抬就会把最后一个数字挤出盘外。
        float spanRpm = ResolveTachoSpan(maxRpm);

        // 红区仍是「真实转速」，定位时除以 span 而不是 maxRpm。
        float redlineRpm = hasPacket ? ResolveRedline(learner, packet, maxRpm) : maxRpm * 0.75f;
        EnsureGeometry(target, spanRpm, redlineRpm);

        // 先按原型坐标整体平移（ContentShift），再统一缩放并落到布局位置。
        // 平移量是设计坐标，要和缩放一起乘，所以放在 Scale 之前。
        target.Transform = Matrix3x2.CreateTranslation(ContentShiftX, ContentShiftY)
            * Matrix3x2.CreateScale(scale)
            * Matrix3x2.CreateTranslation(left, top);

        // 指针比例按 span 算：真实转速 / 表盘量程（不是 / maxRpm，否则满表时指针冲过末端）
        float rpmRatio = hasPacket && spanRpm > 1f ? packet.CurrentEngineRpm / spanRpm : 0f;
        int speedKmh = hasPacket ? (int)Math.Round(packet.SpeedKmh) : 0;
        string gearText = hasPacket ? FormatGear(packet.GearNumber) : "N";

        Matrix3x2 world = target.Transform;

        // ── 静态层：刻度/字形辉光/色带/液晶窗外框/固定文案，烘焙一次反复贴 ──
        if (TryDrawStaticLayer(target, spanRpm, redlineRpm, scale, left, top))
        {
            // 贴完静态层，只画每帧会变的部分。
            target.Transform = Matrix3x2.CreateTranslation(MainOffsetX, 0f) * world;
            DrawDynamicMain(target, rpmRatio, speedKmh, gearText, hasPacket);

            target.Transform = Matrix3x2.CreateScale(BoostScale)
                * Matrix3x2.CreateTranslation(BoostTranslateX, BoostTranslateY)
                * world;
            DrawDynamicBoost(target, hasPacket ? packet.BoostBar : 0f, hasPacket && hasBoost);
        }
        else
        {
            // 烘焙路径会作废并释放画刷；退回路径必须重新从当前主 target 取画刷，
            // 不能复用 TryDrawStaticLayer 之前的局部引用。
            ID2D1SolidColorBrush tickBrush = GetBrush(target, TickColor);
            ID2D1SolidColorBrush redBrush = GetBrush(target, RedColor);
            ID2D1SolidColorBrush glyphBrush = GetBrush(target, GlyphColor);
            ID2D1SolidColorBrush captionBrush = GetBrush(target, CaptionColor);
            ID2D1SolidColorBrush unitBrush = GetBrush(target, UnitColor);

            // 烘焙不可用（首次构建失败等）时退回逐帧全量绘制，保证画面不缺东西。
            DrawMainDtr(target, spanRpm, redlineRpm, rpmRatio, speedKmh, gearText, hasPacket, tickBrush, redBrush, glyphBrush, captionBrush, unitBrush);
            DrawBoostGauge(target, hasPacket ? packet.BoostBar : 0f, hasPacket && hasBoost, tickBrush, redBrush, glyphBrush, captionBrush);
        }

        target.Transform = Matrix3x2.Identity;
    }

    /// <summary>
    /// 尝试绘制烘焙好的静态层。返回 false 表示烘焙不可用，调用方应退回逐帧全量绘制。
    /// <para>
    /// 静态层内容（全部与「当前转速 / 时速 / 档位」无关）：
    /// 扇形色带、主刻度线、千转标签字形及辉光、液晶窗外框三渐变、
    /// RPM / x1000 / km/h / BOOST / ± 固定文案、指针根部红晕与轴心黑盘、
    /// 增压刻度与增压表的"0"字形。
    /// </para>
    /// <para>
    /// **坐标系**：烘焙位图按「设计坐标 × scale」出图，原点对齐到布局位置。
    /// 贴图时先把 transform 复位到单位矩阵，再用目标矩形把位图放大回原尺寸，
    /// 这样位图与逐帧绘制在屏幕上完全重合。
    /// </para>
    /// </summary>
    private bool TryDrawStaticLayer(
        ID2D1RenderTarget target,
        float spanRpm,
        float redlineRpm,
        float scale,
        float left,
        float top)
    {
        try
        {
            if (!EnsureStaticLayer(target, spanRpm, redlineRpm, scale) || _staticLayer is null)
            {
                return false;
            }

            // 位图是按 scale 烘焙的（烘焙变换 = ContentShift × scale），
            // 因此位图像素坐标 q 与屏幕坐标的关系就是 q + (left, top)，**只平移、不再缩放**。
            RawRectF dest = new(0f, 0f, _staticLayerWidth, _staticLayerHeight);

            target.Transform = Matrix3x2.CreateTranslation(left, top);

            target.DrawBitmap(
                _staticLayer,
                dest,
                1f,
                BitmapInterpolationMode.Linear,
                null);

            target.Transform = Matrix3x2.Identity;
            return true;
        }
        catch (Exception ex) when (ex is COMException
            or SharpGenException
            or InvalidOperationException
            or IOException)
        {
            // 贴图失败（设备重建后目标失效等）一律退回逐帧绘制，保证画面不缺内容。
            _staticLayerValid = false;
            return false;
        }
    }

    /// <summary>
    /// 确保静态层位图存在且与当前 (spanRpm, redlineRpm, scale) 匹配；不匹配就重烘焙。
    /// </summary>
    private bool EnsureStaticLayer(ID2D1RenderTarget target, float spanRpm, float redlineRpm, float scale)
    {
        // 缓存键 = (几何代际, scale)。几何代际与 EnsureGeometry 严格同频，
        // 不会因为红区微调而每帧重烘焙；scale 变（改布局尺寸）则必须重烘焙，
        // 因为位图不是矢量，按错的 scale 出图放大后会糊。
        if (_staticLayerValid
            && _bakedGeneration == _geometryGeneration
            && Math.Abs(_bakedScale - scale) < 0.0001f
            && _staticLayer is not null)
        {
            return true;
        }

        // 位图尺寸 = 设计尺寸 × scale（至少 1px）。设计坐标内容范围为 BaseWidth×BaseHeight。
        int width = Math.Max(1, (int)Math.Ceiling(BaseWidth * scale));
        int height = Math.Max(1, (int)Math.Ceiling(BaseHeight * scale));

        // 尺寸变了必须重建 target（D2D 的 compatible target 尺寸固定）。
        if (_staticLayerTarget is null || _staticLayerWidth != width || _staticLayerHeight != height)
        {
            ReleaseStaticLayer();
            try
            {
                _staticLayerTarget = target.CreateCompatibleRenderTarget(
                    null,
                    new SizeI(width, height),
                    null,
                    CompatibleRenderTargetOptions.None);
            }
            catch (Exception ex) when (ex is COMException
            or SharpGenException
            or InvalidOperationException
            or IOException)
            {
                ReleaseStaticLayer();
                return false;
            }

            _staticLayerWidth = width;
            _staticLayerHeight = height;
        }

        if (_staticLayerTarget is null)
        {
            return false;
        }

        try
        {
            // ⚠️ 烘焙前作废**全部**画刷（含渐变）：画刷与创建它的 target 绑定，
            // 不先清掉就会把主 target 的画刷拿去给烘焙 target 用（反之亦然），
            // 这是 2026-12-08 进程自动退出的直接原因。
            InvalidateAllBrushes();

            ID2D1BitmapRenderTarget bake = _staticLayerTarget;
            bake.BeginDraw();
            bake.Clear(new Color4(0f, 0f, 0f, 0f));

            // 与 Draw() 同构的世界变换，只是把布局位移换成位图原点。
            bake.Transform = Matrix3x2.CreateTranslation(ContentShiftX, ContentShiftY)
                * Matrix3x2.CreateScale(scale);

            BakeStaticContent(bake, spanRpm, redlineRpm, scale);

            bake.Transform = Matrix3x2.Identity;
            bake.EndDraw();

            // 位图与 target 是一体的；换新位图前不要单独 Dispose 旧位图
            // （旧位图属于同一个 bake target，由 ReleaseStaticLayer 统一回收）。
            _staticLayer = bake.Bitmap;
            _bakedGeneration = _geometryGeneration;
            _bakedScale = scale;
            _staticLayerValid = true;

            return true;
        }
        catch (Exception ex) when (ex is COMException
            or SharpGenException
            or InvalidOperationException
            or IOException)
        {
            // 任一环节失败都退回逐帧绘制，绝不让异常冒到渲染循环外。
            _staticLayerValid = false;
            return false;
        }
        finally
        {
            // 烘焙结束，主 target 下一帧要用它自己的画刷，全部作废让它重建。
            InvalidateAllBrushes();
        }
    }

    /// <summary>把不随每帧变化的内容画进烘焙 target。</summary>
    private void BakeStaticContent(
        ID2D1RenderTarget bake,
        float spanRpm,
        float redlineRpm,
        float scale)
    {
        ID2D1SolidColorBrush tickBrush = GetBrush(bake, TickColor);
        ID2D1SolidColorBrush redBrush = GetBrush(bake, RedColor);
        ID2D1SolidColorBrush glyphBrush = GetBrush(bake, GlyphColor);
        ID2D1SolidColorBrush captionBrush = GetBrush(bake, CaptionColor);
        ID2D1SolidColorBrush unitBrush = GetBrush(bake, UnitColor);

        Matrix3x2 world = bake.Transform;

        // ── 主表静态部分 ──
        bake.Transform = Matrix3x2.CreateTranslation(MainOffsetX, 0f) * world;

        if (_mainBandBlue is not null)
        {
            bake.FillGeometry(_mainBandBlue, GetBrush(bake, BandBlueColor));
        }

        if (_mainBandRed is not null)
        {
            bake.FillGeometry(_mainBandRed, GetBrush(bake, BandRedColor));
        }

        DrawMainTicks(bake, spanRpm, redlineRpm, tickBrush, redBrush);
        DrawDialLabels(bake, spanRpm, redlineRpm, glyphBrush, redBrush);

        // 指针根部红晕 + 轴心黑盘（静态，画在针体下面）
        bake.FillEllipse(new Ellipse(new Vector2(CenterX, CenterY), 42f, 42f), GetNeedleHaloBrush(bake));
        bake.FillEllipse(
            new Ellipse(new Vector2(CenterX, CenterY), 19f, 19f),
            GetBrush(bake, new Color4(8f / 255f, 9f / 255f, 9f / 255f, 1f)));

        DrawLcdWindow(bake);

        DrawTextBlock(bake, "RPM", _captionFormat, captionBrush, CenterX, 142f, 163.8f, 24.57f);
        DrawTextBlock(bake, "x1000", _captionSmallFormat, captionBrush, CenterX, 160.68f, 112.32f, 21.06f);
        DrawTextBlock(bake, "km/h", _unitFormat, unitBrush, CenterX, 406.65f, 155.9f, 26.7f);

        // ── 增压表静态部分 ──
        bake.Transform = Matrix3x2.CreateScale(BoostScale)
            * Matrix3x2.CreateTranslation(BoostTranslateX, BoostTranslateY)
            * world;

        if (_boostBandBlue is not null)
        {
            bake.FillGeometry(_boostBandBlue, GetBrush(bake, BandBlueColor));
        }

        if (_boostBandRed is not null)
        {
            bake.FillGeometry(_boostBandRed, GetBrush(bake, BandRedColor));
        }

        DrawBoostTicks(bake, tickBrush, redBrush);

        ID2D1PathGeometry? zero = _glyphs.DialGlyph(bake, '0');
        if (zero is not null)
        {
            Vector2 p = PointOnCircle(BoostCenterX, BoostCenterY, BoostLabelRadius, 0f);
            Matrix3x2 inner = bake.Transform;
            bake.Transform = Matrix3x2.CreateScale(BoostZeroScale)
                * Matrix3x2.CreateTranslation(p.X - (GlyphBoxWidth * 0.5f * BoostZeroScale), p.Y - (GlyphBaseline * BoostZeroScale))
                * inner;
            DrawStroke(bake, zero, glyphBrush, 4.4f);
            bake.Transform = inner;
        }

        DrawTextBlock(bake, "−", _boostSignFormat, captionBrush, 98.3f, 298f, 40f, 34f);
        DrawTextBlock(bake, "+", _boostSignFormat, captionBrush, 157.7f, 298f, 40f, 34f);

        bake.FillEllipse(
            new Ellipse(new Vector2(BoostCenterX, BoostCenterY), 9f, 9f),
            GetBrush(bake, new Color4(8f / 255f, 9f / 255f, 9f / 255f, 1f)));
        bake.FillEllipse(new Ellipse(new Vector2(BoostCenterX, BoostCenterY), 20f, 20f), GetBoostNeedleHaloBrush(bake));

        DrawTextBlock(bake, "BOOST", _boostCaptionFormat, captionBrush, BoostCenterX, 330f, 120f, 20f);

        bake.Transform = world;
    }

    /// <summary>主表每帧变化的部分：只有指针针体。</summary>
    private void DrawDynamicMain(
        ID2D1RenderTarget target,
        float rpmRatio,
        int speedKmh,
        string gearText,
        bool hasData)
    {
        DrawNeedleBody(target, rpmRatio);
        DrawSpeedDigits(target, speedKmh, hasData);
        DrawGearDigits(target, gearText, hasData);
    }

    /// <summary>增压表每帧变化的部分：只有指针针体。</summary>
    private void DrawDynamicBoost(ID2D1RenderTarget target, float boostBar, bool hasBoost)
    {
        DrawBoostNeedleBody(target, boostBar, hasBoost);
    }

    private void ReleaseStaticLayer()
    {
        // 注意顺序与容错：_staticLayer 来自 _staticLayerTarget.Bitmap，
        // 二者生命周期绑在一起。先释放位图再释放 target；两个都置空防止重复释放。
        // （Vortice 的 Bitmap 是 RCW，Dispose 多次通常无害，但这里显式置空更稳。）
        try
        {
            _staticLayer?.Dispose();
        }
        catch (Exception ex) when (ex is COMException
            or InvalidOperationException
            or IOException)
        {
            // 位图可能已随 target 失效，忽略即可。
        }

        _staticLayer = null;

        try
        {
            _staticLayerTarget?.Dispose();
        }
        catch (Exception ex) when (ex is COMException
            or InvalidOperationException
            or IOException)
        {
        }

        _staticLayerTarget = null;
        _staticLayerValid = false;
        _staticLayerWidth = 0;
        _staticLayerHeight = 0;
        _bakedGeneration = -1;
    }
    /// <summary>档位文案：-1→R、0→N、1..10 原样、11 是换挡瞬间，保持上一帧。</summary>
    private string FormatGear(int gear)
        => _gearFormatter.Format(gear);

    private void DrawMainDtr(
        ID2D1RenderTarget target,
        float spanRpm,
        float redlineRpm,
        float rpmRatio,
        int speedKmh,
        string gearText,
        bool hasData,
        ID2D1SolidColorBrush tickBrush,
        ID2D1SolidColorBrush redBrush,
        ID2D1SolidColorBrush glyphBrush,
        ID2D1SolidColorBrush captionBrush,
        ID2D1SolidColorBrush unitBrush)
    {
        Matrix3x2 outer = target.Transform;
        target.Transform = Matrix3x2.CreateTranslation(MainOffsetX, 0f) * outer;

        if (_mainBandBlue is not null)
        {
            target.FillGeometry(_mainBandBlue, GetBrush(target, BandBlueColor));
        }

        if (_mainBandRed is not null)
        {
            target.FillGeometry(_mainBandRed, GetBrush(target, BandRedColor));
        }

        DrawMainTicks(target, spanRpm, redlineRpm, tickBrush, redBrush);

        DrawDialLabels(target, spanRpm, redlineRpm, glyphBrush, redBrush);

        DrawNeedleBody(target, rpmRatio);

        DrawLcdWindow(target);
        DrawSpeedDigits(target, speedKmh, hasData);
        DrawGearDigits(target, gearText, hasData);

        // 两行以组心 162.775 为轴等比缩放，组心位置不变；km/h 与 RPM 同字号，
        // 块高按字号同步放大并保持块心 420 不动
        DrawTextBlock(target, "RPM", _captionFormat, captionBrush, CenterX, 142f, 163.8f, 24.57f);
        DrawTextBlock(target, "x1000", _captionSmallFormat, captionBrush, CenterX, 160.68f, 112.32f, 21.06f);
        DrawTextBlock(target, "km/h", _unitFormat, unitBrush, CenterX, 406.65f, 155.9f, 26.7f);

        target.Transform = outer;
    }

    /// <summary>
    /// 主表指针：原型是三条路径（外发光宽描边 + 热渐变主体 + 亮芯），绕 (236,237) 旋转。
    /// 渐变是 userSpaceOnUse 竖直方向，因此旋转前先把渐变轴建在指针的竖直位置上。
    /// 红晕与轴心黑盘已移入静态层烘焙，这里只画针体本身。
    /// </summary>
    private void DrawNeedleBody(ID2D1RenderTarget target, float ratio)
    {
        float angle = AngleStart + (Math.Clamp(ratio, 0f, 1f) * AngleSweep);

        Matrix3x2 parent = target.Transform;
        target.Transform = Matrix3x2.CreateRotation(angle * MathF.PI / 180f, new Vector2(CenterX, CenterY)) * parent;

        ID2D1LinearGradientBrush bodyBrush = GetNeedleBodyBrush(target);
        ID2D1PathGeometry body = BuildNeedleBody(target);

        // 指针本身够粗，宽描边不会糊；适度加一层贴边柔光即可（22/14 那种会成光带）。
        float bodyOpacity = bodyBrush.Opacity;
        try
        {
            bodyBrush.Opacity = bodyOpacity * 0.14f;
            DrawStroke(target, body, bodyBrush, 13f);
            bodyBrush.Opacity = bodyOpacity * 0.22f;
            DrawStroke(target, body, bodyBrush, 8f);
        }
        finally
        {
            bodyBrush.Opacity = bodyOpacity;
        }

        target.FillGeometry(body, bodyBrush);

        ID2D1LinearGradientBrush coreBrush = GetNeedleCoreBrush(target);
        target.FillGeometry(BuildNeedleCore(target), coreBrush);

        target.Transform = parent;
    }

    /// <summary>指针根部红晕 radial（3 stops，半径 42）。固定几何，建一次即可。</summary>
    private ID2D1RadialGradientBrush GetNeedleHaloBrush(ID2D1RenderTarget target)
    {
        if (_needleHaloBrush is not null)
        {
            return _needleHaloBrush;
        }

        using ID2D1GradientStopCollection haloStops = target.CreateGradientStopCollection(
        [
            new GradientStop { Position = 0f, Color = new Color4(1f, 0x53 / 255f, 0x34 / 255f, 0.54f) },
            new GradientStop { Position = 0.45f, Color = new Color4(1f, 0x39 / 255f, 0x2B / 255f, 0.27f) },
            new GradientStop { Position = 1f, Color = new Color4(1f, 0x30 / 255f, 0x28 / 255f, 0f) },
        ]);

        _needleHaloBrush = target.CreateRadialGradientBrush(
            new RadialGradientBrushProperties
            {
                Center = new Vector2(CenterX, CenterY),
                GradientOriginOffset = Vector2.Zero,
                RadiusX = 42f,
                RadiusY = 42f,
            },
            haloStops);

        return _needleHaloBrush;
    }

    /// <summary>指针主体 linear（5 stops，竖直轴）。固定轴，建一次即可。</summary>
    private ID2D1LinearGradientBrush GetNeedleBodyBrush(ID2D1RenderTarget target)
    {
        if (_needleBodyBrush is not null)
        {
            return _needleBodyBrush;
        }

        using ID2D1GradientStopCollection bodyStops = target.CreateGradientStopCollection(
        [
            new GradientStop { Position = 0f, Color = new Color4(1f, 0x4A / 255f, 0x4A / 255f, 0.60f) },
            new GradientStop { Position = 0.45f, Color = new Color4(1f, 0x52 / 255f, 0x45 / 255f, 1f) },
            new GradientStop { Position = 0.80f, Color = new Color4(1f, 0x6A / 255f, 0x48 / 255f, 1f) },
            new GradientStop { Position = 0.88f, Color = new Color4(1f, 0x7F / 255f, 0x52 / 255f, 1f) },
            new GradientStop { Position = 1f, Color = new Color4(0xCF / 255f, 0x3A / 255f, 0x33 / 255f, 0.90f) },
        ]);

        _needleBodyBrush = target.CreateLinearGradientBrush(
            new LinearGradientBrushProperties
            {
                StartPoint = new Vector2(CenterX, NeedleTipY),
                EndPoint = new Vector2(CenterX, NeedleTailY),
            },
            bodyStops);

        return _needleBodyBrush;
    }

    /// <summary>
    /// 针芯 linear（与针体同一组颜色，透明度固定 0.5）。
    /// 不能与针体共用一个画刷对象 —— 两者 Opacity 不同，共用会互相踩。
    /// </summary>
    private ID2D1LinearGradientBrush GetNeedleCoreBrush(ID2D1RenderTarget target)
    {
        if (_needleCoreBrush is not null)
        {
            return _needleCoreBrush;
        }

        using ID2D1GradientStopCollection coreStops = target.CreateGradientStopCollection(
        [
            new GradientStop { Position = 0f, Color = new Color4(1f, 0x4A / 255f, 0x4A / 255f, 0.60f) },
            new GradientStop { Position = 0.45f, Color = new Color4(1f, 0x52 / 255f, 0x45 / 255f, 1f) },
            new GradientStop { Position = 0.80f, Color = new Color4(1f, 0x6A / 255f, 0x48 / 255f, 1f) },
            new GradientStop { Position = 0.88f, Color = new Color4(1f, 0x7F / 255f, 0x52 / 255f, 1f) },
            new GradientStop { Position = 1f, Color = new Color4(0xCF / 255f, 0x3A / 255f, 0x33 / 255f, 0.90f) },
        ]);

        _needleCoreBrush = target.CreateLinearGradientBrush(
            new LinearGradientBrushProperties
            {
                StartPoint = new Vector2(CenterX, NeedleTipY),
                EndPoint = new Vector2(CenterX, NeedleTailY),
            },
            coreStops);
        _needleCoreBrush.Opacity = 0.5f;

        return _needleCoreBrush;
    }

    private ID2D1PathGeometry BuildNeedleBody(ID2D1RenderTarget target)
    {
        if (_needleBody is not null)
        {
            return _needleBody;
        }

        ID2D1PathGeometry geometry = target.Factory.CreatePathGeometry();
        using (ID2D1GeometrySink sink = geometry.Open())
        {
            sink.BeginFigure(new Vector2(231.52f, 271f), FigureBegin.Filled);
            sink.AddLine(new Vector2(233.76f, 76f));
            sink.AddLine(new Vector2(236f, 59f));
            sink.AddLine(new Vector2(238.24f, 76f));
            sink.AddLine(new Vector2(240.48f, 271f));
            sink.EndFigure(FigureEnd.Closed);
            sink.Close();
        }

        _needleBody = geometry;
        return geometry;
    }

    private ID2D1PathGeometry BuildNeedleCore(ID2D1RenderTarget target)
    {
        if (_needleCore is not null)
        {
            return _needleCore;
        }

        ID2D1PathGeometry geometry = target.Factory.CreatePathGeometry();
        using (ID2D1GeometrySink sink = geometry.Open())
        {
            sink.BeginFigure(new Vector2(234.88f, 268f), FigureBegin.Filled);
            sink.AddLine(new Vector2(236f, 66f));
            sink.AddLine(new Vector2(237.12f, 268f));
            sink.EndFigure(FigureEnd.Closed);
            sink.Close();
        }

        _needleCore = geometry;
        return geometry;
    }

    private void DrawBoostGauge(
        ID2D1RenderTarget target,
        float boostBar,
        bool hasBoost,
        ID2D1SolidColorBrush tickBrush,
        ID2D1SolidColorBrush redBrush,
        ID2D1SolidColorBrush glyphBrush,
        ID2D1SolidColorBrush captionBrush)
    {
        Matrix3x2 outer = target.Transform;
        target.Transform = Matrix3x2.CreateScale(BoostScale)
            * Matrix3x2.CreateTranslation(BoostTranslateX, BoostTranslateY)
            * outer;

        if (_boostBandBlue is not null)
        {
            target.FillGeometry(_boostBandBlue, GetBrush(target, BandBlueColor));
        }

        if (_boostBandRed is not null)
        {
            target.FillGeometry(_boostBandRed, GetBrush(target, BandRedColor));
        }

        DrawBoostTicks(target, tickBrush, redBrush);

        // 唯一的 0 字形，复用刻度字形并按原型缩放
        ID2D1PathGeometry? zero = _glyphs.DialGlyph(target, '0');
        if (zero is not null)
        {
            Vector2 p = PointOnCircle(BoostCenterX, BoostCenterY, BoostLabelRadius, 0f);
            Matrix3x2 inner = target.Transform;
            target.Transform = Matrix3x2.CreateScale(BoostZeroScale)
                * Matrix3x2.CreateTranslation(p.X - (GlyphBoxWidth * 0.5f * BoostZeroScale), p.Y - (GlyphBaseline * BoostZeroScale))
                * inner;
            DrawStroke(target, zero, glyphBrush, 4.4f);
            target.Transform = inner;
        }

        DrawTextBlock(target, "−", _boostSignFormat, captionBrush, 98.3f, 298f, 40f, 34f);
        DrawTextBlock(target, "+", _boostSignFormat, captionBrush, 157.7f, 298f, 40f, 34f);

        // 轴心黑盘先画，指针再从它上面穿过
        target.FillEllipse(
            new Ellipse(new Vector2(BoostCenterX, BoostCenterY), 9f, 9f),
            GetBrush(target, new Color4(8f / 255f, 9f / 255f, 9f / 255f, 1f)));

        DrawBoostNeedleBody(target, boostBar, hasBoost);

        DrawTextBlock(target, "BOOST", _boostCaptionFormat, captionBrush, BoostCenterX, 330f, 120f, 20f);

        target.Transform = outer;
    }

    /// <summary>
    /// 增压表指针：0 点为正上方的“0”字形，左半区 0→-2.0、右半区 0→+2.0，各占 120°。
    /// 不夹取量程——超过 ±2.0 允许指针继续外摆（高级涡轮车才可能爆表）。
    /// 红晕已移入静态层烘焙，这里只画针体本身。
    /// </summary>
    private void DrawBoostNeedleBody(ID2D1RenderTarget target, float boostBar, bool hasBoost)
    {
        // 无增压车辆：指针稳定停在正上方 0，不跟随漂移的原始值
        float value = hasBoost ? boostBar / BoostFullScaleBar : 0f;
        float angle = value * BoostAngle;

        ID2D1PathGeometry? body = BuildBoostNeedleBody(target);
        ID2D1PathGeometry? core = BuildBoostNeedleCore(target);
        if (body is null || core is null)
        {
            return;
        }

        Matrix3x2 parent = target.Transform;
        target.Transform = Matrix3x2.CreateRotation(angle * MathF.PI / 180f, new Vector2(BoostCenterX, BoostCenterY)) * parent;

        ID2D1LinearGradientBrush brush = GetBoostNeedleBrush(target);

        // 原型 boostGlow：模糊 1.9 的红光，用两层宽描边近似
        float baseOpacity = brush.Opacity;
        try
        {
            brush.Opacity = baseOpacity * 0.12f;
            DrawStroke(target, body, brush, 6f);
            brush.Opacity = baseOpacity * 0.20f;
            DrawStroke(target, body, brush, 4f);
        }
        finally
        {
            brush.Opacity = baseOpacity;
        }

        target.FillGeometry(body, brush);
        brush.Opacity = 0.55f;
        target.FillGeometry(core, brush);
        brush.Opacity = baseOpacity;

        target.Transform = parent;
    }

    /// <summary>增压根部红晕 radial（3 stops，半径 20）。固定几何，建一次即可。</summary>
    private ID2D1RadialGradientBrush GetBoostNeedleHaloBrush(ID2D1RenderTarget target)
    {
        if (_boostNeedleHaloBrush is not null)
        {
            return _boostNeedleHaloBrush;
        }

        using ID2D1GradientStopCollection haloStops = target.CreateGradientStopCollection(
        [
            new GradientStop { Position = 0f, Color = new Color4(1f, 0x53 / 255f, 0x34 / 255f, 0.54f) },
            new GradientStop { Position = 0.45f, Color = new Color4(1f, 0x39 / 255f, 0x2B / 255f, 0.27f) },
            new GradientStop { Position = 1f, Color = new Color4(1f, 0x30 / 255f, 0x28 / 255f, 0f) },
        ]);

        _boostNeedleHaloBrush = target.CreateRadialGradientBrush(
            new RadialGradientBrushProperties
            {
                Center = new Vector2(BoostCenterX, BoostCenterY),
                GradientOriginOffset = Vector2.Zero,
                RadiusX = 20f,
                RadiusY = 20f,
            },
            haloStops);

        return _boostNeedleHaloBrush;
    }

    /// <summary>增压针体 linear（4 stops，竖直轴）。固定轴，建一次即可。</summary>
    private ID2D1LinearGradientBrush GetBoostNeedleBrush(ID2D1RenderTarget target)
    {
        if (_boostNeedleBrush is not null)
        {
            return _boostNeedleBrush;
        }

        using ID2D1GradientStopCollection stops = target.CreateGradientStopCollection(
        [
            new GradientStop { Position = 0f, Color = new Color4(1f, 0x4A / 255f, 0x4A / 255f, 0.60f) },
            new GradientStop { Position = 0.45f, Color = new Color4(1f, 0x52 / 255f, 0x45 / 255f, 1f) },
            new GradientStop { Position = 0.80f, Color = new Color4(1f, 0x6A / 255f, 0x48 / 255f, 1f) },
            new GradientStop { Position = 1f, Color = new Color4(0xCF / 255f, 0x3A / 255f, 0x33 / 255f, 0.90f) },
        ]);

        _boostNeedleBrush = target.CreateLinearGradientBrush(
            new LinearGradientBrushProperties
            {
                StartPoint = new Vector2(BoostCenterX, 239.6f),
                EndPoint = new Vector2(BoostCenterX, 309f),
            },
            stops);

        return _boostNeedleBrush;
    }

    private ID2D1PathGeometry BuildBoostNeedleBody(ID2D1RenderTarget target)
    {
        if (_boostNeedleBody is not null)
        {
            return _boostNeedleBody;
        }

        ID2D1PathGeometry geometry = target.Factory.CreatePathGeometry();
        using (ID2D1GeometrySink sink = geometry.Open())
        {
            sink.BeginFigure(new Vector2(125.45f, 309f), FigureBegin.Filled);
            sink.AddLine(new Vector2(127.2f, 245f));
            sink.AddLine(new Vector2(128f, 239.6f));
            sink.AddLine(new Vector2(128.8f, 245f));
            sink.AddLine(new Vector2(130.55f, 309f));
            sink.EndFigure(FigureEnd.Closed);
            sink.Close();
        }

        _boostNeedleBody = geometry;
        return geometry;
    }

    private ID2D1PathGeometry BuildBoostNeedleCore(ID2D1RenderTarget target)
    {
        if (_boostNeedleCore is not null)
        {
            return _boostNeedleCore;
        }

        ID2D1PathGeometry geometry = target.Factory.CreatePathGeometry();
        using (ID2D1GeometrySink sink = geometry.Open())
        {
            sink.BeginFigure(new Vector2(127.4f, 307.8f), FigureBegin.Filled);
            sink.AddLine(new Vector2(128f, 241.8f));
            sink.AddLine(new Vector2(128.6f, 307.8f));
            sink.EndFigure(FigureEnd.Closed);
            sink.Close();
        }

        _boostNeedleCore = geometry;
        return geometry;
    }

    /// <summary>
    /// 主表刻度按转速值定位：大刻度每 1000 转、小刻度每 500 转，与标签一一对应。
    /// 不能用"等分格数"的思路——量程不是 1000 的整数倍时（如 11000），等分会让刻度与
    /// 千转整数错位，标签也就对不上。这里直接按 RPM 步进，量程多少都自动对齐。
    /// </summary>
    private static void DrawMainTicks(
        ID2D1RenderTarget target,
        float spanRpm,
        float redlineRpm,
        ID2D1SolidColorBrush normalBrush,
        ID2D1SolidColorBrush redBrush)
    {
        const float MinorStepRpm = 500f;

        // spanRpm 已经是整千（见 ResolveTachoSpan），所以格数直接除即可、无需取整技巧。
        int steps = (int)Math.Round(spanRpm / MinorStepRpm);

        for (int step = 0; step <= steps; step++)
        {
            float value = step * MinorStepRpm;
            float angle = AngleStart + (value / spanRpm * AngleSweep);
            bool major = step % 2 == 0;
            bool red = value >= redlineRpm;

            Vector2 a = PointOnCircle(CenterX, CenterY, TickOuter, angle);
            Vector2 b = PointOnCircle(CenterX, CenterY, major ? TickMajor : TickMinor, angle);

            ID2D1SolidColorBrush brush = red ? redBrush : normalBrush;
            float width = major ? 3.4f : 2.0f;
            DrawLineGlow(target, a, b, brush, width, red ? 1.6f : 1.4f, red ? 0.55f : 0.45f);
        }
    }

    /// <summary>
    /// 刻度线的辉光近似：紧贴实体线叠一层很淡的窄边，再画实体线。
    /// 注意不能用大幅加宽——刻度只有 2~3.4px 宽，宽描边会变成"变粗发虚"，
    /// 加上圆头笔帽还会在每根刻度两端鼓出圆球，整圈看起来糊成一团。
    /// 这里只用两层很窄的外扩（总共约 +1.2px），视觉上是"边缘微微发亮"。
    /// </summary>
    private static void DrawLineGlow(
        ID2D1RenderTarget target,
        Vector2 a,
        Vector2 b,
        ID2D1SolidColorBrush brush,
        float width,
        float glowWidth,
        float glowAlpha)
    {
        float originalOpacity = brush.Opacity;
        try
        {
            brush.Opacity = originalOpacity * glowAlpha * 0.45f;
            target.DrawLine(a, b, brush, width + glowWidth);

            brush.Opacity = originalOpacity * glowAlpha * 0.75f;
            target.DrawLine(a, b, brush, width + (glowWidth * 0.45f));

            brush.Opacity = originalOpacity;
            target.DrawLine(a, b, brush, width);
        }
        finally
        {
            brush.Opacity = originalOpacity;
        }
    }

    private static void DrawBoostTicks(ID2D1RenderTarget target, ID2D1SolidColorBrush tickBrush, ID2D1SolidColorBrush redBrush)
    {
        const int steps = 16;
        const int majorEvery = 4;

        for (int i = 0; i <= steps; i++)
        {
            float angle = -BoostAngle + (i / (float)steps * BoostAngle * 2f);
            bool major = i % majorEvery == 0;
            Vector2 a = PointOnCircle(BoostCenterX, BoostCenterY, BoostRadius, angle);
            Vector2 b = PointOnCircle(BoostCenterX, BoostCenterY, major ? BoostTickMajor : BoostTickMinor, angle);
            // 两端两格按原型标红
            bool red = i <= 1 || i >= steps - 1;

            ID2D1SolidColorBrush brush = red ? redBrush : tickBrush;
            float width = major ? 3.9f : 3.0f;
            DrawLineGlow(target, a, b, brush, width, 1.3f, red ? 0.55f : 0.45f);
        }
    }

    private void DrawDialLabels(
        ID2D1RenderTarget target,
        float spanRpm,
        float redlineRpm,
        ID2D1SolidColorBrush glyphBrush,
        ID2D1SolidColorBrush redBrush)
    {
        // 标签是千转整数（0、1、2…10、11），配合盘面中央的 x1000 读作"×1000 转"。
        //
        // spanRpm 已由 ResolveTachoSpan 抬到整千（9500 → 10000），所以：
        //   - 格数 = spanRpm / 1000，整数除法，天然不会有「凭空多一格」或「漏掉末位」；
        //   - 角度 = value / spanRpm，标签与刻度严格对齐。
        // 这正是其余 9 款仪表的做法（RingScene.ResolveTachoSpan 等），之前两次改错
        // 都是因为只调了取整方式、却没有把量程一起抬到整千。
        int thousands = (int)Math.Round(Math.Max(spanRpm, 1000f) / 1000f);

        for (int step = 0; step <= thousands; step++)
        {
            float value = step * 1000f;
            float angle = AngleStart + (value / spanRpm * AngleSweep);
            bool red = value >= redlineRpm;

            string label = step.ToString(CultureInfo.InvariantCulture);

            Vector2 p = PointOnCircle(CenterX, CenterY, LabelRadius, angle);
            float textWidth = label.Length * GlyphBoxWidth;
            float originX = p.X - (textWidth * GlyphScaleX * 0.49f);
            float originY = p.Y - GlyphBaseline;

            ID2D1SolidColorBrush brush = red ? redBrush : glyphBrush;
            Matrix3x2 inner = target.Transform;
            target.Transform = Matrix3x2.CreateScale(GlyphScaleX, GlyphScaleY) * Matrix3x2.CreateTranslation(originX, originY) * inner;

            for (int c = 0; c < label.Length; c++)
            {
                ID2D1PathGeometry? glyph = _glyphs.DialGlyph(target, label[c]);
                if (glyph is null)
                {
                    continue;
                }

                Matrix3x2 glyphInner = target.Transform;
                target.Transform = Matrix3x2.CreateTranslation(c * GlyphAdvance, 0f) * glyphInner;
                DrawStrokeGlow(target, glyph, brush, 4.4f, 1.6f, 0.42f, layers: 2);
                target.Transform = glyphInner;
            }

            target.Transform = inner;
        }
    }

    /// <summary>
    /// 背光液晶窗：原型是左右对称的横向渐变（两端亮、中间偏暗），
    /// 再叠一层左上亮、右下暗的斜向高光（lcdShade）。
    /// 另按 blueGlow 用一圈外扩描边模拟窗体的发光边缘。
    /// </summary>
    private void DrawLcdWindow(ID2D1RenderTarget target)
    {
        RoundedRectangle rect = new(new System.Drawing.RectangleF(LcdX, LcdY, LcdWidth, LcdHeight), LcdRadius, LcdRadius);

        // 三组渐变（背光 / 斜向高光 / 顶部反光）全部是固定矩形上的固定轴，
        // 建一次即可 —— 由下面的 Get*Brush 惰性方法提供缓存。
        target.FillRoundedRectangle(rect, GetLcdBacklightBrush(target));

        // 斜向高光（原型 lcdShade）：左上白、右下暗蓝，沿对角线过渡。
        // 夜晚观感偏平，因此把高光与暗侧都加重了一档。
        target.FillRoundedRectangle(rect, GetLcdShadeBrush(target));

        // 顶部一道细高光，模拟玻璃反光（夜晚尤其明显）
        target.FillRoundedRectangle(
            new RoundedRectangle(new System.Drawing.RectangleF(LcdX + 3f, LcdY + 2f, LcdWidth - 6f, 12f), 3f, 3f),
            GetLcdRimBrush(target));
    }

    /// <summary>液晶窗背光：左右对称横向渐变（两端亮、中间偏暗）。</summary>
    private ID2D1LinearGradientBrush GetLcdBacklightBrush(ID2D1RenderTarget target)
    {
        if (_lcdBacklightBrush is not null)
        {
            return _lcdBacklightBrush;
        }

        using ID2D1GradientStopCollection stops = target.CreateGradientStopCollection(
        [
            new GradientStop { Position = 0f, Color = new Color4(0xB8 / 255f, 0xF0 / 255f, 1f, 1f) },
            new GradientStop { Position = 0.08f, Color = new Color4(0x85 / 255f, 0xC9 / 255f, 0xE8 / 255f, 1f) },
            new GradientStop { Position = 0.30f, Color = new Color4(0x69 / 255f, 0xA9 / 255f, 0xCE / 255f, 1f) },
            new GradientStop { Position = 0.70f, Color = new Color4(0x6C / 255f, 0xAD / 255f, 0xD0 / 255f, 1f) },
            new GradientStop { Position = 0.93f, Color = new Color4(0x8B / 255f, 0xD0 / 255f, 0xEC / 255f, 1f) },
            new GradientStop { Position = 1f, Color = new Color4(0xB8 / 255f, 0xF0 / 255f, 1f, 1f) },
        ]);

        _lcdBacklightBrush = target.CreateLinearGradientBrush(
            new LinearGradientBrushProperties
            {
                StartPoint = new Vector2(LcdX, LcdY),
                EndPoint = new Vector2(LcdX + LcdWidth, LcdY),
            },
            stops);

        return _lcdBacklightBrush;
    }

    /// <summary>液晶窗斜向高光：左上白、右下暗蓝，沿对角线过渡。</summary>
    private ID2D1LinearGradientBrush GetLcdShadeBrush(ID2D1RenderTarget target)
    {
        if (_lcdShadeBrush is not null)
        {
            return _lcdShadeBrush;
        }

        using ID2D1GradientStopCollection stops = target.CreateGradientStopCollection(
        [
            new GradientStop { Position = 0f, Color = new Color4(1f, 1f, 1f, 0.42f) },
            new GradientStop { Position = 0.18f, Color = new Color4(1f, 1f, 1f, 0.20f) },
            new GradientStop { Position = 0.45f, Color = new Color4(1f, 1f, 1f, 0.06f) },
            new GradientStop { Position = 0.62f, Color = new Color4(1f, 1f, 1f, 0.10f) },
            new GradientStop { Position = 1f, Color = new Color4(0x11 / 255f, 0x2E / 255f, 0x48 / 255f, 0.30f) },
        ]);

        _lcdShadeBrush = target.CreateLinearGradientBrush(
            new LinearGradientBrushProperties
            {
                StartPoint = new Vector2(LcdX, LcdY),
                EndPoint = new Vector2(LcdX + LcdWidth, LcdY + LcdHeight),
            },
            stops);

        return _lcdShadeBrush;
    }

    /// <summary>液晶窗顶部细高光（玻璃反光）。</summary>
    private ID2D1LinearGradientBrush GetLcdRimBrush(ID2D1RenderTarget target)
    {
        if (_lcdRimBrush is not null)
        {
            return _lcdRimBrush;
        }

        using ID2D1GradientStopCollection stops = target.CreateGradientStopCollection(
        [
            new GradientStop { Position = 0f, Color = new Color4(1f, 1f, 1f, 0.55f) },
            new GradientStop { Position = 1f, Color = new Color4(1f, 1f, 1f, 0f) },
        ]);

        _lcdRimBrush = target.CreateLinearGradientBrush(
            new LinearGradientBrushProperties
            {
                StartPoint = new Vector2(LcdX, LcdY + 2f),
                EndPoint = new Vector2(LcdX, LcdY + 14f),
            },
            stops);

        return _lcdRimBrush;
    }

    private void DrawSpeedDigits(ID2D1RenderTarget target, int speed, bool hasData)
    {
        // 固定三位槽位，不足补 0；无数据时全灭（保留底影）
        string text = hasData
            ? SpeedTexts[Math.Clamp(speed, 0, 999)]
            : SpeedTexts[0];

        for (int i = 0; i < 3; i++)
        {
            float x = SpeedSlotX + (i * SpeedSlotStep);
            DrawSevenSegment(target, text[i], x, SpeedSlotY, SpeedSlotScale, hasData, false);
        }
    }

    /// <summary>
    /// 档位固定两个槽位、右对齐：个位恒在右槽，十位（只有 10 档的 "1"）进左槽。
    /// 若按实际字符数居中，1 位与 2 位之间切换时整体会横向跳动。
    /// 左槽在非 10 档时按空格处理（只画幽灵段），保持两槽布局稳定。
    /// </summary>
    private void DrawGearDigits(ID2D1RenderTarget target, string gear, bool hasData)
    {
        string text = gear.Length > 2 ? gear[^2..] : gear;
        if (text.Length == 0)
        {
            return;
        }

        // 补齐到两位：' 7' → 左槽空、右槽 7；'10' → 左槽 1、右槽 0
        char tens = text.Length >= 2 ? text[^2] : ' ';
        char ones = text[^1];

        // 两个槽以盘面中心对称布局，整体宽度 = 槽宽 × 2 + 间距
        float slotWidth = GearSlotWidth;
        float leftSlotX = CenterX - slotWidth - (GearGap * 0.5f);
        float rightSlotX = CenterX + (GearGap * 0.5f);

        DrawGearAtSlot(target, tens, leftSlotX, hasData);
        DrawGearAtSlot(target, ones, rightSlotX, hasData);
    }

    /// <summary>
    /// 在给定槽位右缘对齐绘制一位档位数字。空槽（非 10 档的左槽）不跳过——
    /// 照常画出全灭的"8"幽灵轮廓，让盘面中央始终有稳定的双槽骨架。
    /// </summary>
    private void DrawGearAtSlot(ID2D1RenderTarget target, char ch, float slotX, bool hasData)
    {
        (float inkLeft, float inkRight) = Nfs19GlyphCache.InkOf(ch == ' ' ? '8' : ch);
        float inkWidth = (inkRight - inkLeft) * GearSlotScale;

        // 右对齐到槽位右缘
        float x = slotX + GearSlotWidth - inkWidth - (inkLeft * GearSlotScale);
        DrawSevenSegment(target, ch, x, GearSlotY, GearSlotScale, hasData && ch != ' ', true);
    }

    /// <summary>
    /// 时速数字的加粗量（段面坐标）：每段两侧各外扩 0.15，段厚 3 → 3.3。
    /// 七段之间的最近缝隙只有 1.387 个段面单位，描边向两侧各外扩一半，
    /// 因此外扩量越大缝隙越小：0.6 时缝隙仅剩 0.79（几乎粘连），
    /// 0.3 时回到 1.09，视觉上七段能明确分开。上限约 0.8，超过就会填死缝隙。
    /// 只管时速：档位数字保持原粗细。
    /// </summary>
    private const float SpeedSegmentInflate = 0.3f;

    private void DrawSevenSegment(
        ID2D1RenderTarget target,
        char ch,
        float x,
        float y,
        float scale,
        bool active,
        bool gearStyle)
    {
        string lit = active ? Nfs19GlyphCache.SegmentsOf(ch) : string.Empty;
        ID2D1SolidColorBrush onBrush = GetBrush(target, gearStyle ? GearOnColor : SpeedOnColor);
        ID2D1SolidColorBrush offBrush = GetBrush(target, gearStyle ? GearOffColor : SpeedOffColor);

        Matrix3x2 inner = target.Transform;
        target.Transform = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(x, y) * inner;

        foreach (char segment in "abcdefg")
        {
            ID2D1PathGeometry? geometry = _glyphs.Segment(target, segment);
            if (geometry is null)
            {
                continue;
            }

            bool isOn = lit.Contains(segment, StringComparison.Ordinal);
            if (isOn)
            {
                // 档位段只有约 3px 宽，七段之间的缝隙更小；任何宽描边都会把缝隙填满、
                // 让数字糊成一团。这里不加辉光，保持纯填充的清晰轮廓。
                target.FillGeometry(geometry, onBrush);

                if (!gearStyle)
                {
                    // 时速数字按 SpeedSegmentInflate 膨胀一圈，粗细上贴近液晶窗的观感。
                    // 亮段是不透明色，描边与填充叠加不会产生半透明重影，故不必做几何并集。
                    DrawStroke(target, geometry, onBrush, SpeedSegmentInflate);
                }
            }
            else
            {
                // 熄灭段保留暗色"幽灵"路径，让数字整体轮廓始终可辨
                target.FillGeometry(geometry, offBrush);
            }
        }

        target.Transform = inner;
    }

    private void DrawStroke(ID2D1RenderTarget target, ID2D1PathGeometry geometry, ID2D1Brush brush, float width)
    {
        _roundStroke ??= target.Factory.CreateStrokeStyle(
            new StrokeStyleProperties
            {
                StartCap = CapStyle.Round,
                EndCap = CapStyle.Round,
                LineJoin = LineJoin.Round,
            });

        target.DrawGeometry(geometry, brush, width, _roundStroke);
    }

    /// <summary>
    /// 辉光近似：原型用 feGaussianBlur 做柔光，而当前只有 ID2D1RenderTarget（无 DeviceContext），
    /// 无法用 GaussianBlur effect。这里改成"由宽到窄叠若干遍低透明度描边"模拟外扩的柔边，
    /// 再画一遍实体笔画。层次越多越接近真实模糊，但每层都是一次几何描边，注意别叠太多。
    /// </summary>
    private void DrawStrokeGlow(
        ID2D1RenderTarget target,
        ID2D1PathGeometry geometry,
        ID2D1Brush brush,
        float width,
        float glowWidth,
        float glowAlpha,
        int layers = 3)
    {
        float originalOpacity = brush.Opacity;
        try
        {
            for (int i = layers; i >= 1; i--)
            {
                // 由外向内：最外层最宽最淡，逐层收窄并加深
                float t = i / (float)layers;
                brush.Opacity = originalOpacity * glowAlpha * (1f - (t * 0.45f)) / layers * 1.6f;
                DrawStroke(target, geometry, brush, width + (glowWidth * t));
            }

            brush.Opacity = originalOpacity;
            DrawStroke(target, geometry, brush, width);
        }
        finally
        {
            brush.Opacity = originalOpacity;
        }
    }

    private static void DrawTextBlock(ID2D1RenderTarget target, string text, IDWriteTextFormat? format, ID2D1Brush brush, float centerX, float top, float width, float height)
    {
        if (format is null)
        {
            return;
        }

        target.DrawText(text, format, new Rect(centerX - (width * 0.5f), top, width, height), brush);
    }

    private static float ResolveRedline(ShiftPointLearner learner, in ForzaDataPacket packet, float maxRpm)
    {
        // B + A 兜底：学过用学习到的换挡比例，没学过按 0.75
        double ratio = learner.GetRedlineRatio(packet);
        return (float)Math.Clamp(ratio, 0.5, 1.0) * maxRpm;
    }

    /// <summary>
    /// 表盘量程：按千转**向上取整**，夹在 4~16 之间（与环表 / ES / 咬地鲨同一口径）。
    /// <para>
    /// **为什么必须抬到整千**（2026-12-08 用户提问点破的坑）：
    /// 盘面上的数字是整千读数（0、1、2…10），指针和红区却按真实转速定位。
    /// 如果量程直接用 9500 这种带零头的值，最后一个整千标签（10）就会落到盘外，
    /// 只剩 0~9 —— 用户看到的现象就是「万转车只显示到 9」。
    /// </para>
    /// <para>
    /// 之前的两次错误尝试都源于**只拿 Ceiling 去数格数、却没把量程一起抬到整千**：
    /// 9500 的数出 10 格却按 9500 铺角度，等于凭空多画一个到不了的标签。
    /// 正确做法是「量程抬到 10000 + 按 10000 均匀铺」，两者必须成套出现。
    /// </para>
    /// <para>
    /// 与 <c>RingScene.ResolveTachoSpan</c> / <c>EsScene</c> / <c>AltezzaScene</c> 实现一致；
    /// 各场景**有意各留一份**（不抽公共方法），因为它们对量程范围的夹取上下限不同。
    /// </para>
    /// </summary>
    private static float ResolveTachoSpan(float maxRpm)
    {
        int thousands = (int)Math.Ceiling(Math.Max(maxRpm, 1000f) / 1000f);
        thousands = Math.Clamp(thousands, 4, 16);
        return thousands * 1000f;
    }

    private void EnsureGeometry(ID2D1RenderTarget target, float spanRpm, float redlineRpm)
    {
        if (_geometryBuilt
            && Math.Abs(_cachedSpanRpm - spanRpm) < 0.5f
            && Math.Abs(_cachedRedlineRpm - redlineRpm) < 0.5f)
        {
            return;
        }

        _mainBandBlue?.Dispose();
        _mainBandRed?.Dispose();
        _boostBandBlue?.Dispose();
        _boostBandRed?.Dispose();
        _needleBody?.Dispose();
        _needleCore?.Dispose();
        _boostNeedleBody?.Dispose();
        _boostNeedleCore?.Dispose();
        _needleBody = null;
        _needleCore = null;
        _boostNeedleBody = null;
        _boostNeedleCore = null;

        float split = AngleStart + (Math.Clamp(redlineRpm, 0f, spanRpm) / spanRpm * AngleSweep);
        float blueStart = AngleStart - BandPad;
        float redEnd = AngleStart + AngleSweep + BandPad;

        _mainBandBlue = BuildSector(target, blueStart, split, BandOuter, BandInner, CenterX, CenterY);
        _mainBandRed = BuildSector(target, split, redEnd, BandOuter, BandInner, CenterX, CenterY);

        float boostLeft = -BoostAngle - BoostBandPad;
        float boostRight = BoostAngle + BoostBandPad;
        _boostBandBlue = BuildSector(target, boostLeft + BoostBandRedWidth, boostRight - BoostBandRedWidth, BoostBandOuter, BoostBandInner, BoostCenterX, BoostCenterY);
        _boostBandRed = BuildSector(target, boostLeft, boostLeft + BoostBandRedWidth, BoostBandOuter, BoostBandInner, BoostCenterX, BoostCenterY);

        _cachedSpanRpm = spanRpm;
        _cachedRedlineRpm = redlineRpm;
        _geometryBuilt = true;

        // 几何变了 → 静态层必须重烘焙（刻度/字形/色带全都依赖这两值）。
        _geometryGeneration++;
    }

    /// <summary>环形扇区：蓝段截止红线、红段从红线到末端，内沿停在数字中线。</summary>
    private static ID2D1PathGeometry BuildSector(ID2D1RenderTarget target, float startAngle, float endAngle, float outerRadius, float innerRadius, float cx, float cy)
    {
        ID2D1PathGeometry geometry = target.Factory.CreatePathGeometry();
        using ID2D1GeometrySink sink = geometry.Open();

        float sweep = endAngle - startAngle;
        if (Math.Abs(sweep) < 0.01f)
        {
            sink.BeginFigure(Vector2.Zero, FigureBegin.Filled);
            sink.EndFigure(FigureEnd.Closed);
            sink.Close();
            return geometry;
        }

        Vector2 o1 = PointOnCircle(cx, cy, outerRadius, startAngle);
        Vector2 o2 = PointOnCircle(cx, cy, outerRadius, endAngle);
        Vector2 i2 = PointOnCircle(cx, cy, innerRadius, endAngle);
        Vector2 i1 = PointOnCircle(cx, cy, innerRadius, startAngle);

        bool large = Math.Abs(sweep) > 180f;
        ArcSize arcSize = large ? ArcSize.Large : ArcSize.Small;

        sink.BeginFigure(o1, FigureBegin.Filled);
        sink.AddArc(new ArcSegment(o2, new Size(outerRadius, outerRadius), 0f, SweepDirection.Clockwise, arcSize));
        sink.AddLine(i2);
        sink.AddArc(new ArcSegment(i1, new Size(innerRadius, innerRadius), 0f, SweepDirection.CounterClockwise, arcSize));
        sink.EndFigure(FigureEnd.Closed);
        sink.Close();

        return geometry;
    }

    /// <summary>与原型 point() 一致：0° 指向正上方，顺时针增大。</summary>
    private static Vector2 PointOnCircle(float cx, float cy, float radius, float angleDeg)
    {
        double radians = angleDeg * Math.PI / 180.0;
        return new Vector2(
            cx + (float)(radius * Math.Sin(radians)),
            cy - (float)(radius * Math.Cos(radians)));
    }

    private readonly Dictionary<uint, ID2D1SolidColorBrush> _brushCache = [];

    private ID2D1SolidColorBrush GetBrush(ID2D1RenderTarget target, Color4 color)
    {
        uint key = ((uint)(color.R * 255f) << 24)
            | ((uint)(color.G * 255f) << 16)
            | ((uint)(color.B * 255f) << 8)
            | (uint)(color.A * 255f);

        if (!_brushCache.TryGetValue(key, out ID2D1SolidColorBrush? brush))
        {
            brush = target.CreateSolidColorBrush(color);
            _brushCache[key] = brush;
        }

        return brush;
    }

    /// <summary>
    /// 把画刷缓存整体作废。**烘焙静态层时必须在切 target 前后调用一次**：
    /// <see cref="GetBrush"/> 建的画刷绑定在建它时那个 render target 上，
    /// 若烘焙过程中用同一份缓存，就会出现「烘焙画刷贴到主 target」的串台，
    /// 轻则颜色错乱，重则渲染目标不匹配异常。
    /// </summary>
    private void InvalidateBrushCache()
    {
        foreach (ID2D1SolidColorBrush brush in _brushCache.Values)
        {
            brush.Dispose();
        }

        _brushCache.Clear();
    }

    /// <summary>
    /// 作废**全部**画刷（含渐变画刷）。切 target 时必须连渐变一起作废 ——
    /// D2D 画刷与创建它的 render target 绑定，跨 target 使用会导致设备错误
    /// 并使进程退出（2026-12-08 实测崩溃）。烘焙前、烘焙后、 Dispose 各调一次。
    /// </summary>
    private void InvalidateAllBrushes()
    {
        InvalidateBrushCache();

        _needleHaloBrush?.Dispose();
        _needleBodyBrush?.Dispose();
        _needleCoreBrush?.Dispose();
        _boostNeedleHaloBrush?.Dispose();
        _boostNeedleBrush?.Dispose();
        _lcdBacklightBrush?.Dispose();
        _lcdShadeBrush?.Dispose();
        _lcdRimBrush?.Dispose();
        _needleHaloBrush = null;
        _needleBodyBrush = null;
        _needleCoreBrush = null;
        _boostNeedleHaloBrush = null;
        _boostNeedleBrush = null;
        _lcdBacklightBrush = null;
        _lcdShadeBrush = null;
        _lcdRimBrush = null;
    }

    internal void InvalidateDeviceResources()
    {
        ReleaseStaticLayer();
        InvalidateAllBrushes();

        // 几何与 StrokeStyle 都是 **factory** 创建的对象。设备重建会换一个新
        // ID2D1Factory（GpuOverlayWindow.ReleaseD3DResources 把它 Dispose 掉再重建），
        // 而 Direct2D 的规矩是「同一 factory 创建的设备无关资源，才能与该 factory
        // 的设备相关资源一起用」。旧 factory 的几何留着虽然不立刻崩（FillGeometry
        // 不校验、几何也不持有设备指针），但那是规范外的用法，不能依赖。
        // 所以这里一并释放，并**必须**清掉 _geometryBuilt 缓存键 ——
        // 否则 EnsureGeometry 会认为几何还有效直接 return，几何变 null 就整块不画。
        ReleaseFactoryResources();
        _glyphs.InvalidateDeviceResources();
    }

    /// <summary>
    /// 释放在 <see cref="EnsureGeometry"/> / <see cref="DrawStroke"/> 里按当前 factory
    /// 创建、并长期缓存的几何与描边样式，同时清掉重建判据。
    /// <para>
    /// 只做释放与清键，不负责重建：重建由下一帧 <see cref="EnsureGeometry"/>
    /// 与惰性 <c>_roundStroke ??=</c> 自然完成。
    /// </para>
    /// </summary>
    private void ReleaseFactoryResources()
    {
        _mainBandBlue?.Dispose();
        _mainBandBlue = null;
        _mainBandRed?.Dispose();
        _mainBandRed = null;
        _boostBandBlue?.Dispose();
        _boostBandBlue = null;
        _boostBandRed?.Dispose();
        _boostBandRed = null;
        _needleBody?.Dispose();
        _needleBody = null;
        _needleCore?.Dispose();
        _needleCore = null;
        _boostNeedleBody?.Dispose();
        _boostNeedleBody = null;
        _boostNeedleCore?.Dispose();
        _boostNeedleCore = null;
        _roundStroke?.Dispose();
        _roundStroke = null;

        _geometryBuilt = false;
        _cachedSpanRpm = 0f;
        _cachedRedlineRpm = 0f;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            ReleaseStaticLayer();

            // 纯色 + 渐变画刷一起释放（渐变里也含各画的 GradientStopCollection）；
            // 不要在这里再手动逐个 Dispose，否则与 InvalidateAllBrushes 重复释放。
            InvalidateAllBrushes();

            // 几何 / StrokeStyle 与设备重建走同一份释放清单，避免两处各写一遍日后改漏。
            ReleaseFactoryResources();

            _captionFormat?.Dispose();
            _captionFormat = null;
            _captionSmallFormat?.Dispose();
            _captionSmallFormat = null;
            _unitFormat?.Dispose();
            _unitFormat = null;
            _boostCaptionFormat?.Dispose();
            _boostCaptionFormat = null;
            _boostSignFormat?.Dispose();
            _boostSignFormat = null;
            _glyphs.Dispose();
        }
        catch (Exception ex) when (ex is COMException
            or SharpGenException
            or InvalidOperationException
            or IOException)
        {
            ForzaOverlay.Core.Logging.Diagnostics.Write("NFS19 场景释放失败: " + ex);
        }
    }
}
