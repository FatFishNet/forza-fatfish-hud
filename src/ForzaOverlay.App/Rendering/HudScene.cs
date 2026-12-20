using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using ForzaOverlay.App.Services;
using ForzaOverlay.App.Ui;
using ForzaOverlay.Core.Configuration;
using ForzaOverlay.Core.Learning;
using ForzaOverlay.Core.Telemetry;
using ForzaOverlay.Core.Visuals;
using SharpGen.Runtime;
using Vortice;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;

namespace ForzaOverlay.App.Rendering;

/// <summary>
/// GPU HUD 场景调度器：按布局与开关把各面板分派给对应的绘制方。
/// 经典仪表、轮胎、资源占用、换挡提示的绘制仍在本文内；
/// GHOST / SHIFT TREE / 仿NFS19 / 咬地鲨 已拆到独立文件（<see cref="GhostPanel"/>、
/// <see cref="ShiftTreePanel"/>、<see cref="Nfs19Scene"/>、<see cref="AltezzaScene"/>）。
/// </summary>
public sealed class HudScene : IDisposable
{
    private readonly object _packetLock = new();
    private readonly object _viewportLock = new();
    private int _viewportX;
    private int _viewportY;
    private int _viewportWidth;
    private int _viewportHeight;

    private readonly IDWriteFactory? _dwrite;
    private readonly IDWriteFontCollection1? _customFonts;
    private readonly string? _customFamilyName;
    private bool _disposed;
    private int _deviceResourcesInvalidationRequested;
    private IDWriteTextFormat? _perfTitleFormat;
    private IDWriteTextFormat? _perfLabelFormat;
    private IDWriteTextFormat? _perfValueFormat;
    private IDWriteTextFormat? _classicValueFormat;
    private IDWriteTextFormat? _classicRpmFormat;
    private IDWriteTextFormat? _classicSpeedFormat;
    private IDWriteTextFormat? _classicGearFormat;
    private IDWriteTextFormat? _classicLabelFormat;
    private IDWriteTextFormat? _classicLabel15Format;
    private IDWriteTextFormat? _classicUnit15Format;

    /// <summary>
    /// 经典面板「增压」那一行的字符格宽度（构造期按实测填充）。
    /// 增压是唯一带符号、且会正负切换的数值列，不逐格定槽的话
    /// 「+0.42」与「-0.35」宽度不同，右对齐时整串会左右挪（2026-11-26 用户要求不跳动）。
    /// </summary>
    private float[] _classicBoostCells = [];
    private IDWriteTextFormat? _tireLabelFormat;
    private IDWriteTextFormat? _tireTempFormat;
    private IDWriteTextFormat? _tirePctLeftFormat;
    private IDWriteTextFormat? _tirePctRightFormat;
    private IDWriteTextFormat? _hintTitleFormat;
    private IDWriteTextFormat? _hintSmallFormat;
    private Nfs19Scene? _nfs19Scene;
    private AltezzaScene? _altezzaScene;
    private RingScene? _ringScene;
    private DriftChainScene? _driftChainScene;
    private TokyoNeonScene? _tokyoNeonScene;
    private RallyKingScene? _rallyKingScene;
    private TougeJdmScene? _tougeJdmScene;
    private TimeAttackScene? _timeAttackScene;
    private GridArrayScene? _gridArrayScene;
    private KeyVizNeonScene? _keyVizScene;
    private KeyVizNeonScene? _keyVizWarmGrayScene;
    private KeyVizNeonScene? _keyVizRoseScene;
    private KeyVizNeonScene? _keyVizApricotScene;
    private KeyVizNailongScene? _keyVizNailongScene;
    private KeyVizBigFishScene? _keyVizBigFishScene;
    private KeyVizRetroScene? _keyVizRetroScene;

    /// <summary>
    /// 无增压车辆检测。自然吸气车同样会填 Boost 字段且数值漂移，
    /// NFS19 增压表归中、GHOST 显示 0.00 都依赖这里的判定结果。
    /// </summary>
    private readonly BoostPresence _boostPresence = new();

    private static readonly Color4[] PerfBarColors =
    [
        new(0x7C / 255f, 0xE6 / 255f, 0xA0 / 255f, 1f),
        new(0xFF / 255f, 0xD2 / 255f, 0x4D / 255f, 1f),
        new(0x4D / 255f, 0xDA / 255f, 0xFF / 255f, 1f),
        new(0xB3 / 255f, 0x88 / 255f, 0xFF / 255f, 1f),
    ];

    private static readonly string[] ClassicRowLabels = ["马力", "扭矩", "增压"];
    private static readonly string[] ClassicRowUnits = ["千瓦", "牛米", "bar"];
    private static readonly float[] ClassicRowY = [38f, 66f, 94f];
    private static readonly Color4[] PedalColors =
    [
        new(0xB3 / 255f, 0x88 / 255f, 0xFF / 255f, 0.75f),
        new(0x4F / 255f, 0xC3 / 255f, 0xF7 / 255f, 1f),
        new(0xF4 / 255f, 0x43 / 255f, 0x36 / 255f, 1f),
        new(0xFF / 255f, 0xEB / 255f, 0x3B / 255f, 1f),
    ];
    private static readonly string[] PedalLabels = ["离合", "油门", "刹车", "手刹"];
    private static readonly Color4[] Rgb3Colors =
    [
        new(0x36 / 255f, 0xE2 / 255f, 0x7B / 255f, 1f),
        new(1f, 0.69f, 0.13f, 1f),
        new(1f, 0.29f, 0.24f, 1f),
        new(1f, 0.29f, 0.24f, 1f),
    ];
    private static readonly string[] PerfLabels = ["帧率", "CPU", "内存", "GPU", "专用显存", "共享显存"];

    private readonly HudBrushCache _brushCache = new();
    // 场景自有缓冲区：热路径原地复用，不在 HudScene 实例之间共享可变状态。
    private readonly string[] _classicRowValues = new string[3];
    private readonly string[] _perfValues = new string[6];
    private HudTextLayoutCache? _textLayoutCache;
    private readonly GearTextFormatter _gearFormatter = new();
    private ShiftTreePanel? _shiftTreePanel;
    private GhostPanel? _ghostPanel;

    private readonly ShiftPointLearner _shiftLearner = new(System.IO.Path.Combine(AppContext.BaseDirectory, "data"));
    private ForzaDataPacket _packet;
    private bool _hasPacket;
    private bool _firstRenderLogged;

