using Vortice.Mathematics;

namespace ForzaOverlay.App.Rendering;

/// <summary>
/// 按键可视化 · 霓虹家族调色板。霓虹本体带按下外发光；暖灰 / 浅粉 / 浅杏是浅底变体，只换色、不做外发光。
/// 颜色取自原型 <c>temp/按键可视化-*.html</c> 的 <c>:root</c> 变量。
/// </summary>
internal readonly record struct KeyVizNeonPalette(
    Color4 KeyFill,
    Color4 KeyStroke,
    Color4 KeyText,
    Color4 DownFill,
    Color4 DownStroke,
    Color4 DownText,
    Color4 GlowOuter,
    Color4 GlowInner,
    bool HasGlow)
{
    /// <summary>霓虹（原型 <c>--neon #4dffc3</c> / <c>--bg #0b0908</c> / <c>--ink #06120f</c>）。</summary>
    internal static readonly KeyVizNeonPalette Neon = new(
        new Color4(10 / 255f, 16 / 255f, 14 / 255f, 0.72f),
        new Color4(0x4D / 255f, 0xFF / 255f, 0xC3 / 255f, 0.28f),
        new Color4(0x4D / 255f, 0xFF / 255f, 0xC3 / 255f, 0.55f),
        new Color4(0x4D / 255f, 0xFF / 255f, 0xC3 / 255f, 0.30f),
        new Color4(1f, 1f, 1f, 1f),
        new Color4(0x06 / 255f, 0x12 / 255f, 0x0F / 255f, 1f),
        new Color4(0x4D / 255f, 0xFF / 255f, 0xC3 / 255f, 0.10f),
        new Color4(0x4D / 255f, 0xFF / 255f, 0xC3 / 255f, 0.22f),
        true);

    /// <summary>暖灰：键帽 #fbfaf8 / 描边 #d6cfc5 / 文字 #4b443c / 按下 #4b443c + 白字。</summary>
    internal static readonly KeyVizNeonPalette WarmGray = new(
        new Color4(0xFB / 255f, 0xFA / 255f, 0xF8 / 255f, 1f),
        new Color4(0xD6 / 255f, 0xCF / 255f, 0xC5 / 255f, 1f),
        new Color4(0x4B / 255f, 0x44 / 255f, 0x3C / 255f, 1f),
        new Color4(0x4B / 255f, 0x44 / 255f, 0x3C / 255f, 1f),
        new Color4(0x4B / 255f, 0x44 / 255f, 0x3C / 255f, 1f),
        new Color4(1f, 1f, 1f, 1f),
        default,
        default,
        false);

    /// <summary>浅粉：键帽 #fff8f8 / 描边 #e6cfcf / 文字 #6b4046 / 按下 #c0576b + 白字。</summary>
    internal static readonly KeyVizNeonPalette Rose = new(
        new Color4(0xFF / 255f, 0xF8 / 255f, 0xF8 / 255f, 1f),
        new Color4(0xE6 / 255f, 0xCF / 255f, 0xCF / 255f, 1f),
        new Color4(0x6B / 255f, 0x40 / 255f, 0x46 / 255f, 1f),
        new Color4(0xC0 / 255f, 0x57 / 255f, 0x6B / 255f, 1f),
        new Color4(0xC0 / 255f, 0x57 / 255f, 0x6B / 255f, 1f),
        new Color4(1f, 1f, 1f, 1f),
        default,
        default,
        false);

    /// <summary>浅杏：键帽 #fff9f3 / 描边 #e9d1be / 文字 #6b4630 / 按下 #cf7438 + 白字。</summary>
    internal static readonly KeyVizNeonPalette Apricot = new(
        new Color4(0xFF / 255f, 0xF9 / 255f, 0xF3 / 255f, 1f),
        new Color4(0xE9 / 255f, 0xD1 / 255f, 0xBE / 255f, 1f),
        new Color4(0x6B / 255f, 0x46 / 255f, 0x30 / 255f, 1f),
        new Color4(0xCF / 255f, 0x74 / 255f, 0x38 / 255f, 1f),
        new Color4(0xCF / 255f, 0x74 / 255f, 0x38 / 255f, 1f),
        new Color4(1f, 1f, 1f, 1f),
        default,
        default,
        false);
}
