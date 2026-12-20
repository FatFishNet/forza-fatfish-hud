namespace ForzaOverlay.Core.Configuration;

/// <summary>按键可视化样式。</summary>
/// <remarks>
/// ⚠️ 编号从 2 起，**不要占用 1** —— 与 <see cref="HudShiftHintStyle"/> 同一条规矩：
/// 存量用户配置里可能残留废弃值 1，将来若把新样式定义成 1，那些用户会静默变成新样式。
/// <see cref="SettingsStore.Normalize"/> 会把未定义值统一归到 <see cref="Neon"/>。
/// </remarks>
public enum HudKeyVizStyle
{
    Neon = 2,
    Nailong = 3,
    BigFish = 4,
    Retro = 5,
    WarmGray = 6,
    Rose = 7,
    Apricot = 8,
}
