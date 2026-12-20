using System.Numerics;
using ForzaOverlay.Core.Configuration;
using ForzaOverlay.Core.Telemetry;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;

namespace ForzaOverlay.App.Rendering;

/// <summary>
/// 按键可视化 · 复古灰白：米白常规键（含离合）+ 红色长键（原型 <c>design/panels/按键可视化-复古灰白.html</c>）。
/// 按下时顶面下沉 5px 并变深，底座不动。
/// </summary>
internal sealed class KeyVizRetroScene : IDisposable
{
    private const float BaseWidth = KeyVizShared.BaseWidth;
    private const float LabelSize = 28f;
    private const float PressedOffsetY = 5f;

    private readonly record struct KeyColors(Color4 Face, Color4 FaceDown, Color4 Base, Color4 Ink);

    private static readonly KeyColors LightKey = new(
        new Color4(0xE6 / 255f, 0xE1 / 255f, 0xD6 / 255f, 1f),
        new Color4(0xD3 / 255f, 0xCC / 255f, 0xBE / 255f, 1f),
        new Color4(0xB9 / 255f, 0xB3 / 255f, 0xA4 / 255f, 1f),
        new Color4(0x2B / 255f, 0x2B / 255f, 0x2B / 255f, 1f));

    // 离合键原为深灰（顶面 #4A4A4D / 底座 #2C2C2E），压沥青路面上外框对比只有 1.23~1.29:1，看着比旁键小。
    // 2026-12-20 用户选定改为米白同款，保留 DarkKey 名称只为标明它是离合键（对应原型 k-dark）。
    private static readonly KeyColors DarkKey = LightKey;

    private static readonly KeyColors RedKey = new(
        new Color4(0xD3 / 255f, 0x2F / 255f, 0x2F / 255f, 1f),
        new Color4(0xB9 / 255f, 0x26 / 255f, 0x26 / 255f, 1f),
        new Color4(0x9E / 255f, 0x1F / 255f, 0x1F / 255f, 1f),
        new Color4(1f, 1f, 1f, 1f));

    private static readonly KeyColors[] KeyColorSets =
    [
        DarkKey,
        LightKey,
        LightKey,
        LightKey,
        RedKey,
        LightKey,
        LightKey,
        LightKey,
    ];

    private static readonly Vector2[] LabelCenters =
    [
        new(90f, 71f),
        new(224f, 71f),
        new(358f, 71f),
        default,
        new(224f, 177f),
        default,
        default,
        default,
    ];

    private static readonly Vector2[] LabelBoxes =
    [
        new(120f, 40f),
        new(120f, 40f),
        new(120f, 40f),
        default,
        new(376f, 48f),
        default,
        default,
        default,
    ];

    private static readonly Vector2[][] Glyphs =
    [
        [],
        [],
        [],
        [new(568f, 59f), new(579f, 80f), new(557f, 80f)],
        [],
        [new(462f, 177f), new(483f, 166f), new(483f, 188f)],
        [new(568f, 189f), new(579f, 168f), new(557f, 168f)],
        [new(674f, 177f), new(653f, 166f), new(653f, 188f)],
    ];

    private readonly IDWriteFactory? _dwrite;
    private IDWriteTextFormat? _labelFormat;
    private IDWriteTextLayout?[] _labelLayouts = [];
    private ID2D1PathGeometry?[] _glyphGeometries = [];
    private readonly HudBrushCache _brushes = new();
    private bool _disposed;

    internal KeyVizRetroScene(IDWriteFactory? dwrite)
    {
        _dwrite = dwrite;
        CreateTextResources();
    }

    private void CreateTextResources()
    {
        if (_dwrite is null)
        {
            return;
        }

        _labelFormat = _dwrite.CreateTextFormat(
            "Microsoft YaHei UI", null, FontWeight.Bold, FontStyle.Normal, FontStretch.Normal, LabelSize, "zh-CN");
        _labelFormat.TextAlignment = TextAlignment.Center;
        _labelFormat.ParagraphAlignment = ParagraphAlignment.Center;
        _labelFormat.WordWrapping = WordWrapping.NoWrap;

        IDWriteTextLayout?[] layouts = new IDWriteTextLayout?[KeyVizShared.Keys.Length];
        layouts[0] = CreateSpacedLayout("离合", LabelBoxes[0]);
        layouts[1] = CreateSpacedLayout("升档", LabelBoxes[1]);
        layouts[2] = CreateSpacedLayout("降档", LabelBoxes[2]);
        layouts[4] = CreateSpacedLayout("—— 手刹 ——", LabelBoxes[4]);
        _labelLayouts = layouts;
    }