    [SuppressMessage("Reliability", "CA2000",
        Justification = "COM wrapper ownership transferred to this scene's fields and released by Dispose.")]
    public HudScene(float screenWidth, float screenHeight)
    {
        _viewportWidth = (int)screenWidth;
        _viewportHeight = (int)screenHeight;

        try
        {
            _dwrite = DWrite.DWriteCreateFactory<IDWriteFactory>(Vortice.DirectWrite.FactoryType.Shared);
            _customFonts = LoadEmbeddedFonts(_dwrite);
            string fontPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", "D-DIN-Bold.ttf");
            _customFamilyName = _customFonts is not null
                ? FindDdinFamily(_customFonts) ?? TryGetFamilyNameFromWpf(fontPath)
                : null;
            ForzaOverlay.Core.Logging.Diagnostics.Write(
                _customFonts is null
                    ? "D-DIN 字体未加载，GHOST 使用 Bahnschrift"
                    : $"D-DIN 字体集合已加载，family={_customFamilyName ?? "未找到"}");

            _perfTitleFormat = CreateFormat("Microsoft YaHei UI", 11f, FontWeight.SemiBold, TextAlignment.Leading);
            _perfLabelFormat = CreateFormat("Microsoft YaHei UI", 11f, FontWeight.Normal, TextAlignment.Leading);
            _perfValueFormat = CreateFormat("Microsoft YaHei UI", 11f, FontWeight.Normal, TextAlignment.Trailing);

            _classicValueFormat = CreateFormat("Microsoft YaHei UI", 19f, FontWeight.Bold, TextAlignment.Trailing);
            _classicRpmFormat = CreateFormat("Microsoft YaHei UI", 34f, FontWeight.Bold, TextAlignment.Center);
            _classicSpeedFormat = CreateFormat("Microsoft YaHei UI", 86f, FontWeight.Bold, TextAlignment.Trailing);
            _classicGearFormat = CreateFormat("Microsoft YaHei UI", 58f, FontWeight.Bold, TextAlignment.Center);
            _classicLabelFormat = CreateFormat("Microsoft YaHei UI", 12f, FontWeight.Normal, TextAlignment.Leading);
            _classicLabel15Format = CreateFormat("Microsoft YaHei UI", 15f, FontWeight.Bold, TextAlignment.Center);
            _classicUnit15Format = CreateFormat("Microsoft YaHei UI", 14f, FontWeight.Bold, TextAlignment.Leading);

            if (_classicUnit15Format is not null)
            {
                _classicUnit15Format.WordWrapping = WordWrapping.NoWrap;
            }

            _tireLabelFormat = CreateFormat("Microsoft YaHei UI", 14f, FontWeight.Normal, TextAlignment.Leading);
            _tireTempFormat = CreateFormat("Microsoft YaHei UI", 18f, FontWeight.Bold, TextAlignment.Leading);
            _tirePctLeftFormat = CreateFormat("Consolas", 14f, FontWeight.Bold, TextAlignment.Leading);
            _tirePctRightFormat = CreateFormat("Consolas", 14f, FontWeight.Bold, TextAlignment.Trailing);

            _hintTitleFormat = CreateFormat("Bahnschrift", 20f, FontWeight.Bold, TextAlignment.Center);
            _hintSmallFormat = CreateFormat("Microsoft YaHei UI", 9f, FontWeight.Normal, TextAlignment.Leading);

            _textLayoutCache = new HudTextLayoutCache(_dwrite);
            _shiftTreePanel = new ShiftTreePanel(_dwrite);
            _ghostPanel = new GhostPanel(_dwrite, _customFonts, _customFamilyName);
            _nfs19Scene = new Nfs19Scene(_dwrite);
            _altezzaScene = new AltezzaScene(_dwrite);
            _ringScene = new RingScene(_dwrite, _customFonts);
            _driftChainScene = new DriftChainScene(_dwrite, _customFonts);
            _tokyoNeonScene = new TokyoNeonScene(_dwrite, _customFonts);
            _rallyKingScene = new RallyKingScene(_dwrite, _customFonts);
            _tougeJdmScene = new TougeJdmScene(_dwrite, _customFonts);
            _timeAttackScene = new TimeAttackScene(_dwrite, _customFonts);
        _gridArrayScene = new GridArrayScene(_dwrite, _customFonts);
        _keyVizScene = new KeyVizNeonScene(_dwrite, KeyVizNeonPalette.Neon);
        _keyVizWarmGrayScene = new KeyVizNeonScene(_dwrite, KeyVizNeonPalette.WarmGray);
        _keyVizRoseScene = new KeyVizNeonScene(_dwrite, KeyVizNeonPalette.Rose);
        _keyVizApricotScene = new KeyVizNeonScene(_dwrite, KeyVizNeonPalette.Apricot);
        _keyVizNailongScene = new KeyVizNailongScene(_dwrite);
        _keyVizBigFishScene = new KeyVizBigFishScene();
        _keyVizRetroScene = new KeyVizRetroScene(_dwrite);

            // 经典面板增压列的定槽：构造期按字体实测一次，之后每帧直接用。
            _classicBoostCells = HudDraw.BuildSignedCells(_dwrite, _classicValueFormat, HudDraw.BoostDecimals, 19f);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException
            or SharpGenException
            or System.IO.IOException
            or ObjectDisposedException)
        {
            ForzaOverlay.Core.Logging.Diagnostics.Write("GPU 场景初始化失败: " + ex);
        }
    }

