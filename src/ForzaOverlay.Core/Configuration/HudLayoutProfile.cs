namespace ForzaOverlay.Core.Configuration;

public sealed class HudLayoutProfile
{
    public HudModuleLayout PerformanceLayout { get; set; } = HudLayoutDefaults.PerformanceDefault();

    public HudModuleLayout FestivalLayout { get; set; } = HudLayoutDefaults.FestivalDefault();

    public HudModuleLayout ShiftTreeLayout { get; set; } = HudLayoutDefaults.ShiftTreeDefault();

    public HudModuleLayout Nfs19Layout { get; set; } = HudLayoutDefaults.Nfs19Default();

    public HudModuleLayout AltezzaLayout { get; set; } = HudLayoutDefaults.AltezzaDefault();

    public HudModuleLayout EsLayout { get; set; } = HudLayoutDefaults.EsDefault();

    public HudModuleLayout RingLayout { get; set; } = HudLayoutDefaults.RingDefault();

    public HudModuleLayout DriftChainLayout { get; set; } = HudLayoutDefaults.DriftChainDefault();

    public HudModuleLayout TokyoNeonLayout { get; set; } = HudLayoutDefaults.TokyoNeonDefault();

    public HudModuleLayout TireLayout { get; set; } = HudLayoutDefaults.TireDefault();

    public HudModuleLayout PerfLayout { get; set; } = HudLayoutDefaults.PerfDefault();

    public HudModuleLayout ShiftHintRgb3Layout { get; set; } = HudLayoutDefaults.ShiftHintRgb3Default();
}
