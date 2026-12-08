using ForzaOverlay.Core.Configuration;

namespace ForzaOverlay.App.Ui;

public sealed class HudModuleDescriptor
{
    public required string Name { get; init; }

    public required double BaseWidth { get; init; }

    public required double BaseHeight { get; init; }

    public required string AccentColor { get; init; }

    public required string FillColor { get; init; }

    public required Func<AppSettings, bool> IsVisible { get; init; }

    public required Func<HudLayoutProfile, HudModuleLayout> Read { get; init; }

    public required Action<HudLayoutProfile, HudModuleLayout> Write { get; init; }
}

public static class HudModuleCatalog
{
    public static readonly (HudInstrumentStyle Style, string Label)[] InstrumentStyles =
    [
        (HudInstrumentStyle.Classic, "经典"),
        (HudInstrumentStyle.Festival, "GHOST LADDER"),
        (HudInstrumentStyle.ShiftTree, "SHIFT TREE"),
        (HudInstrumentStyle.Nfs19, "仿NFS19"),
        (HudInstrumentStyle.Altezza, "咬地鲨"),
        (HudInstrumentStyle.Es, "ES"),
        (HudInstrumentStyle.Ring, "极简弧环"),
        (HudInstrumentStyle.DriftChain, "漂移锁链"),
        (HudInstrumentStyle.TokyoNeon, "东京霓虹"),
        (HudInstrumentStyle.RallyKing, "Rally King"),
        (HudInstrumentStyle.TougeJdm, "峠道 JDM"),
        (HudInstrumentStyle.TimeAttack, "Time Attack"),
        (HudInstrumentStyle.GridArray, "格阵 GRID-6"),
    ];