    private IDWriteTextLayout? CreateSpacedLayout(string text, Vector2 box)
    {
        if (_dwrite is null || _labelFormat is null)
        {
            return null;
        }

        IDWriteTextLayout layout = _dwrite.CreateTextLayout(text, _labelFormat, box.X, box.Y);
        // 原型 letter-spacing: 2px；SetCharacterSpacing 的单位换算按 22px 标定为 0.844px/单位，
        // 字号变到 28px 时按字号等比换算（与 AltezzaScene 的标定口径一致）。
        float unitsPerPx = 0.844f * (LabelSize / 22f);
        float spacingUnits = 2f / unitsPerPx;
        IDWriteTextLayout1? layout1 = layout.QueryInterfaceOrNull<IDWriteTextLayout1>();
        if (layout1 is not null)
        {
            layout1.SetCharacterSpacing(0f, spacingUnits, 0f, new TextRange(0, (uint)text.Length));
            layout1.Dispose();
        }

        return layout;
    }

    internal void Draw(
        ID2D1RenderTarget target,
        HudModuleLayout layout,
        in ForzaDataPacket packet,
        bool hasPacket,
        bool upKeyDown,
        bool downKeyDown,
        int viewportX,
        int viewportY,
        int viewportWidth,
        int viewportHeight)
    {
        if (_disposed)
        {
            return;
        }

        EnsureGlyphGeometries(target.Factory);

        float widthRatio = layout.WidthRatio > 0 ? (float)layout.WidthRatio : 0.30f;
        float scale = Math.Clamp(widthRatio * viewportWidth / BaseWidth, 0.05f, 20f);
        float left = viewportX + (float)(layout.X * viewportWidth);
        float top = viewportY + (float)(layout.Y * viewportHeight);
        Matrix3x2 baseTransform = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(left, top);
        target.Transform = baseTransform;
        KeyVizKeyState state = KeyVizShared.ReadState(packet, hasPacket, upKeyDown, downKeyDown);

        for (int i = 0; i < KeyVizShared.Keys.Length; i++)
        {
            KeyVizKeyRect key = KeyVizShared.Keys[i];
            KeyColors colors = KeyColorSets[i];
            bool down = state[i];
            float offsetY = down ? PressedOffsetY : 0f;

            target.FillRoundedRectangle(
                new RoundedRectangle(new System.Drawing.RectangleF(key.X, key.Y, key.W, key.H), 8f, 8f),
                GetBrush(target, colors.Base));

            target.FillRoundedRectangle(
                new RoundedRectangle(
                    new System.Drawing.RectangleF(key.X + 6f, key.Y + 4f + offsetY, key.W - 12f, key.H - 8f),
                    6f,
                    6f),
                GetBrush(target, down ? colors.FaceDown : colors.Face));

            if (_labelLayouts[i] is IDWriteTextLayout labelLayout)
            {
                Vector2 center = LabelCenters[i];
                Vector2 box = LabelBoxes[i];
                target.DrawTextLayout(
                    new Vector2(center.X - (box.X / 2f), center.Y - (box.Y / 2f) + offsetY),
                    labelLayout,
                    GetBrush(target, colors.Ink));
            }

            if (Glyphs[i].Length > 0 && _glyphGeometries[i] is ID2D1PathGeometry glyph)
            {
                if (offsetY != 0f)
                {
                    target.Transform = Matrix3x2.CreateTranslation(0f, offsetY) * baseTransform;
                }

                target.FillGeometry(glyph, GetBrush(target, colors.Ink));
                target.Transform = baseTransform;
            }
        }
    }

    private void EnsureGlyphGeometries(ID2D1Factory factory)
    {
        if (_glyphGeometries.Length == Glyphs.Length)
        {
            return;
        }

        ID2D1PathGeometry?[] geometries = new ID2D1PathGeometry?[Glyphs.Length];
        for (int i = 0; i < Glyphs.Length; i++)
        {
            if (Glyphs[i].Length == 0)
            {
                continue;
            }

            ID2D1PathGeometry geometry = factory.CreatePathGeometry();
            using (ID2D1GeometrySink sink = geometry.Open())
            {
                sink.BeginFigure(Glyphs[i][0], FigureBegin.Filled);
                for (int p = 1; p < Glyphs[i].Length; p++)
                {
                    sink.AddLine(Glyphs[i][p]);
                }

                sink.EndFigure(FigureEnd.Closed);
                sink.Close();
            }

            geometries[i] = geometry;
        }

        _glyphGeometries = geometries;
    }

    private ID2D1SolidColorBrush GetBrush(ID2D1RenderTarget target, Color4 color)
        => _brushes.Get(target, color);

    private void DisposeTextResources()
    {
        foreach (IDWriteTextLayout? layout in _labelLayouts)
        {
            layout?.Dispose();
        }

        _labelLayouts = [];
        _labelFormat?.Dispose();
        _labelFormat = null;
    }

    private void DisposeGlyphGeometries()
    {
        foreach (ID2D1PathGeometry? geometry in _glyphGeometries)
        {
            geometry?.Dispose();
        }

        _glyphGeometries = [];
    }

    internal void InvalidateDeviceResources()
    {
        _brushes.Dispose();
        DisposeGlyphGeometries();
        DisposeTextResources();
        CreateTextResources();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _brushes.Dispose();
        DisposeGlyphGeometries();
        DisposeTextResources();
    }
}
