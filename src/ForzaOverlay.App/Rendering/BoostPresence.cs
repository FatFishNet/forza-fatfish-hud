using ForzaOverlay.Core.Telemetry;

namespace ForzaOverlay.App.Rendering;

/// <summary>
/// 无增压车辆检测。判定依据只有一条：**这台车有没有建立过正压**。
/// <para>
/// 游戏对自吸车同样会填 <c>Boost</c> 字段，但填的是垃圾值 —— 实测收油滑行时
/// <b>−1.01 bar ≈ −14.65 psi</b>，比绝对真空（−14.7 psi）还深，物理上不可能。
/// 直接当真实读数画出来，增压表指针/读数就是错的。
/// </para>
/// <para>
/// **2026-12-09 用户拍板：「没有就是没有」—— 不做观察期。**
/// 判定完成前一律按「无增压」处理，见 <see cref="HasBoost"/>。
/// </para>
/// </summary>
internal sealed class BoostPresence
{
    /// <summary>建立多高的正压才算「这是增压车」。0.5 psi ≈ 0.034 bar，一脚油门远不止。</summary>
    private const float PositiveBoostPsi = 0.5f;

    private int _carOrdinal = int.MinValue;
    private bool _hasBoost;

    /// <summary>
    /// 当前车辆是否确认有增压。**默认 false** —— 没证据就是没有。
    /// <para>
    /// 一旦某刻见到正压（&gt; 0.5 psi）即置 true，此后不再回退，直到换车。
    /// </para>
    /// <para>
    /// ⚠️ 已知代价（2026-12-09 用户接受）：增压车在换车/重开比赛后，
    /// 要到第一次踩出正压才恢复显示，那之前增压显示 0.00。
    /// </para>
    /// </summary>
    internal bool HasBoost => _hasBoost;

    /// <param name="packet">一帧遥测包。</param>
    /// <param name="tickMs">
    /// 保留此形参是为了调用方签名稳定；本类已不做任何时间累计（无观察期），不再读取它。
    /// </param>
    internal void Update(in ForzaDataPacket packet, long tickMs)
    {
        _ = tickMs;

        // 换车（含首次调用：_carOrdinal 初值是 int.MinValue）：只重置状态，
        // **不要 return** —— 这一帧的正压同样是证据。早先这里 return 会让
        // 「换车后踩出正压的那一帧」被丢掉，增压车要等下一帧才恢复显示。
        if (packet.CarOrdinal != _carOrdinal)
        {
            _carOrdinal = packet.CarOrdinal;
            _hasBoost = false;
        }

        // 菜单 / 车库 / 暂停时游戏不吐有效数据，别拿它当证据
        if (!packet.RaceOn || packet.EngineMaxRpm <= 1f)
        {
            return;
        }

        if (packet.BoostPsi > PositiveBoostPsi)
        {
            // 建立过正压就是增压车，不再回退
            _hasBoost = true;
        }
    }
}
