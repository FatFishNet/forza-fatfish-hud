using System.Numerics;
using System.Runtime.InteropServices;
using ForzaOverlay.Core.Configuration;
using ForzaOverlay.Core.Telemetry;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;

namespace ForzaOverlay.App.Rendering;

/// <summary>
/// 按键可视化 · 霓虹家族：VFD 绿单色键帽（按下反白并外发光），以及三个浅底换色变体（暖灰 / 浅粉 / 浅杏，无外发光）。
/// <para>
/// 几何直接取原型 <c>temp/按键可视化-霓虹.html</c> 的 SVG 坐标（viewBox 740×254，1:1 不缩放），
/// 因此对外基准就是 <see cref="BaseWidth"/> × <see cref="BaseHeight"/>。
/// </para>
/// <para>
/// 数据来源分两类：踏板 / 转向 / 离合 / 手刹走遥测（`Accel` / `Brake` / `Steer` / `Clutch` / `HandBrake`），
/// 升档与降档遥测里没有字段，只能读玩家绑定的物理键（`GetAsyncKeyState`）。
/// </para>
/// </summary>
internal sealed class KeyVizNeonScene : IDisposable
{
    /// <summary>对外基准宽：原型 SVG viewBox 宽。</summary>
    internal const float BaseWidth = 740f;

    /// <summary>对外基准高：原型 SVG viewBox 高。</summary>
    internal const float BaseHeight = 254f;

    private const float KeyRadius = 12f;
    private const float KeyStrokeWidth = 2f;
    private const float ArrowStrokeWidth = 5.5f;
    private const float LabelSize = 30f;

    /// <summary>踏板类判「按下」的门限；遥测是 0~1。</summary>
    private const float PedalOnThreshold = 0.05f;

    /// <summary>方向盘左右判定的死区；`Steer` 是 −1~1。</summary>
    private const float SteerOnThreshold = 0.12f;

    // ── 颜色：全部取自原型调色板（见 KeyVizNeonPalette）──

    private enum Glyph
    {
        None,
        Up,
        Left,
        Down,
        Right,
    }

    private readonly record struct KeySpec(float X, float Y, float W, float H, string? Label, Glyph Glyph);

    /// <summary>原型 <c>&lt;g class="key"&gt;</c> 的坐标与内容，顺序即绘制顺序。</summary>
    private static readonly KeySpec[] Keys =
    [
        new(30f, 30f, 120f, 88f, "离合", Glyph.None),
        new(164f, 30f, 120f, 88f, "升档", Glyph.None),
        new(298f, 30f, 120f, 88f, "降档", Glyph.None),
        new(526f, 30f, 84f, 88f, null, Glyph.Up),
        new(30f, 136f, 388f, 88f, "—— 手刹 ——", Glyph.None),
        new(432f, 136f, 84f, 88f, null, Glyph.Left),
        new(526f, 136f, 84f, 88f, null, Glyph.Down),
        new(620f, 136f, 84f, 88f, null, Glyph.Right),
    ];

    private readonly IDWriteFactory? _dwrite;
    private readonly KeyVizNeonPalette _palette;
    private IDWriteTextFormat? _labelFormat;
    private IDWriteTextLayout?[] _labelLayouts = [];
    private ID2D1StrokeStyle? _roundStroke;
    private readonly HudBrushCache _brushes = new();
    private bool _disposed;

    internal KeyVizNeonScene(IDWriteFactory? dwrite, KeyVizNeonPalette palette)
    {
        _dwrite = dwrite;
        _palette = palette;

        if (_dwrite is not null)
        {
            _labelFormat = _dwrite.CreateTextFormat(
                "Microsoft YaHei UI", null, FontWeight.Bold, FontStyle.Normal, FontStretch.Normal, LabelSize, "zh-CN");
            _labelFormat.TextAlignment = TextAlignment.Center;
            _labelFormat.ParagraphAlignment = ParagraphAlignment.Center;
            _labelFormat.WordWrapping = WordWrapping.NoWrap;
            CreateLabelLayouts();
        }
    }