    public static IReadOnlyList<HudModuleDescriptor> Modules { get; } = new List<HudModuleDescriptor>
    {
        new()
        {
            Name = "行驶仪表 · 经典",
            BaseWidth = HudLayoutDefaults.PerformanceWidth,
            BaseHeight = HudLayoutDefaults.PerformanceHeight,
            AccentColor = "#FFFF6B6B",
            FillColor = "#33FF6B6B",
            IsVisible = static settings => settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.Classic,
            Read = static profile => profile.PerformanceLayout,
            Write = static (profile, layout) => profile.PerformanceLayout = layout,
        },
        new()
        {
            Name = "行驶仪表 · GHOST LADDER",
            BaseWidth = HudLayoutDefaults.FestivalWidth,
            BaseHeight = HudLayoutDefaults.FestivalHeight,
            AccentColor = "#FF00E5FF",
            FillColor = "#3300E5FF",
            IsVisible = static settings => settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.Festival,
            Read = static profile => profile.FestivalLayout,
            Write = static (profile, layout) => profile.FestivalLayout = layout,
        },
        new()
        {
            Name = "行驶仪表 · SHIFT TREE",
            BaseWidth = HudLayoutDefaults.ShiftTreeWidth,
            BaseHeight = HudLayoutDefaults.ShiftTreeHeight,
            AccentColor = "#FF36E27B",
            FillColor = "#3336E27B",
            IsVisible = static settings => settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.ShiftTree,
            Read = static profile => profile.ShiftTreeLayout,
            Write = static (profile, layout) => profile.ShiftTreeLayout = layout,
        },
        new()
        {
            Name = "行驶仪表 · 仿NFS19",
            BaseWidth = HudLayoutDefaults.Nfs19Width,
            BaseHeight = HudLayoutDefaults.Nfs19Height,
            AccentColor = "#FF4FC3F7",
            FillColor = "#334FC3F7",
            IsVisible = static settings => settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.Nfs19,
            Read = static profile => profile.Nfs19Layout,
            Write = static (profile, layout) => profile.Nfs19Layout = layout,
        },
        new()
        {
            Name = "行驶仪表 · 咬地鲨",
            BaseWidth = HudLayoutDefaults.AltezzaWidth,
            BaseHeight = HudLayoutDefaults.AltezzaHeight,
            AccentColor = "#FFD5AD4A",
            FillColor = "#33D5AD4A",
            IsVisible = static settings => settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.Altezza,
            Read = static profile => profile.AltezzaLayout,
            Write = static (profile, layout) => profile.AltezzaLayout = layout,
        },
        new()
        {
            Name = "行驶仪表 · ES",
            BaseWidth = HudLayoutDefaults.EsWidth,
            BaseHeight = HudLayoutDefaults.EsHeight,
            AccentColor = "#FF35D6E4",
            FillColor = "#3335D6E4",
            IsVisible = static settings => settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.Es,
            Read = static profile => profile.EsLayout,
            Write = static (profile, layout) => profile.EsLayout = layout,
        },
        new()
        {
            Name = "行驶仪表 · 极简弧环",
            BaseWidth = HudLayoutDefaults.RingWidth,
            BaseHeight = HudLayoutDefaults.RingHeight,
            AccentColor = "#FFC86BFF",
            FillColor = "#33C86BFF",
            IsVisible = static settings => settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.Ring,
            Read = static profile => profile.RingLayout,
            Write = static (profile, layout) => profile.RingLayout = layout,
        },
        new()
        {
            Name = "行驶仪表 · 漂移锁链",
            BaseWidth = HudLayoutDefaults.DriftChainWidth,
            BaseHeight = HudLayoutDefaults.DriftChainHeight,
            AccentColor = "#FF4DE3FF",
            FillColor = "#334DE3FF",
            IsVisible = static settings => settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.DriftChain,
            Read = static profile => profile.DriftChainLayout,
            Write = static (profile, layout) => profile.DriftChainLayout = layout,
        },
        new()
        {
            Name = "行驶仪表 · 东京霓虹",
            BaseWidth = HudLayoutDefaults.TokyoNeonWidth,
            BaseHeight = HudLayoutDefaults.TokyoNeonHeight,
            AccentColor = "#FFFF2D95",
            FillColor = "#33FF2D95",
            IsVisible = static settings => settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.TokyoNeon,
            Read = static profile => profile.TokyoNeonLayout,
            Write = static (profile, layout) => profile.TokyoNeonLayout = layout,
        },
        new()
        {
            Name = "行驶仪表 · Rally King",
            BaseWidth = HudLayoutDefaults.RallyKingWidth,
            BaseHeight = HudLayoutDefaults.RallyKingHeight,
            AccentColor = "#FFFFB02E",
            FillColor = "#33FFB02E",
            IsVisible = static settings => settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.RallyKing,
            Read = static profile => profile.RallyKingLayout,
            Write = static (profile, layout) => profile.RallyKingLayout = layout,
        },
        new()
        {
            Name = "行驶仪表 · 峠道 JDM",
            BaseWidth = HudLayoutDefaults.TougeJdmWidth,
            BaseHeight = HudLayoutDefaults.TougeJdmHeight,
            AccentColor = "#FFFF2F45",
            FillColor = "#33FF2F45",
            IsVisible = static settings => settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.TougeJdm,
            Read = static profile => profile.TougeJdmLayout,
            Write = static (profile, layout) => profile.TougeJdmLayout = layout,
        },
        new()
        {
            Name = "行驶仪表 · Time Attack",
            BaseWidth = HudLayoutDefaults.TimeAttackWidth,
            BaseHeight = HudLayoutDefaults.TimeAttackHeight,
            AccentColor = "#FF4DFFE3",
            FillColor = "#334DFFE3",
            IsVisible = static settings => settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.TimeAttack,
            Read = static profile => profile.TimeAttackLayout,
            Write = static (profile, layout) => profile.TimeAttackLayout = layout,
        },
        new()
        {
            Name = "行驶仪表 · 格阵 GRID-6",
            BaseWidth = HudLayoutDefaults.GridArrayWidth,
            BaseHeight = HudLayoutDefaults.GridArrayHeight,
            AccentColor = "#FFFF6A00",
            FillColor = "#33FF6A00",
            IsVisible = static settings => settings.ShowPerformancePanel && settings.InstrumentStyle == HudInstrumentStyle.GridArray,
            Read = static profile => profile.GridArrayLayout,
            Write = static (profile, layout) => profile.GridArrayLayout = layout,
        },
        new()
        {
            Name = "轮胎与悬挂面板",
            BaseWidth = HudLayoutDefaults.TireWidth,
            BaseHeight = HudLayoutDefaults.TireHeight,
            AccentColor = "#FFFFB74D",
            FillColor = "#33FFB74D",
            IsVisible = static settings => settings.ShowTirePanel,
            Read = static profile => profile.TireLayout,
            Write = static (profile, layout) => profile.TireLayout = layout,
        },
        new()
        {
            Name = "HUD 资源占用监测",
            BaseWidth = HudLayoutDefaults.PerfWidth,
            BaseHeight = HudLayoutDefaults.PerfHeight,
            AccentColor = "#FF7CE6A0",
            FillColor = "#337CE6A0",
            IsVisible = static settings => settings.ShowPerfPanel,
            Read = static profile => profile.PerfLayout,
            Write = static (profile, layout) => profile.PerfLayout = layout,
        },
        new()
        {
            Name = "换挡提示 · 4灯提示",
            BaseWidth = HudLayoutDefaults.ShiftHintWidth,
            BaseHeight = HudLayoutDefaults.ShiftHintHeight,
            AccentColor = "#FF36E27B",
            FillColor = "#3336E27B",
            IsVisible = static settings => settings.EnableRedlineCalibration && settings.ShiftHintStyle == HudShiftHintStyle.Rgb3,
            Read = static profile => profile.ShiftHintRgb3Layout,
            Write = static (profile, layout) => profile.ShiftHintRgb3Layout = layout,
        },
    };
}
