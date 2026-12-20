using ForzaOverlay.Core.Telemetry;

namespace ForzaOverlay.App.Rendering;

/// <summary>按键可视化各样式共用的键位矩形（原型 viewBox 740×254 的坐标）。</summary>
internal readonly record struct KeyVizKeyRect(float X, float Y, float W, float H);

/// <summary>8 个键位的按下状态，顺序与 <see cref="KeyVizShared.Keys"/> 一一对应。</summary>
internal readonly record struct KeyVizKeyState(
    bool Clutch,
    bool UpKey,
    bool DownKey,
    bool Throttle,
    bool Handbrake,
    bool SteerLeft,
    bool Brake,
    bool SteerRight)
{
    public bool this[int index] => index switch
    {
        0 => Clutch,
        1 => UpKey,
        2 => DownKey,
        3 => Throttle,
        4 => Handbrake,
        5 => SteerLeft,
        6 => Brake,
        7 => SteerRight,
        _ => false,
    };
}

/// <summary>按键可视化各样式共用的基准尺寸、键位与遥测判定。</summary>
internal static class KeyVizShared
{
    internal const float BaseWidth = 740f;
    internal const float BaseHeight = 254f;

    /// <summary>踏板类判「按下」的门限；遥测是 0~1。</summary>
    private const float PedalOnThreshold = 0.05f;

    /// <summary>方向盘左右判定的死区；`Steer` 是 −1~1。</summary>
    private const float SteerOnThreshold = 0.12f;

    /// <summary>8 个键位的外框，顺序：clutch / up / down / ↑ / handbrake / ← / ↓ / →。</summary>
    internal static readonly KeyVizKeyRect[] Keys =
    [
        new(30f, 30f, 120f, 88f),
        new(164f, 30f, 120f, 88f),
        new(298f, 30f, 120f, 88f),
        new(526f, 30f, 84f, 88f),
        new(30f, 136f, 388f, 88f),
        new(432f, 136f, 84f, 88f),
        new(526f, 136f, 84f, 88f),
        new(620f, 136f, 84f, 88f),
    ];

    internal static KeyVizKeyState ReadState(
        in ForzaDataPacket packet,
        bool hasPacket,
        bool upKeyDown,
        bool downKeyDown)
    {
        float steer = hasPacket ? packet.SteerNormalized : 0f;
        return new KeyVizKeyState(
            hasPacket && packet.ClutchNormalized > PedalOnThreshold,
            upKeyDown,
            downKeyDown,
            hasPacket && packet.ThrottleNormalized > PedalOnThreshold,
            hasPacket && packet.HandBrakeNormalized > PedalOnThreshold,
            steer <= -SteerOnThreshold,
            hasPacket && packet.BrakeNormalized > PedalOnThreshold,
            steer >= SteerOnThreshold);
    }
}
