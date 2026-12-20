namespace ForzaOverlay.Core.Configuration;

public sealed class HudLayoutProfile
{
    public HudModuleLayout PerformanceLayout { get; set; } = HudLayoutDefaults.PerformanceDefault();

    public HudModuleLayout FestivalLayout { get; set; } = HudLayoutDefaults.FestivalDefault();

    public HudModuleLayout ShiftTreeLayout { get; set; } = HudLayoutDefaults.ShiftTreeDefault();

    public HudModuleLayout Nfs19Layout { get; set; } = HudLayoutDefaults.Nfs19Default();

    public HudModuleLayout AltezzaLayout { get; set; } = HudLayoutDefaults.AltezzaDefault();

    public HudModuleLayout RingLayout { get; set; } = HudLayoutDefaults.RingDefault();

    public HudModuleLayout DriftChainLayout { get; set; } = HudLayoutDefaults.DriftChainDefault();

    public HudModuleLayout TokyoNeonLayout { get; set; } = HudLayoutDefaults.TokyoNeonDefault();

    /// <summary>Rally King 布局（505×356 基准）。</summary>
    public HudModuleLayout RallyKingLayout { get; set; } = HudLayoutDefaults.RallyKingDefault();

    /// <summary>峠道 JDM 布局（417×296 基准）。</summary>
    public HudModuleLayout TougeJdmLayout { get; set; } = HudLayoutDefaults.TougeJdmDefault();

    /// <summary>Time Attack 布局（338×338 基准，正圆表盘）。</summary>
    public HudModuleLayout TimeAttackLayout { get; set; } = HudLayoutDefaults.TimeAttackDefault();

    /// <summary>格阵 GRID-6 布局（598×240 基准，矩形长带）。</summary>
    public HudModuleLayout GridArrayLayout { get; set; } = HudLayoutDefaults.GridArrayDefault();

    public HudModuleLayout TireLayout { get; set; } = HudLayoutDefaults.TireDefault();

    public HudModuleLayout PerfLayout { get; set; } = HudLayoutDefaults.PerfDefault();

    public HudModuleLayout ShiftHintRgb3Layout { get; set; } = HudLayoutDefaults.ShiftHintRgb3Default();

    /// <summary>按键可视化布局（740×254 基准，横向键位条）。</summary>
    public HudModuleLayout KeyVizLayout { get; set; } = HudLayoutDefaults.KeyVizDefault();
}
