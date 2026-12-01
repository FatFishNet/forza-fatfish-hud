using System.Net;
using System.Net.Sockets;

namespace ForzaOverlay.Tools.Verify;

/// <summary>
/// 构造并发送 324 字节遥测包。
/// <para>
/// 字段偏移与 <c>app-dist-template/tools/模拟发送遥测数据.ps1</c> 完全一致 ——
/// 那是发行给用户的自测工具，这里的 C# 版本是给自动化验证用的，两者必须能互相对照。
/// </para>
/// <para>
/// 为什么不复用那个 .ps1：它整段是「正弦波乱扫」的固定循环，无法指定「现在给我画 11 档满表」。
/// 自动化验证需要**确定的一帧**，所以这里只做「造包 + 发一帧」。
/// </para>
/// </summary>
internal sealed class TelemetrySender : IDisposable
{
    public const int PacketSize = 324;

    private readonly UdpClient _udp = new();
    private readonly IPEndPoint _target;

    public TelemetrySender(string host, int port)
    {
        _target = new IPEndPoint(IPAddress.Parse(host), port);
    }

    public void Send(in TelemetryFields fields)
    {
        byte[] packet = Build(fields);
        _udp.Send(packet, packet.Length, _target);
    }

    /// <summary>按 16ms 间隔连续发送 <paramref name="frames"/> 帧，模拟 60Hz 数据流。</summary>
    public void SendLoop(in TelemetryFields fields, int frames, int intervalMs = 16, CancellationToken token = default)
    {
        for (int i = 0; i < frames && !token.IsCancellationRequested; i++)
        {
            Send(fields);
            Thread.Sleep(intervalMs);
        }
    }

    public static byte[] Build(in TelemetryFields f)
    {
        byte[] p = new byte[PacketSize];

        // IsRaceOn (0)：0 会让 HUD 走重置路径，默认发 1
        WriteInt(p, 0, f.RaceOn ? 1 : 0);

        WriteFloat(p, 8, f.EngineMaxRpm);
        WriteFloat(p, 12, f.EngineIdleRpm);
        WriteFloat(p, 16, f.CurrentEngineRpm);

        // 悬挂行程 68/72/76/80
        WriteFloat(p, 68, f.SuspensionFrontLeft);
        WriteFloat(p, 72, f.SuspensionFrontRight);
        WriteFloat(p, 76, f.SuspensionRearLeft);
        WriteFloat(p, 80, f.SuspensionRearRight);

        // 轮胎综合滑移 180/184/188/192
        WriteFloat(p, 180, f.SlipFrontLeft);
        WriteFloat(p, 184, f.SlipFrontRight);
        WriteFloat(p, 188, f.SlipRearLeft);
        WriteFloat(p, 192, f.SlipRearRight);

        WriteInt(p, 224, f.DrivetrainType);

        WriteFloat(p, 256, f.SpeedMetersPerSecond);

        WriteFloat(p, 260, f.PowerWatts);
        WriteFloat(p, 264, f.TorqueNm);

        // 胎温（华氏）268/272/276/280
        WriteFloat(p, 268, f.TireTempFrontLeft);
        WriteFloat(p, 272, f.TireTempFrontRight);
        WriteFloat(p, 276, f.TireTempRearLeft);
        WriteFloat(p, 280, f.TireTempRearRight);

        // 增压（psi）：界面按 BoostBar = psi × 0.0689476 显示
        WriteFloat(p, 284, f.BoostPsi);

        p[315] = f.Throttle;
        p[316] = f.Brake;
        p[317] = f.Clutch;
        p[318] = f.HandBrake;
        p[319] = f.Gear;
        p[320] = f.Steer;

        return p;
    }

    private static void WriteInt(byte[] p, int offset, int value)
        => BitConverter.GetBytes(value).CopyTo(p, offset);

    private static void WriteFloat(byte[] p, int offset, float value)
        => BitConverter.GetBytes(value).CopyTo(p, offset);

    public void Dispose() => _udp.Dispose();
}

/// <summary>
/// 一帧遥测的字段值。默认值为「一台正常行驶的中置转速车」，
/// 任何用例都只需改自己关心的那几个字段。
/// </summary>
internal struct TelemetryFields
{
    public bool RaceOn;
    public float EngineMaxRpm;
    public float EngineIdleRpm;
    public float CurrentEngineRpm;
    public float SuspensionFrontLeft;
    public float SuspensionFrontRight;
    public float SuspensionRearLeft;
    public float SuspensionRearRight;
    public float SlipFrontLeft;
    public float SlipFrontRight;
    public float SlipRearLeft;
    public float SlipRearRight;
    public int DrivetrainType;
    public float SpeedMetersPerSecond;
    public float PowerWatts;
    public float TorqueNm;
    public float TireTempFrontLeft;
    public float TireTempFrontRight;
    public float TireTempRearLeft;
    public float TireTempRearRight;
    public float BoostPsi;
    public byte Throttle;
    public byte Brake;
    public byte Clutch;
    public byte HandBrake;
    public byte Gear;
    public byte Steer;

    public static TelemetryFields Default => new()
    {
        RaceOn = true,
        EngineMaxRpm = 8000f,
        EngineIdleRpm = 800f,
        CurrentEngineRpm = 6000f,
        SuspensionFrontLeft = 0.5f,
        SuspensionFrontRight = 0.5f,
        SuspensionRearLeft = 0.5f,
        SuspensionRearRight = 0.5f,
        SlipFrontLeft = 0.1f,
        SlipFrontRight = 0.1f,
        SlipRearLeft = 0.1f,
        SlipRearRight = 0.1f,
        DrivetrainType = 2,
        SpeedMetersPerSecond = 200f / 3.6f,
        PowerWatts = 320000f,
        TorqueNm = 520f,
        TireTempFrontLeft = 32f + 67.5f * 1.8f,
        TireTempFrontRight = 32f + 67.5f * 1.8f,
        TireTempRearLeft = 32f + 67.5f * 1.8f,
        TireTempRearRight = 32f + 67.5f * 1.8f,
        BoostPsi = 1.2f / 0.0689476f,
        Throttle = 255,
        Brake = 0,
        Clutch = 0,
        HandBrake = 0,
        Gear = 4,
        Steer = 0,
    };
}
