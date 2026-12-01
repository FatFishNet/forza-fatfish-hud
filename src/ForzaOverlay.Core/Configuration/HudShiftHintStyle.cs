namespace ForzaOverlay.Core.Configuration;

/// <summary>换挡提示样式；仅手动挡玩家使用，依赖红区校正。</summary>
/// <remarks>
/// <para>
/// 2026-12-01 删除了遗留的 `Vtec = 1`：它在设置下拉里从来没有对应项
/// （下拉只有「关闭」/「4灯提示」两项，映射是 `== Rgb3 ? 1 : 0`），
/// 全项目也没有任何绘制代码引用它 —— 是个写了枚举值却没实现的幽灵项。
/// </para>
/// <para>
/// ⚠️ **不要重新占用 1 这个值**。存量用户配置里如果写着 `"ShiftHintStyle": 1`，
/// 而将来某个新样式又定义成 1，那些用户会**静默变成新样式**却毫不知情。
/// <see cref="SettingsStore"/> 现在把越界/废弃值统一归到 <see cref="Off"/>。
/// 新增样式请从 3 起编号，并在设置下拉同步加项。
/// </para>
/// </remarks>
public enum HudShiftHintStyle
{
    Off = 0,

    Rgb3 = 2,
}