    private static string? FindDdinFamily(IDWriteFontCollection1 collection)
    {
        string[] candidates = ["D-DIN", "D-DIN Bold", "D-DIN-Bold", "D-DIN Condensed"];

        foreach (string candidate in candidates)
        {
            if (collection.FindFamilyName(candidate, out _))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string? TryGetFamilyNameFromWpf(string path)
    {
        try
        {
            if (!System.IO.File.Exists(path))
            {
                return null;
            }

            foreach (System.Windows.Media.FontFamily family in System.Windows.Media.Fonts.GetFontFamilies(path))
            {
                string source = family.Source;
                int hashIndex = source.LastIndexOf('#');
                return hashIndex >= 0 ? source[(hashIndex + 1)..] : source;
            }
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException
            or System.IO.IOException
            or ArgumentException
            or NotSupportedException)
        {
            // 字体文件缺失、格式不受支持或 WPF 字体服务不可用时，回退到默认字体。
            // 这条路径只走 WPF 字体 API，不碰 DirectWrite，不需要 SharpGenException。
        }

        return null;
    }

    private static IDWriteFontCollection1? LoadEmbeddedFonts(IDWriteFactory factory)
    {
        try
        {
            // 内置字体全部塞进同一个集合：D-DIN（GHOST）、Orbitron + Rajdhani（极简弧环）。
            // 少加载一个的后果不是报错，而是对应面板静默回退到系统字体、字形对不上原型。
            string[] files = ["D-DIN-Bold.ttf", "Orbitron-Bold.ttf", "Rajdhani-SemiBold.ttf"];

            using IDWriteFactory5 factory5 = factory.QueryInterface<IDWriteFactory5>();
            using IDWriteFontSetBuilder1 builder = factory5.CreateFontSetBuilder();

            int added = 0;
            foreach (string name in files)
            {
                string path = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", name);
                if (!System.IO.File.Exists(path))
                {
                    continue;
                }

                using IDWriteFontFile fontFile = factory.CreateFontFileReference(path, null);
                builder.AddFontFile(fontFile);
                added++;
            }

            if (added == 0)
            {
                return null;
            }

            using IDWriteFontSet fontSet = builder.CreateFontSet();

            using IDWriteFactory3 factory3 = factory.QueryInterface<IDWriteFactory3>();
            return factory3.CreateFontCollectionFromFontSet(fontSet);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException
            or SharpGenException
            or System.IO.IOException
            or ArgumentException
            or NotSupportedException)
        {
            ForzaOverlay.Core.Logging.Diagnostics.Write("内置字体加载失败: " + ex.Message);
            return null;
        }
    }

    private IDWriteTextFormat? CreateFormat(string family, float size, FontWeight weight, TextAlignment alignment, FontStyle style = FontStyle.Normal, IDWriteFontCollection? collection = null)
    {
        if (_dwrite is null)
        {
            return null;
        }

        IDWriteTextFormat format = collection is not null
            ? _dwrite.CreateTextFormat(family, collection, weight, style, FontStretch.Normal, size, "zh-CN")
            : _dwrite.CreateTextFormat(family, null, weight, style, FontStretch.Normal, size, "zh-CN");

        format.TextAlignment = alignment;
        format.ParagraphAlignment = ParagraphAlignment.Center;
        return format;
    }

    public void Render(ID2D1RenderTarget target, double delta)
    {
        if (_disposed)
        {
            return;
        }

        if (Interlocked.Exchange(ref _deviceResourcesInvalidationRequested, 0) != 0)
        {
            ApplyDeviceResourcesInvalidation();
        }

        AppSettings? settings = AppServices.CurrentSettings;
        if (settings is null)
        {
            return;
        }

        if (!_firstRenderLogged)
        {
            _firstRenderLogged = true;
            ForzaOverlay.Core.Logging.Diagnostics.Write(
                $"GPU 场景首帧：样式={settings.InstrumentStyle} 仪表开关={settings.ShowPerformancePanel} 资源开关={settings.ShowPerfPanel}");
        }

        int viewportX;
        int viewportY;
        int viewportWidth;
        int viewportHeight;
        lock (_viewportLock)
        {
            viewportX = _viewportX;
            viewportY = _viewportY;
            viewportWidth = _viewportWidth;
            viewportHeight = _viewportHeight;
        }

        if (settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.ShiftTree)
        {
            _shiftTreePanel?.Draw(
                target,
                _brushCache,
                _gearFormatter,
                settings,
                _packet,
                _hasPacket,
                _shiftLearner,
                EffectiveMaxRpm(),
                viewportX,
                viewportY,
                viewportWidth,
                viewportHeight);
        }

        if (settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.Classic)
        {
            DrawClassicPanel(target, settings, viewportX, viewportY, viewportWidth, viewportHeight);
        }

        if (settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.Festival)
        {
            _ghostPanel?.Draw(
                target,
                _brushCache,
                _gearFormatter,
                settings,
                _packet,
                _hasPacket,
                _boostPresence.HasBoost,
                EffectiveMaxRpm(),
                _shiftLearner,
                viewportX,
                viewportY,
                viewportWidth,
                viewportHeight);
        }

        if (settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.Nfs19)
        {
            _nfs19Scene?.Draw(
                target,
                settings.ActiveLayout.Nfs19Layout,
                _packet,
                _hasPacket,
                _shiftLearner,
                EffectiveMaxRpm(),
                _boostPresence.HasBoost,
                viewportX,
                viewportY,
                viewportWidth,
                viewportHeight);
        }

        if (settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.Altezza)
        {
            _altezzaScene?.Draw(
                target,
                settings.ActiveLayout.AltezzaLayout,
                _packet,
                _hasPacket,
                _shiftLearner,
                EffectiveMaxRpm(),
                _boostPresence.HasBoost,
                settings.EnableRedlineCalibration,
                viewportX,
                viewportY,
                viewportWidth,
                viewportHeight);
        }

        if (settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.Ring)
        {
            _ringScene?.Draw(
                target,
                settings.ActiveLayout.RingLayout,
                _packet,
                _hasPacket,
                _shiftLearner,
                EffectiveMaxRpm(),
                _boostPresence.HasBoost,
                settings.EnableRedlineCalibration,
                viewportX,
                viewportY,
                viewportWidth,
                viewportHeight,
                delta);
        }

        if (settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.DriftChain)
        {
            _driftChainScene?.Draw(
                target,
                settings.ActiveLayout.DriftChainLayout,
                _packet,
                _hasPacket,
                _shiftLearner,
                EffectiveMaxRpm(),
                _boostPresence.HasBoost,
                settings.EnableRedlineCalibration,
                viewportX,
                viewportY,
                viewportWidth,
                viewportHeight,
                delta);
        }

        if (settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.TokyoNeon)
        {
            _tokyoNeonScene?.Draw(
                target,
                settings.ActiveLayout.TokyoNeonLayout,
                _packet,
                _hasPacket,
                _shiftLearner,
                EffectiveMaxRpm(),
                settings.EnableRedlineCalibration,
                viewportX,
                viewportY,
                viewportWidth,
                viewportHeight,
                delta);
        }

        if (settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.RallyKing)
        {
            _rallyKingScene?.Draw(
                target,
                settings.ActiveLayout.RallyKingLayout,
                _packet,
                _hasPacket,
                _shiftLearner,
                EffectiveMaxRpm(),
                _boostPresence.HasBoost,
                settings.EnableRedlineCalibration,
                viewportX,
                viewportY,
                viewportWidth,
                viewportHeight,
                delta);
        }

        if (settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.TougeJdm)
        {
            _tougeJdmScene?.Draw(
                target,
                settings.ActiveLayout.TougeJdmLayout,
                _packet,
                _hasPacket,
                _shiftLearner,
                EffectiveMaxRpm(),
                _boostPresence.HasBoost,
                settings.EnableRedlineCalibration,
                viewportX,
                viewportY,
                viewportWidth,
                viewportHeight);
        }

        if (settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.TimeAttack)
        {
            _timeAttackScene?.Draw(
                target,
                settings.ActiveLayout.TimeAttackLayout,
                _packet,
                _hasPacket,
                _shiftLearner,
                EffectiveMaxRpm(),
                settings.EnableRedlineCalibration,
                viewportX,
                viewportY,
                viewportWidth,
                viewportHeight,
                delta);
        }

        if (settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.GridArray)
        {
            _gridArrayScene?.Draw(
                target,
                settings.ActiveLayout.GridArrayLayout,
                _packet,
                _hasPacket,
                _shiftLearner,
                EffectiveMaxRpm(),
                _boostPresence.HasBoost,
                settings.EnableRedlineCalibration,
                viewportX,
                viewportY,
                viewportWidth,
                viewportHeight,
                delta);
        }

        if (settings.ShowTirePanel)
        {
            DrawTirePanel(target, settings, viewportX, viewportY, viewportWidth, viewportHeight);
        }
        if (settings.ShowPerfPanel)
        {
            DrawPerfPanel(target, settings, viewportX, viewportY, viewportWidth, viewportHeight);
        }

        if (settings.ShowKeyVizPanel)
        {
            bool upKeyDown = KeyVizNeonScene.IsKeyDown(settings.KeyVizUpKey);
            bool downKeyDown = KeyVizNeonScene.IsKeyDown(settings.KeyVizDownKey);
            switch (settings.KeyVizStyle)
            {
                case HudKeyVizStyle.Nailong:
                    _keyVizNailongScene?.Draw(
                        target,
                        settings.ActiveLayout.KeyVizLayout,
                        _packet,
                        _hasPacket,
                        upKeyDown,
                        downKeyDown,
                        viewportX,
                        viewportY,
                        viewportWidth,
                        viewportHeight);
                    break;
                case HudKeyVizStyle.BigFish:
                    _keyVizBigFishScene?.Draw(
                        target,
                        settings.ActiveLayout.KeyVizLayout,
                        _packet,
                        _hasPacket,
                        upKeyDown,
                        downKeyDown,
                        viewportX,
                        viewportY,
                        viewportWidth,
                        viewportHeight);
                    break;
                case HudKeyVizStyle.Retro:
                    _keyVizRetroScene?.Draw(
                        target,
                        settings.ActiveLayout.KeyVizLayout,
                        _packet,
                        _hasPacket,
                        upKeyDown,
                        downKeyDown,
                        viewportX,
                        viewportY,
                        viewportWidth,
                        viewportHeight);
                    break;
                case HudKeyVizStyle.WarmGray:
                    _keyVizWarmGrayScene?.Draw(
                        target,
                        settings.ActiveLayout.KeyVizLayout,
                        _packet,
                        _hasPacket,
                        upKeyDown,
                        downKeyDown,
                        viewportX,
                        viewportY,
                        viewportWidth,
                        viewportHeight);
                    break;
                case HudKeyVizStyle.Rose:
                    _keyVizRoseScene?.Draw(
                        target,
                        settings.ActiveLayout.KeyVizLayout,
                        _packet,
                        _hasPacket,
                        upKeyDown,
                        downKeyDown,
                        viewportX,
                        viewportY,
                        viewportWidth,
                        viewportHeight);
                    break;
                case HudKeyVizStyle.Apricot:
                    _keyVizApricotScene?.Draw(
                        target,
                        settings.ActiveLayout.KeyVizLayout,
                        _packet,
                        _hasPacket,
                        upKeyDown,
                        downKeyDown,
                        viewportX,
                        viewportY,
                        viewportWidth,
                        viewportHeight);
                    break;
                default:
                    _keyVizScene?.Draw(
                        target,
                        settings.ActiveLayout.KeyVizLayout,
                        _packet,
                        _hasPacket,
                        upKeyDown,
                        downKeyDown,
                        viewportX,
                        viewportY,
                        viewportWidth,
                        viewportHeight);
                    break;
            }
        }

        if (settings.EnableRedlineCalibration && settings.ShiftHintStyle != HudShiftHintStyle.Off)
        {
            DrawShiftHint(target, settings, viewportX, viewportY, viewportWidth, viewportHeight);
        }

        target.Transform = Matrix3x2.Identity;
    }

    private void DrawClassicPanel(ID2D1RenderTarget target, AppSettings settings, int viewportX, int viewportY, int viewportWidth, int viewportHeight)
    {
        const float panelWidth = 820f;
        const float panelHeight = 150f;

        HudModuleLayout layout = settings.ActiveLayout.PerformanceLayout;
        float widthRatio = layout.WidthRatio > 0 ? (float)layout.WidthRatio : 0.482f;
        float scale = Math.Clamp(widthRatio * viewportWidth / panelWidth, 0.05f, 20f);
        float left = viewportX + (float)(layout.X * viewportWidth);
        float top = viewportY + (float)(layout.Y * viewportHeight);

        target.Transform = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(left, top);

        double opacity = Math.Clamp(settings.BasicPanelBackgroundOpacity, 0, 100) / 100.0;

        ID2D1SolidColorBrush background = GetBrush(
            target,
            new Color4(0x2C / 255f, 0x34 / 255f, 0x40 / 255f, (float)opacity));
        target.FillRoundedRectangle(
            new RoundedRectangle(new System.Drawing.RectangleF(0, 0, panelWidth, panelHeight), 8f, 8f),
            background);

        ID2D1SolidColorBrush whiteBrush = GetBrush(target, new Color4(1f, 1f, 1f, 1f));
        ID2D1SolidColorBrush dimBrush = GetBrush(target, new Color4(1f, 1f, 1f, 0.52f));
        ID2D1SolidColorBrush trackBrush = GetBrush(target, new Color4(1f, 1f, 1f, 0.09f));

        float ratio = PacketRatio();

        target.FillRectangle(new RawRectF(0f, 0f, panelWidth, 10f), trackBrush);

        double classicRedline = _hasPacket && settings.EnableRedlineCalibration
            ? _shiftLearner.GetRedlineRatio(_packet)
            : 0.90;
        System.Windows.Media.Color rpmColor = RpmColorScale.At(
            ratio,
            System.Windows.Media.Color.FromRgb(0x00, 0xC8, 0xE0),
            RpmColorScale.AmberColor,
            classicRedline);
        ID2D1SolidColorBrush rpmBrush = GetBrush(
            target,
            new Color4(rpmColor.R / 255f, rpmColor.G / 255f, rpmColor.B / 255f, 1f));

        if (ratio > 0.01f)
        {
            target.FillRectangle(new RawRectF(0f, 0f, ratio * panelWidth, 10f), rpmBrush);
        }

        // 实例缓冲原地复用，保留原有读取/格式化顺序；字符串常量 "--" 由 CLR 共享，不分配新对象。
        string[] rowValues = _classicRowValues;
        rowValues[0] = _hasPacket ? Math.Max(0f, _packet.PowerKw).ToString("F0", CultureInfo.InvariantCulture) : "--";
        rowValues[1] = _hasPacket ? HudDraw.Truncate(Math.Max(0f, _packet.TorqueNm), 1) : "--";
        // 增压统一两位小数 + 符号（项目级标准见 HudDraw.BoostDecimals）
        // 判为无增压车（自吸）时增压恒为 0.00 —— 游戏对自吸车填的是垃圾值
        // （实测 −1.01 bar ≈ −14.65 psi，比绝对真空还深，物理上不成立）。
        rowValues[2] = _hasPacket
            ? HudDraw.Signed(_boostPresence.HasBoost ? _packet.BoostBar : 0f, HudDraw.BoostDecimals)
            : "--";

        for (int i = 0; i < 3; i++)
        {
            HudDraw.Text(target, ClassicRowLabels[i], _classicLabelFormat, dimBrush, 26f, ClassicRowY[i], 30f, 20f);

            if (i == 2 && _hasPacket)
            {
                // 增压列逐格落位：正负切换时整串宽度不变，右边缘钉死在 124。
                HudDraw.FixedCellsRightAligned(
                    target,
                    rowValues[i],
                    _classicValueFormat,
                    whiteBrush,
                    56f + 68f,
                    ClassicRowY[i] - 2f + 12f,
                    _classicBoostCells,
                    24f);
            }
            else
            {
                HudDraw.Text(target, rowValues[i], _classicValueFormat, whiteBrush, 56f, ClassicRowY[i] - 2f, 68f, 24f);
            }

            HudDraw.Text(target, ClassicRowUnits[i], _classicLabelFormat, dimBrush, 132f, ClassicRowY[i], 30f, 20f);
        }

        System.Drawing.RectangleF gearRect = new(184f, 30f, 90f, 100f);
        RoundedRectangle gearRounded = new(gearRect, 9f, 9f);
        ID2D1SolidColorBrush gearBack = GetBrush(target, new Color4(0f, 0.9f, 1f, 0.08f));
        ID2D1SolidColorBrush gearBorder = GetBrush(target, new Color4(0f, 0.9f, 1f, 0.42f));
        ID2D1SolidColorBrush gearLabelBrush = GetBrush(target, new Color4(0f, 0.9f, 1f, 0.92f));
        target.FillRoundedRectangle(gearRounded, gearBack);
        target.DrawRoundedRectangle(gearRounded, gearBorder, 1f);

        string gear = _hasPacket ? _gearFormatter.Format(_packet.GearNumber) : "--";
        HudDraw.Text(target, gear, _classicGearFormat, whiteBrush, 184f, 36f, 90f, 70f);
        HudDraw.Text(target, "档位", _classicLabel15Format, gearLabelBrush, 184f, 104f, 90f, 22f);

        string rpmText = _hasPacket ? Math.Round(_packet.CurrentEngineRpm).ToString("F0", CultureInfo.InvariantCulture) : "--";
        HudDraw.Text(target, rpmText, _classicRpmFormat, whiteBrush, 281f, 45f, 110f, 50f);
        HudDraw.Text(target, "转速", _classicLabel15Format, dimBrush, 281f, 97f, 110f, 22f);

        string speedText = _hasPacket ? Math.Round(_packet.SpeedKmh).ToString("F0", CultureInfo.InvariantCulture) : "--";
        HudDraw.Text(target, speedText, _classicSpeedFormat, whiteBrush, 400f, 28f, 163f, 104f);
        HudDraw.Text(target, "km/h", _classicUnit15Format, dimBrush, 570f, 98f, 40f, 22f);

        for (int i = 0; i < 4; i++)
        {
            float height = _hasPacket
                ? i switch
                {
                    0 => (float)Math.Clamp(_packet.ClutchNormalized, 0f, 1f) * 77f,
                    1 => (float)Math.Clamp(_packet.ThrottleNormalized, 0f, 1f) * 77f,
                    2 => (float)Math.Clamp(_packet.BrakeNormalized, 0f, 1f) * 77f,
                    _ => (float)Math.Clamp(_packet.HandBrakeNormalized, 0f, 1f) * 77f,
                }
                : 0f;
            float column = 622f + i * 36f;
            float barX = column + 6f;
            target.FillRoundedRectangle(
                new RoundedRectangle(new System.Drawing.RectangleF(barX, 29f, 18f, 77f), 5f, 5f),
                trackBrush);

            if (height > 0.5f)
            {
                ID2D1SolidColorBrush pedalBrush = GetBrush(target, PedalColors[i]);
                target.FillRoundedRectangle(
                    new RoundedRectangle(new System.Drawing.RectangleF(barX, 29f + 77f - height, 18f, height), 5f, 5f),
                    pedalBrush);
            }

            HudDraw.Text(target, PedalLabels[i], _classicLabelFormat, dimBrush, column, 112f, 30f, 18f);
        }

        target.Transform = Matrix3x2.Identity;
    }

    private void DrawTirePanel(ID2D1RenderTarget target, AppSettings settings, int viewportX, int viewportY, int viewportWidth, int viewportHeight)
    {
        const float panelWidth = 220f;
        const float panelHeight = 212f;

        HudModuleLayout layout = settings.ActiveLayout.TireLayout;
        float widthRatio = layout.WidthRatio > 0 ? (float)layout.WidthRatio : 0.18f;
        float scale = Math.Clamp(widthRatio * viewportWidth / panelWidth, 0.05f, 20f);
        float left = viewportX + (float)(layout.X * viewportWidth);
        float top = viewportY + (float)(layout.Y * viewportHeight);

        target.Transform = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(left, top);

        double opacity = Math.Clamp(settings.BasicPanelBackgroundOpacity, 0, 100) / 100.0;
        ID2D1SolidColorBrush background = GetBrush(
            target,
            new Color4(0x2C / 255f, 0x34 / 255f, 0x40 / 255f, (float)opacity));
        target.FillRoundedRectangle(
            new RoundedRectangle(new System.Drawing.RectangleF(0, 0, panelWidth, panelHeight), 8f, 8f),
            background);

        ID2D1SolidColorBrush labelBrush = GetBrush(target, new Color4(1f, 1f, 1f, 0.5f));
        ID2D1SolidColorBrush whiteBrush = GetBrush(target, new Color4(1f, 1f, 1f, 1f));
        ID2D1SolidColorBrush tickBrush = GetBrush(target, new Color4(1f, 1f, 1f, 0.26f));
        ID2D1SolidColorBrush suspTrackBrush = GetBrush(target, new Color4(1f, 1f, 1f, 0.1f));

        DrawTireCorner(
            target, 19f, 34f, 19f, 9f, 50f, 7f, 57f, 77f, 51f, true,
            _hasPacket ? _packet.TireTempFrontLeft : float.NaN,
            _hasPacket ? _packet.TireCombinedSlipFrontLeft : 0f,
            _hasPacket ? _packet.NormalizedSuspensionTravelFrontLeft : 0f,
            labelBrush, whiteBrush, tickBrush, suspTrackBrush);

        DrawTireCorner(
            target, 169f, 34f, 124f, 9f, 155f, 7f, 153f, 109f, 51f, false,
            _hasPacket ? _packet.TireTempFrontRight : float.NaN,
            _hasPacket ? _packet.TireCombinedSlipFrontRight : 0f,
            _hasPacket ? _packet.NormalizedSuspensionTravelFrontRight : 0f,
            labelBrush, whiteBrush, tickBrush, suspTrackBrush);

        DrawTireCorner(
            target, 19f, 145f, 19f, 120f, 50f, 118f, 57f, 77f, 162f, true,
            _hasPacket ? _packet.TireTempRearLeft : float.NaN,
            _hasPacket ? _packet.TireCombinedSlipRearLeft : 0f,
            _hasPacket ? _packet.NormalizedSuspensionTravelRearLeft : 0f,
            labelBrush, whiteBrush, tickBrush, suspTrackBrush);

        DrawTireCorner(
            target, 169f, 145f, 124f, 120f, 155f, 118f, 153f, 109f, 162f, false,
            _hasPacket ? _packet.TireTempRearRight : float.NaN,
            _hasPacket ? _packet.TireCombinedSlipRearRight : 0f,
            _hasPacket ? _packet.NormalizedSuspensionTravelRearRight : 0f,
            labelBrush, whiteBrush, tickBrush, suspTrackBrush);

        target.Transform = Matrix3x2.Identity;
    }

    private void DrawTireCorner(
        ID2D1RenderTarget target,
        float blockX,
        float blockY,
        float labelX,
        float labelY,
        float tempX,
        float tempY,
        float suspX,
        float pctX,
        float pctY,
        bool percentLeft,
        float tempFahrenheit,
        float combinedSlip,
        float suspension,
        ID2D1SolidColorBrush labelBrush,
        ID2D1SolidColorBrush whiteBrush,
        ID2D1SolidColorBrush tickBrush,
        ID2D1SolidColorBrush suspTrackBrush)
    {
        bool hasData = _hasPacket && !float.IsNaN(tempFahrenheit);
        float tempCelsius = hasData ? (tempFahrenheit - 32f) * 5f / 9f : 0f;
        string tempText = hasData
            ? tempCelsius.ToString("F0", CultureInfo.InvariantCulture) + "℃"
            : "--";

        Color4 fillColor;
        Color4 borderColor;

        if (hasData)
        {
            TireVisualState state = TireVisualEvaluator.Evaluate(tempCelsius, combinedSlip);
            double alphaFactor = 1.0;
            if (state.Effect == TireGripEffect.Critical)
            {
                double wave = 0.5 + 0.5 * Math.Sin(Environment.TickCount64 / 1000.0 * 2.0 * Math.PI * 5.0);
                alphaFactor = 1.0 - 0.7 * wave * state.FlashIntensity;
            }

            fillColor = ToColor4(state.BaseColor, alphaFactor);
            borderColor = ToColor4(state.BorderColor, alphaFactor);
        }
        else
        {
            fillColor = new Color4(1f, 1f, 1f, 0x40 / 255f);
            borderColor = new Color4(1f, 1f, 1f, 0x99 / 255f);
        }

        HudDraw.Text(target, "胎温", _tireLabelFormat, labelBrush, labelX, labelY, 30f, 18f);
        HudDraw.Text(target, tempText, _tireTempFormat, whiteBrush, tempX, tempY, 70f, 24f);

        System.Drawing.RectangleF tireRect = new(blockX, blockY, 32f, 52f);
        RoundedRectangle tireRounded = new(tireRect, 9f, 9f);
        target.FillRoundedRectangle(tireRounded, GetBrush(target, fillColor));
        target.DrawRoundedRectangle(tireRounded, GetBrush(target, borderColor), 1f);

        for (int i = 0; i < 8; i++)
        {
            float lineY = blockY + 8f + i * 5f;
            target.FillRectangle(new RawRectF(blockX + 6f, lineY, blockX + 26f, lineY + 1f), tickBrush);
        }

        System.Drawing.RectangleF suspRect = new(suspX, blockY, 10f, 52f);
        target.FillRoundedRectangle(new RoundedRectangle(suspRect, 4f, 4f), suspTrackBrush);

        float ratio = _hasPacket ? (float)Math.Clamp(suspension, 0f, 1f) : 0f;
        if (ratio > 0.01f)
        {
            Color4 suspColor = ratio > 0.82f
                ? new Color4(1f, 0.69f, 0.13f, 1f)
                : new Color4(0.49f, 0.98f, 1f, 1f);
            float height = ratio * 52f;
            target.FillRoundedRectangle(
                new RoundedRectangle(new System.Drawing.RectangleF(suspX, blockY + 52f - height, 10f, height), 4f, 4f),
                GetBrush(target, suspColor));
        }

        string pctText = ((int)Math.Round(ratio * 100)).ToString(CultureInfo.InvariantCulture) + "%";
        if (percentLeft)
        {
            HudDraw.Text(target, pctText, _tirePctLeftFormat, labelBrush, pctX, pctY, 34f, 18f);
        }
        else
        {
            HudDraw.Text(target, pctText, _tirePctRightFormat, labelBrush, pctX, pctY, 34f, 18f);
        }
    }

    private static Color4 ToColor4(TireColor color, double alphaFactor)
    {
        return new Color4(
            color.R / 255f,
            color.G / 255f,
            color.B / 255f,
            (float)(color.A / 255.0 * alphaFactor));
    }

    public void SetViewport(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        lock (_viewportLock)
        {
            _viewportX = x;
            _viewportY = y;
            _viewportWidth = width;
            _viewportHeight = height;
        }
    }

    /// <summary>换挡提示：VTEC 模拟灯（10 颗横向灯）或 3 色圆灯；只画灯与文字，无背景/边框。</summary>
    private void DrawShiftHint(ID2D1RenderTarget target, AppSettings settings, int viewportX, int viewportY, int viewportWidth, int viewportHeight)
    {
        if (_hintTitleFormat is null || _hintSmallFormat is null || !_hasPacket)
        {
            return;
        }

        HudModuleLayout layout = settings.ActiveLayout.ShiftHintRgb3Layout;
        float widthRatio = layout.WidthRatio > 0 ? (float)layout.WidthRatio : 0.15f;
        float scale = Math.Clamp(widthRatio * viewportWidth / (float)HudLayoutDefaults.ShiftHintWidth, 0.05f, 20f);
        float left = viewportX + (float)(layout.X * viewportWidth);
        float top = viewportY + (float)(layout.Y * viewportHeight);

        (double _, double best) = _shiftLearner.GetShiftHintRatios(_packet);
        double shiftRpm = Math.Clamp(best, 0.5, 1.0) * EffectiveMaxRpm();
        float ratio = shiftRpm > 1
            ? (float)Math.Clamp(_packet.CurrentEngineRpm / shiftRpm, 0f, 1.1f)
            : 0f;

        double maxRpm = EffectiveMaxRpm();
        double redlineRatio = _shiftLearner.GetRedlineRatio(_packet);
        double yellowRatio = Math.Max(0.30, redlineRatio - 0.10);
        (double cutRpm, _, bool learned) = _shiftLearner.GetCutInfo(_packet);
        double shiftHintRatio;
        if (learned)
        {
            shiftHintRatio = Math.Clamp((cutRpm - ((maxRpm - cutRpm) * 0.28)) / maxRpm, 0.30, 1.0);

            // 与红区至少拉开 3%，否则两颗红灯会几乎同时亮。
            shiftHintRatio = Math.Max(shiftHintRatio, redlineRatio + 0.03);
        }
        else
        {
            // 自动挡（2026-11-30 用户拍板改法）：第 4 颗灯 = 红区内三分之一 **且** 当前已到最高档。
            //   半程城市驾驶 3 档拉到红区 1/3 不点亮；只有在最高档冲击极速时才亮。
            //   旧逻辑是「换挡点 × 1.02」，红区一修到换挡点上就跑到换挡点之后、永远不亮，
            //   且与红区互相矛盾（红区之前就亮），用户实测就是这个症状。
            // 手动挡那一支（learned = true）**一行没动** —— 它现在与游戏原生仪表一致，不能碰。
            shiftHintRatio = redlineRatio + ((1.0 - redlineRatio) / 3.0);
            shiftHintRatio = Math.Clamp(shiftHintRatio, 0.30, 0.98);

            // 迟滞 150 转：避免指针在阈值上抖动时第 4 颗灯闪烁。
            bool atTopGear = _packet.GearNumber >= 1
                && _packet.GearNumber == _shiftLearner.GetMaxGearSeen(_packet);
            bool reached = _packet.CurrentEngineRpm / maxRpm >= shiftHintRatio + (1.5 * 0.01);

            if (!atTopGear || !reached)
            {
                // 顶到 1.0 以上 = 永不点亮（DrawRgb3Hint 的 lit 判定是 ratio >= shiftRatio）。
                shiftHintRatio = 1.01;
            }
        }

        float rpmRatio = (float)Math.Clamp(_packet.CurrentEngineRpm / maxRpm, 0f, 1.1f);

        target.Transform = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(left, top);

        DrawRgb3Hint(target, rpmRatio, (float)yellowRatio, (float)redlineRatio, (float)shiftHintRatio);

        target.Transform = Matrix3x2.Identity;
    }

    private void DrawRgb3Hint(ID2D1RenderTarget target, float ratio, float yellowRatio, float redRatio, float shiftRatio)
    {
        ID2D1SolidColorBrush off = GetBrush(target, new Color4(1f, 1f, 1f, 0.10f));

        bool shiftOn = ratio >= shiftRatio;

        const float radius = 10f;
        const float gap = 9f;
        const float startX = 6.5f;
        const float y = 20f;

        for (int i = 0; i < 4; i++)
        {
            bool lit = i switch
            {
                0 => true,
                1 => ratio >= yellowRatio,
                2 => ratio >= redRatio,
                _ => shiftOn,
            };
            ID2D1SolidColorBrush brush = lit ? GetBrush(target, Rgb3Colors[i]) : off;
            float x = startX + (i * ((radius * 2f) + gap)) + radius;
            target.FillEllipse(new Ellipse(new Vector2(x, y), radius, radius), brush);
        }
    }

    private void DrawPerfPanel(ID2D1RenderTarget target, AppSettings settings, int viewportX, int viewportY, int viewportWidth, int viewportHeight)
    {
        if (_perfTitleFormat is null || _perfLabelFormat is null || _perfValueFormat is null)
        {
            return;
        }

        const float panelWidth = 200f;
        const float panelHeight = 140f;

        HudModuleLayout layout = settings.ActiveLayout.PerfLayout;
        float widthRatio = layout.WidthRatio > 0 ? (float)layout.WidthRatio : 0.1042f;
        float scale = Math.Clamp(widthRatio * viewportWidth / panelWidth, 0.05f, 20f);
        float left = viewportX + (float)(layout.X * viewportWidth);
        float top = viewportY + (float)(layout.Y * viewportHeight);

        target.Transform = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(left, top);

        double opacity = Math.Clamp(settings.BasicPanelBackgroundOpacity, 0, 100) / 100.0;

        ID2D1SolidColorBrush background = GetBrush(
            target,
            new Color4(0x2C / 255f, 0x34 / 255f, 0x40 / 255f, (float)opacity));
        target.FillRoundedRectangle(
            new RoundedRectangle(new System.Drawing.RectangleF(0, 0, panelWidth, panelHeight), 8f, 8f),
            background);

        ID2D1SolidColorBrush titleBrush = GetBrush(target, new Color4(1f, 1f, 1f, 0.80f));
        ID2D1SolidColorBrush labelBrush = GetBrush(target, new Color4(1f, 1f, 1f, 0.67f));
        ID2D1SolidColorBrush valueBrush = GetBrush(target, new Color4(1f, 1f, 1f, 0.87f));
        ID2D1SolidColorBrush trackBrush = GetBrush(target, new Color4(0.2f, 0.2f, 0.2f, 0.35f));

        DrawCachedText(target, "HUD渲染资源占用", _perfTitleFormat, titleBrush, 10f, 8f, 180f, 14f);

        // 实例缓冲原地复用，保留逐项读取与格式化顺序，不再分配每帧数组。
        string[] values = _perfValues;
        values[0] = PerformanceMonitor.Fps.ToString("F0", CultureInfo.InvariantCulture);
        values[1] = PerformanceMonitor.CpuPercent.ToString("F1", CultureInfo.InvariantCulture) + "%";
        values[2] = PerformanceMonitor.MemoryMb.ToString("F0", CultureInfo.InvariantCulture) + "MB";
        values[3] = PerformanceMonitor.GpuPercent.ToString("F1", CultureInfo.InvariantCulture) + "%";
        values[4] = PerformanceMonitor.VramMb.ToString("F0", CultureInfo.InvariantCulture) + "MB";
        values[5] = PerformanceMonitor.VramSharedMb.ToString("F0", CultureInfo.InvariantCulture) + "MB";

        int barCount = Math.Min(PerfBarColors.Length, PerfLabels.Length);
        for (int i = 0; i < PerfLabels.Length; i++)
        {
            float y = 28f + i * 18f;

            // 前 4 行有进度条（x=44 起），标签只能占 30px；
            // 「专用显存 / 共享显存」这两行**没有**进度条，标签可以放宽到 46px。
            float labelWidth = i < barCount ? 30f : 46f;
            DrawCachedText(target, PerfLabels[i], _perfLabelFormat, labelBrush, 10f, y, labelWidth, 14f);
            DrawCachedText(target, values[i], _perfValueFormat, valueBrush, 140f, y, 50f, 14f);

            if (i >= barCount)
            {
                continue;
            }

            float ratio = i switch
            {
                0 => (float)(PerformanceMonitor.Fps / 60.0),
                1 => (float)(PerformanceMonitor.CpuPercent / 100.0),
                2 => (float)(PerformanceMonitor.MemoryMb / 512.0),
                _ => (float)(PerformanceMonitor.GpuPercent / 100.0),
            };
            const float barLeft = 44f;
            const float barWidth = 90f;
            target.FillRectangle(new RawRectF(barLeft, y + 4f, barLeft + barWidth, y + 10f), trackBrush);

            float fill = Math.Clamp(ratio, 0f, 1f) * barWidth;
            if (fill > 0.5f)
            {
                ID2D1SolidColorBrush barBrush = GetBrush(target, PerfBarColors[i]);
                target.FillRectangle(new RawRectF(barLeft, y + 4f, barLeft + fill, y + 10f), barBrush);
            }
        }
    }

    public bool TryGetLatest(out ForzaDataPacket packet)
    {
        lock (_packetLock)
        {
            packet = _packet;
            return _hasPacket;
        }
    }

    /// <summary>清空红区自学习的全部车辆数据（内存 + 磁盘），供设置页的「清空自学习数据」调用。</summary>
    public void ClearShiftLearning()
    {
        _shiftLearner.ClearAll();
    }

    private ID2D1SolidColorBrush GetBrush(ID2D1RenderTarget target, Color4 color)
    {
        return _brushCache.Get(target, color);
    }

    private void DrawCachedText(ID2D1RenderTarget target, string text, IDWriteTextFormat? format, ID2D1Brush brush, float x, float y, float width, float height)
    {
        _textLayoutCache?.Draw(target, text, format, brush, x, y, width, height);
    }

    public bool PumpPacket()
    {
        if (AppServices.TryReadLatest(out TelemetryFrame frame))
        {
            lock (_packetLock)
            {
                _packet = frame.Packet;
                _hasPacket = true;
            }

            // 量程统一由 `ShiftPointLearner` 维护（最近 8 秒窗口内的最大值，且只在行驶中采信），
            // 这里**不再自己维护第二份缓存** —— 两份不一致时，learner 按 9000 算出的 91.7% 红区
            // 会被画到 11000 的刻度盘上（2026-12-10 用户实测：换同缸数发动机后量程降不下来）。
            // 量程在 `_shiftLearner.Update` / `TrackMaxRpm` 里更新，见上面的分支。

            _boostPresence.Update(frame.Packet, frame.ReceivedTickMs);

            // 红区校正关闭时不采集样本，避免产生用户没有要求的学习数据。
            if (AppServices.CurrentSettings?.EnableRedlineCalibration != false)
            {
                _shiftLearner.Update(frame.Packet, frame.ReceivedTickMs);
            }
            else
            {
                // 校正关闭时 Update 不跑，但**量程仍然要跟车走**：
                // 表盘刻度和红区分母都用它，换发动机后不能还停在旧量程上。
                _shiftLearner.TrackMaxRpm(frame.Packet, frame.ReceivedTickMs);
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// 当前使用的最大转速（表盘量程）。所有面板统一走这里，不要各自回退。
    /// <para>
    /// **单一数据源**：直接取 <see cref="ShiftPointLearner.CurrentMaxRpm"/>。
    /// 那是「最近 8 秒、行驶中见过的最大 EngineMaxRpm」，由 learner 维护
    /// （见 `UpdateMaxRpmWindow` / `TrackMaxRpm`）。
    /// </para>
    /// <para>
    /// **2026-12-10 改**：渲染层原来自己维护一份「只升不降」的 `_maxRpm`，与 learner 那份**互相独立**。
    /// 结果换同缸数发动机后两边一起降不下来（用户实测 11000 换成 9000），
    /// 加上两份缓存可能不同步，红区比例和刻度盘会对不上。
    /// 现在只有 learner 一份，渲染层不再自己攒。
    /// </para>
    /// <para>
    /// 仍然挡住过渡帧的偏小量程（9999.995 → 8999.x）：窗口内还有高值时，最大值不变。
    /// </para>
    /// </summary>
    private float EffectiveMaxRpm()
    {
        // 从未见过有效值（刚启动）时 CurrentMaxRpm 本身会兜底 8000，这里不会出现 0。
        return (float)_shiftLearner.CurrentMaxRpm;
    }

    private float PacketRatio()
    {
        if (!_hasPacket)
        {
            return 0f;
        }

        double maxRpm = EffectiveMaxRpm();
        return (float)Math.Clamp(_packet.CurrentEngineRpm / maxRpm, 0.0, 1.0);
    }

    private void ApplyDeviceResourcesInvalidation()
    {
        _nfs19Scene?.InvalidateDeviceResources();
        _altezzaScene?.InvalidateDeviceResources();
        _ringScene?.InvalidateDeviceResources();
        _driftChainScene?.InvalidateDeviceResources();
        _tokyoNeonScene?.InvalidateDeviceResources();
        _rallyKingScene?.InvalidateDeviceResources();
        _tougeJdmScene?.InvalidateDeviceResources();
        _timeAttackScene?.InvalidateDeviceResources();
        _gridArrayScene?.InvalidateDeviceResources();
        _keyVizScene?.InvalidateDeviceResources();
        _keyVizWarmGrayScene?.InvalidateDeviceResources();
        _keyVizRoseScene?.InvalidateDeviceResources();
        _keyVizApricotScene?.InvalidateDeviceResources();
        _keyVizNailongScene?.InvalidateDeviceResources();
        _keyVizBigFishScene?.InvalidateDeviceResources();
        _keyVizRetroScene?.InvalidateDeviceResources();
        _shiftTreePanel?.InvalidateDeviceResources();
        _ghostPanel?.InvalidateDeviceResources();
        _brushCache.Dispose();
    }

    internal void InvalidateDeviceResources()
    {
        if (Volatile.Read(ref _deviceResourcesInvalidationRequested) == 0)
        {
            Interlocked.Exchange(ref _deviceResourcesInvalidationRequested, 1);
        }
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
            _nfs19Scene?.Dispose();
            _nfs19Scene = null;
            _altezzaScene?.Dispose();
            _altezzaScene = null;
            _ringScene?.Dispose();
            _ringScene = null;
            _driftChainScene?.Dispose();
            _driftChainScene = null;
            _tokyoNeonScene?.Dispose();
            _tokyoNeonScene = null;
            _rallyKingScene?.Dispose();
            _rallyKingScene = null;
            _tougeJdmScene?.Dispose();
            _tougeJdmScene = null;
            _timeAttackScene?.Dispose();
            _timeAttackScene = null;
            _gridArrayScene?.Dispose();
            _gridArrayScene = null;
            _keyVizScene?.Dispose();
            _keyVizScene = null;
            _keyVizWarmGrayScene?.Dispose();
            _keyVizWarmGrayScene = null;
            _keyVizRoseScene?.Dispose();
            _keyVizRoseScene = null;
            _keyVizApricotScene?.Dispose();
            _keyVizApricotScene = null;
            _keyVizNailongScene?.Dispose();
            _keyVizNailongScene = null;
            _keyVizBigFishScene?.Dispose();
            _keyVizBigFishScene = null;
            _keyVizRetroScene?.Dispose();
            _keyVizRetroScene = null;
            _shiftTreePanel?.Dispose();
            _shiftTreePanel = null;
            _ghostPanel?.Dispose();
            _ghostPanel = null;
            _textLayoutCache?.Dispose();
            _textLayoutCache = null;
            _brushCache.Dispose();
            _perfTitleFormat?.Dispose();
            _perfTitleFormat = null;
            _perfLabelFormat?.Dispose();
            _perfLabelFormat = null;
            _perfValueFormat?.Dispose();
            _perfValueFormat = null;
            _classicValueFormat?.Dispose();
            _classicValueFormat = null;
            _classicRpmFormat?.Dispose();
            _classicRpmFormat = null;
            _classicSpeedFormat?.Dispose();
            _classicSpeedFormat = null;
            _classicGearFormat?.Dispose();
            _classicGearFormat = null;
            _classicLabelFormat?.Dispose();
            _classicLabelFormat = null;
            _classicLabel15Format?.Dispose();
            _classicLabel15Format = null;
            _classicUnit15Format?.Dispose();
            _classicUnit15Format = null;
            _tireLabelFormat?.Dispose();
            _tireLabelFormat = null;
            _tireTempFormat?.Dispose();
            _tireTempFormat = null;
            _tirePctLeftFormat?.Dispose();
            _tirePctLeftFormat = null;
            _tirePctRightFormat?.Dispose();
            _tirePctRightFormat = null;
            _hintTitleFormat?.Dispose();
            _hintTitleFormat = null;
            _hintSmallFormat?.Dispose();
            _hintSmallFormat = null;
            _customFonts?.Dispose();
            _dwrite?.Dispose();
            _shiftLearner.Dispose();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException
            or SharpGenException
            or System.IO.IOException
            or ObjectDisposedException)
        {
            ForzaOverlay.Core.Logging.Diagnostics.Write("GPU 场景释放失败: " + ex);
        }
    }
}
