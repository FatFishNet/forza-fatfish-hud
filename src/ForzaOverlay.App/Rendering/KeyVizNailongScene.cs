using System.Numerics;
using ForzaOverlay.Core.Configuration;
using ForzaOverlay.Core.Telemetry;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;

namespace ForzaOverlay.App.Rendering;

/// <summary>
/// 按键可视化 · 奶龙：黄底圆角键帽 + 表情（原型 <c>design/panels/按键可视化-奶龙.html</c>，viewBox 740×254）。
/// </summary>
internal sealed class KeyVizNailongScene : IDisposable
{
    private const float BaseWidth = KeyVizShared.BaseWidth;
    private const float KeyScaleDown = 0.95f;
    private const float LabelSize = 24f;
    private const float BigLabelSize = 30f;

    // ── 颜色：全部取自原型 ──
    private static readonly Color4 Skin = new(0xFF / 255f, 0xC8 / 255f, 0x3D / 255f, 1f);
    private static readonly Color4 SkinDown = new(0xF5 / 255f, 0xA6 / 255f, 0x23 / 255f, 1f);
    private static readonly Color4 Line = new(0x7A / 255f, 0x4A / 255f, 0x21 / 255f, 1f);
    private static readonly Color4 Ink = new(0x5A / 255f, 0x34 / 255f, 0x15 / 255f, 1f);
    private static readonly Color4 Belly = new(0xFF / 255f, 0xF3 / 255f, 0xD6 / 255f, 1f);
    private static readonly Color4 Pad = new(0xF7 / 255f, 0xA6 / 255f, 0xB0 / 255f, 1f);
    private static readonly Color4 PadLine = new(0xE0 / 255f, 0x7A / 255f, 0x8C / 255f, 1f);
    private static readonly Color4 PadDown = new(0xF0 / 255f, 0x60 / 255f, 0x7F / 255f, 1f);
    private static readonly Color4 Iris = new(0x2F / 255f, 0xA8 / 255f, 0x4F / 255f, 1f);
    private static readonly Color4 Pupil = new(0x1B / 255f, 0x1B / 255f, 0x1B / 255f, 1f);
    private static readonly Color4 Sclera = new(1f, 1f, 1f, 1f);
    private static readonly Color4 MouthFill = new(0x8C / 255f, 0x2F / 255f, 0x39 / 255f, 1f);
    private static readonly Color4 Cheek = new(0xF7 / 255f, 0xA6 / 255f, 0xB0 / 255f, 0.8f);

    private static readonly Vector2[] LabelCenters =
    [
        new(90f, 100f),
        new(224f, 100f),
        new(358f, 100f),
        default,
        new(226f, 180f),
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
        new(260f, 48f),
        default,
        default,
        default,
    ];

    private readonly IDWriteFactory? _dwrite;
    private IDWriteTextFormat? _labelFormat;
    private IDWriteTextFormat? _bigLabelFormat;
    private IDWriteTextLayout?[] _labelLayouts = [];
    private ID2D1StrokeStyle? _roundStroke;
    private ID2D1PathGeometry? _happyMouth;
    private ID2D1PathGeometry? _smileLeft;
    private ID2D1PathGeometry? _smileRight;
    private ID2D1PathGeometry? _eyelidLeft;
    private ID2D1PathGeometry? _eyelidRight;
    private ID2D1PathGeometry? _downMouth;
    private ID2D1PathGeometry? _handMouth;
    private readonly HudBrushCache _brushes = new();
    private bool _disposed;

    internal KeyVizNailongScene(IDWriteFactory? dwrite)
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

        _labelFormat = CreateLabelFormat(LabelSize);
        _bigLabelFormat = CreateLabelFormat(BigLabelSize);

        IDWriteTextLayout?[] layouts = new IDWriteTextLayout?[KeyVizShared.Keys.Length];
        if (_labelFormat is not null)
        {
                layouts[0] = _dwrite.CreateTextLayout("离合", _labelFormat, LabelBoxes[0].X, LabelBoxes[0].Y);
                layouts[1] = _dwrite.CreateTextLayout("升档", _labelFormat, LabelBoxes[1].X, LabelBoxes[1].Y);
                layouts[2] = _dwrite.CreateTextLayout("降档", _labelFormat, LabelBoxes[2].X, LabelBoxes[2].Y);
        }