    /// <summary>
    /// 4 个标签是静态文字，布局在构造期建一次就够。
    /// <para>
    /// 每帧调 <c>DrawText</c> 会让 Direct2D 内部重建 <c>IDWriteTextLayout</c>；
    /// 预建布局后每帧只剩一次 <c>DrawTextLayout</c>，也不再产生托管分配。
    /// </para>
    /// </summary>
    private void CreateLabelLayouts()
    {
        if (_dwrite is null || _labelFormat is null)
        {
            return;
        }

        IDWriteTextLayout?[] layouts = new IDWriteTextLayout?[Keys.Length];
        for (int i = 0; i < Keys.Length; i++)
        {
            if (Keys[i].Label is string label)
            {
                layouts[i] = _dwrite.CreateTextLayout(label, _labelFormat, Keys[i].W, Keys[i].H);
            }
        }

        _labelLayouts = layouts;
    }

    /// <summary>读物理键状态（高位为 1 表示按下）。只在游戏前台画 HUD 时调用。</summary>
    internal static bool IsKeyDown(int virtualKey)
    {
        return virtualKey > 0 && (GetAsyncKeyState(virtualKey) & 0x8000) != 0;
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

        float widthRatio = layout.WidthRatio > 0 ? (float)layout.WidthRatio : 0.30f;
        float scale = Math.Clamp(widthRatio * viewportWidth / BaseWidth, 0.05f, 20f);
        float left = viewportX + (float)(layout.X * viewportWidth);
        float top = viewportY + (float)(layout.Y * viewportHeight);

        target.Transform = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(left, top);

        bool clutch = hasPacket && packet.ClutchNormalized > PedalOnThreshold;
        bool handbrake = hasPacket && packet.HandBrakeNormalized > PedalOnThreshold;
        bool throttle = hasPacket && packet.ThrottleNormalized > PedalOnThreshold;
        bool brake = hasPacket && packet.BrakeNormalized > PedalOnThreshold;
        float steer = hasPacket ? packet.SteerNormalized : 0f;
        bool steerLeft = steer <= -SteerOnThreshold;
        bool steerRight = steer >= SteerOnThreshold;

        // 与原型键位一一对应：clutch / up / down / ↑ / handbrake / ← / ↓ / →
        for (int i = 0; i < Keys.Length; i++)
        {
            KeySpec key = Keys[i];
            bool down = i switch
            {
                0 => clutch,
                1 => upKeyDown,
                2 => downKeyDown,
                3 => throttle,
                4 => handbrake,
                5 => steerLeft,
                6 => brake,
                7 => steerRight,
                _ => false,
            };
            DrawKeyBackground(target, key, down);

            if (_labelLayouts[i] is IDWriteTextLayout labelLayout)
            {
                ID2D1SolidColorBrush labelBrush = GetBrush(target, down ? _palette.DownText : _palette.KeyText);
                target.DrawTextLayout(new Vector2(key.X, key.Y), labelLayout, labelBrush);
            }
            else if (key.Glyph != Glyph.None)
            {
                DrawGlyph(target, key, down);
            }
        }
    }

    private void DrawKeyBackground(ID2D1RenderTarget target, KeySpec key, bool down)
    {
        RoundedRectangle rect = new(
            new System.Drawing.RectangleF(key.X, key.Y, key.W, key.H), KeyRadius, KeyRadius);

        if (down && _palette.HasGlow)
        {
            // Direct2D 没有 drop-shadow，用两层低透明度描边模拟外发光。
            System.Drawing.RectangleF outerRect = new(key.X - 4f, key.Y - 4f, key.W + 8f, key.H + 8f);
            target.DrawRoundedRectangle(
                new RoundedRectangle(outerRect, KeyRadius + 4f, KeyRadius + 4f),
                GetBrush(target, _palette.GlowOuter),
                8f);
            System.Drawing.RectangleF innerRect = new(key.X - 2f, key.Y - 2f, key.W + 4f, key.H + 4f);
            target.DrawRoundedRectangle(
                new RoundedRectangle(innerRect, KeyRadius + 2f, KeyRadius + 2f),
                GetBrush(target, _palette.GlowInner),
                4f);
        }

        target.FillRoundedRectangle(rect, GetBrush(target, down ? _palette.DownFill : _palette.KeyFill));
        target.DrawRoundedRectangle(rect, GetBrush(target, down ? _palette.DownStroke : _palette.KeyStroke), KeyStrokeWidth);
    }

    private void DrawGlyph(ID2D1RenderTarget target, KeySpec key, bool down)
    {
        ID2D1SolidColorBrush brush = GetBrush(target, down ? _palette.DownText : _palette.KeyText);
        ID2D1StrokeStyle? stroke = RoundStroke(target);

        // 坐标直接取原型 SVG 的 path（箭头都是「竖/横线 + 两条斜线」）。
        switch (key.Glyph)
        {
            case Glyph.Up:
                Line(target, brush, stroke, 568f, 58f, 568f, 90f);
                Line(target, brush, stroke, 554f, 71f, 568f, 57f);
                Line(target, brush, stroke, 568f, 57f, 582f, 71f);
                break;
            case Glyph.Left:
                Line(target, brush, stroke, 490f, 180f, 458f, 180f);
                Line(target, brush, stroke, 471f, 166f, 457f, 180f);
                Line(target, brush, stroke, 457f, 180f, 471f, 194f);
                break;
            case Glyph.Down:
                Line(target, brush, stroke, 568f, 164f, 568f, 196f);
                Line(target, brush, stroke, 554f, 183f, 568f, 197f);
                Line(target, brush, stroke, 568f, 197f, 582f, 183f);
                break;
            case Glyph.Right:
                Line(target, brush, stroke, 646f, 180f, 678f, 180f);
                Line(target, brush, stroke, 665f, 166f, 679f, 180f);
                Line(target, brush, stroke, 679f, 180f, 665f, 194f);
                break;
        }
    }

    private static void Line(
        ID2D1RenderTarget target,
        ID2D1Brush brush,
        ID2D1StrokeStyle? stroke,
        float x1,
        float y1,
        float x2,
        float y2)
    {
        target.DrawLine(new Vector2(x1, y1), new Vector2(x2, y2), brush, ArrowStrokeWidth, stroke);
    }

    private ID2D1SolidColorBrush GetBrush(ID2D1RenderTarget target, Color4 color)
        => _brushes.Get(target, color);

    private ID2D1StrokeStyle? RoundStroke(ID2D1RenderTarget target)
    {
        _roundStroke ??= target.Factory.CreateStrokeStyle(
            new StrokeStyleProperties { StartCap = CapStyle.Round, EndCap = CapStyle.Round });
        return _roundStroke;
    }

    /// <summary>设备资源失效时释放与渲染目标绑定的资源；文字格式也随工厂重建。</summary>
    internal void InvalidateDeviceResources()
    {
        _brushes.Dispose();
        _roundStroke?.Dispose();
        _roundStroke = null;
        DisposeLabelLayouts();
        _labelFormat?.Dispose();
        _labelFormat = null;

        if (_dwrite is not null)
        {
            _labelFormat = _dwrite.CreateTextFormat(
                "Microsoft YaHei UI", null, FontWeight.Bold, FontStyle.Normal, FontStretch.Normal, LabelSize, "zh-CN");
            _labelFormat.TextAlignment = TextAlignment.Center;
            _labelFormat.ParagraphAlignment = ParagraphAlignment.Center;
            _labelFormat.WordWrapping = WordWrapping.NoWrap;
            CreateLabelLayouts();
        }
    }

    private void DisposeLabelLayouts()
    {
        foreach (IDWriteTextLayout? layout in _labelLayouts)
        {
            layout?.Dispose();
        }

        _labelLayouts = [];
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
        DisposeLabelLayouts();
        _labelFormat?.Dispose();
        _labelFormat = null;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);
}