        if (_bigLabelFormat is not null)
        {
                layouts[4] = _dwrite.CreateTextLayout("— 手刹 —", _bigLabelFormat, LabelBoxes[4].X, LabelBoxes[4].Y);
        }

        _labelLayouts = layouts;
    }

    private IDWriteTextFormat CreateLabelFormat(float size)
    {
        IDWriteTextFormat format = _dwrite!.CreateTextFormat(
            "Microsoft YaHei UI", null, FontWeight.Bold, FontStyle.Normal, FontStretch.Normal, size, "zh-CN");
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

        EnsureGeometries(target.Factory);

        float widthRatio = layout.WidthRatio > 0 ? (float)layout.WidthRatio : 0.30f;
        float scale = Math.Clamp(widthRatio * viewportWidth / BaseWidth, 0.05f, 20f);
        float left = viewportX + (float)(layout.X * viewportWidth);
        float top = viewportY + (float)(layout.Y * viewportHeight);
        Matrix3x2 baseTransform = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(left, top);
        KeyVizKeyState state = KeyVizShared.ReadState(packet, hasPacket, upKeyDown, downKeyDown);

        for (int i = 0; i < KeyVizShared.Keys.Length; i++)
        {
            KeyVizKeyRect key = KeyVizShared.Keys[i];
            bool down = state[i];
            target.Transform = down ? KeyScaleTransform(key, baseTransform) : baseTransform;

            RoundedRectangle cap = new(
                new System.Drawing.RectangleF(key.X, key.Y, key.W, key.H), 18f, 18f);
            target.FillRoundedRectangle(cap, GetBrush(target, down ? SkinDown : Skin));
            target.DrawRoundedRectangle(cap, GetBrush(target, Line), 2.5f);

            switch (i)
            {
                case 0:
                    DrawClutchFace(target);
                    break;
                case 1:
                    DrawUpFace(target);
                    break;
                case 2:
                    DrawDownFace(target);
                    break;
                case 3:
                    DrawPaw(target, 568f, 86f, 20f, 15f, 551f, 62f, 568f, 55f, 585f, 62f, down);
                    break;
                case 4:
                    DrawHandbrakeFace(target);
                    break;
                case 5:
                    DrawPaw(target, 486f, 180f, 15f, 20f, 461f, 163f, 454f, 180f, 461f, 197f, down);
                    break;
                case 6:
                    DrawPaw(target, 568f, 170f, 20f, 15f, 551f, 194f, 568f, 201f, 585f, 194f, down);
                    break;
                case 7:
                    DrawPaw(target, 650f, 180f, 15f, 20f, 675f, 163f, 682f, 180f, 675f, 197f, down);
                    break;
            }

            if (_labelLayouts[i] is IDWriteTextLayout labelLayout)
            {
                Vector2 center = LabelCenters[i];
                Vector2 box = LabelBoxes[i];
                target.DrawTextLayout(
                    new Vector2(center.X - (box.X / 2f), center.Y - (box.Y / 2f)),
                    labelLayout,
                    GetBrush(target, Ink));
            }
        }

        target.Transform = baseTransform;
    }

    private static Matrix3x2 KeyScaleTransform(KeyVizKeyRect key, Matrix3x2 baseTransform)
    {
        Vector2 center = new(key.X + (key.W / 2f), key.Y + (key.H / 2f));
        return Matrix3x2.CreateTranslation(-center) * Matrix3x2.CreateScale(KeyScaleDown) * Matrix3x2.CreateTranslation(center) * baseTransform;
    }

    private void DrawClutchFace(ID2D1RenderTarget target)
    {
        DrawEye(target, 72f, 58f, 11f, 8f, 4.5f, 70f, 56f, 2f);
        DrawEye(target, 108f, 58f, 11f, 8f, 4.5f, 106f, 56f, 2f);
        DrawCheek(target, 50f, 76f, 9f, 5f);
        DrawCheek(target, 130f, 76f, 9f, 5f);
        DrawLine(target, 84f, 76f, 96f, 76f);
    }

    private void DrawUpFace(ID2D1RenderTarget target)
    {
        DrawGeometry(target, _smileLeft!, false);
        DrawGeometry(target, _smileRight!, false);
        DrawCheek(target, 184f, 76f, 9f, 5f);
        DrawCheek(target, 264f, 76f, 9f, 5f);
        DrawGeometry(target, _happyMouth!, true);
        target.FillEllipse(new Ellipse(new Vector2(224f, 80f), 7f, 4f), GetBrush(target, Pad));
    }

    private void DrawDownFace(ID2D1RenderTarget target)
    {
        DrawEye(target, 340f, 60f, 11f, 8f, 4.5f, 0f, 0f, 0f);
        DrawEye(target, 376f, 60f, 11f, 8f, 4.5f, 0f, 0f, 0f);
        target.FillGeometry(_eyelidLeft!, GetBrush(target, Skin));
        target.FillGeometry(_eyelidRight!, GetBrush(target, Skin));
        DrawLine(target, 328f, 58f, 352f, 58f);
        DrawLine(target, 364f, 58f, 388f, 58f);
        DrawLine(target, 330f, 46f, 350f, 50f);
        DrawLine(target, 386f, 46f, 366f, 50f);
        DrawCheek(target, 318f, 76f, 9f, 5f);
        DrawCheek(target, 398f, 76f, 9f, 5f);
        DrawGeometry(target, _downMouth!, false);
    }

    private void DrawHandbrakeFace(ID2D1RenderTarget target)
    {
        target.FillRoundedRectangle(
            new RoundedRectangle(new System.Drawing.RectangleF(114f, 154f, 224f, 52f), 26f, 26f),
            GetBrush(target, Belly));

        Matrix3x2 current = target.Transform;
        target.Transform = Matrix3x2.CreateRotation(-MathF.PI / 2f, new Vector2(78f, 180f)) * current;
        DrawEye(target, 63f, 170f, 9f, 6.5f, 3.5f, 61.5f, 168.5f, 1.5f);
        DrawEye(target, 93f, 170f, 9f, 6.5f, 3.5f, 91.5f, 168.5f, 1.5f);
        DrawCheek(target, 50f, 187f, 7f, 4f);
        DrawCheek(target, 106f, 187f, 7f, 4f);
        DrawGeometry(target, _handMouth!, false);
        target.Transform = current;
    }

    private void DrawPaw(
        ID2D1RenderTarget target,
        float cx,
        float cy,
        float rx,
        float ry,
        float t1x,
        float t1y,
        float t2x,
        float t2y,
        float t3x,
        float t3y,
        bool down)
    {
        ID2D1SolidColorBrush fill = GetBrush(target, down ? PadDown : Pad);
        ID2D1SolidColorBrush stroke = GetBrush(target, PadLine);
        target.FillEllipse(new Ellipse(new Vector2(cx, cy), rx, ry), fill);
        target.DrawEllipse(new Ellipse(new Vector2(cx, cy), rx, ry), stroke, 1.5f);
        DrawToe(target, t1x, t1y, fill, stroke);
        DrawToe(target, t2x, t2y, fill, stroke);
        DrawToe(target, t3x, t3y, fill, stroke);
    }

    private static void DrawToe(
        ID2D1RenderTarget target,
        float x,
        float y,
        ID2D1SolidColorBrush fill,
        ID2D1SolidColorBrush stroke)
    {
        Ellipse toe = new(new Vector2(x, y), 7f, 7f);
        target.FillEllipse(toe, fill);
        target.DrawEllipse(toe, stroke, 1.5f);
    }

    private void DrawEye(
        ID2D1RenderTarget target,
        float cx,
        float cy,
        float scleraR,
        float irisR,
        float pupilR,
        float hlX,
        float hlY,
        float hlR)
    {
        target.FillEllipse(new Ellipse(new Vector2(cx, cy), scleraR, scleraR), GetBrush(target, Sclera));
        target.FillEllipse(new Ellipse(new Vector2(cx, cy), irisR, irisR), GetBrush(target, Iris));
        target.FillEllipse(new Ellipse(new Vector2(cx, cy), pupilR, pupilR), GetBrush(target, Pupil));
        if (hlR > 0f)
        {
            target.FillEllipse(new Ellipse(new Vector2(hlX, hlY), hlR, hlR), GetBrush(target, Sclera));
        }
    }

    private void DrawCheek(ID2D1RenderTarget target, float cx, float cy, float rx, float ry)
    {
        target.FillEllipse(new Ellipse(new Vector2(cx, cy), rx, ry), GetBrush(target, Cheek));
    }

    private void DrawLine(ID2D1RenderTarget target, float x1, float y1, float x2, float y2)
    {
        target.DrawLine(
            new Vector2(x1, y1),
            new Vector2(x2, y2),
            GetBrush(target, Line),
            3f,
            RoundStroke(target));
    }

    private void DrawGeometry(ID2D1RenderTarget target, ID2D1Geometry geometry, bool filled)
    {
        if (filled)
        {
            target.FillGeometry(geometry, GetBrush(target, MouthFill));
            target.DrawGeometry(geometry, GetBrush(target, Line), 2.5f, RoundStroke(target));
        }
        else
        {
            target.DrawGeometry(geometry, GetBrush(target, Line), 3f, RoundStroke(target));
        }
    }

    private void EnsureGeometries(ID2D1Factory factory)
    {
        if (_happyMouth is not null)
        {
            return;
        }

        _happyMouth = BuildQuadratic(factory, new Vector2(212f, 72f), new Vector2(224f, 90f), new Vector2(236f, 72f), true);
        _smileLeft = BuildQuadratic(factory, new Vector2(198f, 64f), new Vector2(206f, 50f), new Vector2(214f, 64f), false);
        _smileRight = BuildQuadratic(factory, new Vector2(234f, 64f), new Vector2(242f, 50f), new Vector2(250f, 64f), false);
        _eyelidLeft = BuildQuadratic(factory, new Vector2(328f, 58f), new Vector2(340f, 46f), new Vector2(352f, 58f), true);
        _eyelidRight = BuildQuadratic(factory, new Vector2(364f, 58f), new Vector2(376f, 46f), new Vector2(388f, 58f), true);
        _downMouth = BuildQuadratic(factory, new Vector2(348f, 80f), new Vector2(358f, 72f), new Vector2(368f, 80f), false);
        _handMouth = BuildQuadratic(factory, new Vector2(70f, 186f), new Vector2(78f, 194f), new Vector2(86f, 186f), false);
    }

    private static ID2D1PathGeometry BuildQuadratic(
        ID2D1Factory factory,
        Vector2 start,
        Vector2 control,
        Vector2 end,
        bool closed)
    {
        ID2D1PathGeometry geometry = factory.CreatePathGeometry();
        using (ID2D1GeometrySink sink = geometry.Open())
        {
            sink.BeginFigure(start, closed ? FigureBegin.Filled : FigureBegin.Hollow);
            sink.AddQuadraticBezier(new QuadraticBezierSegment { Point1 = control, Point2 = end });
            sink.EndFigure(closed ? FigureEnd.Closed : FigureEnd.Open);
            sink.Close();
        }

        return geometry;
    }

    private ID2D1SolidColorBrush GetBrush(ID2D1RenderTarget target, Color4 color)
        => _brushes.Get(target, color);

    private ID2D1StrokeStyle? RoundStroke(ID2D1RenderTarget target)
    {
        _roundStroke ??= target.Factory.CreateStrokeStyle(new StrokeStyleProperties
        {
            StartCap = CapStyle.Round,
            EndCap = CapStyle.Round,
            LineJoin = LineJoin.Round,
        });
        return _roundStroke;
    }

    private void DisposeTextResources()
    {
        foreach (IDWriteTextLayout? layout in _labelLayouts)
        {
            layout?.Dispose();
        }

        _labelLayouts = [];
        _labelFormat?.Dispose();
        _labelFormat = null;
        _bigLabelFormat?.Dispose();
        _bigLabelFormat = null;
    }

    private void DisposeGeometries()
    {
        _happyMouth?.Dispose();
        _happyMouth = null;
        _smileLeft?.Dispose();
        _smileLeft = null;
        _smileRight?.Dispose();
        _smileRight = null;
        _eyelidLeft?.Dispose();
        _eyelidLeft = null;
        _eyelidRight?.Dispose();
        _eyelidRight = null;
        _downMouth?.Dispose();
        _downMouth = null;
        _handMouth?.Dispose();
        _handMouth = null;
    }

    internal void InvalidateDeviceResources()
    {
        _brushes.Dispose();
        _roundStroke?.Dispose();
        _roundStroke = null;
        DisposeGeometries();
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
        _roundStroke?.Dispose();
        _roundStroke = null;
        DisposeGeometries();
        DisposeTextResources();
    }
}
