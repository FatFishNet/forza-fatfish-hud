namespace ForzaOverlay.Tools.Verify;

/// <summary>
/// 各仪表的验证用例。
/// <para>
/// 与 <c>tools/snapshot</c> 的 `--preset extremes` 的区别：那边测**离屏几何**，
/// 这里测**真实程序的外观**，所以用例要覆盖「HUD 画不画得出来、有没有越界」，
/// 而不是精确的指针角度。两边互补，不重复。
/// </para>
/// <para>
/// 每个仪表都有一组共同的边界用例（满表 / 0 档 / 换挡中 / 负增压），
/// 再各自补该仪表特有的关注点。
/// </para>
/// </summary>
internal static class VerifyScenarios
{
    /// <summary>
    /// 一个验证用例。
    /// <para>
    /// <see cref="Warmup"/> 存在时，先按它连发若干帧、再发 <see cref="Fields"/>。
    /// 这是给「<b>依赖上一帧状态</b>」的用例准备的 —— 典型是档位 11（换挡中）：
    /// 所有绘制路径收到 11 都返回 <c>_stableGearText</c>（上一档），
    /// 单帧发 11 只会看到初值「N」，测不出「保持上一档」。
    /// </para>
    /// </summary>
    public sealed record VerifyScenario(
        string Name,
        string Description,
        TelemetryFields Fields,
        TelemetryFields? Warmup = null);

    public static List<VerifyScenario> For(string style, bool keyviz = false)
    {
        List<VerifyScenario> common =
        [
            new("cruise", "常规巡航：所有仪表都应正常绘制", TelemetryFields.Default),
            new("full-rpm", "转速顶到满表 + 10 档 + 高速：验证红区与指针末端", TelemetryFields.Default with
            {
                CurrentEngineRpm = 8000f,
                Gear = 10,
                SpeedMetersPerSecond = 320f / 3.6f,
            }),
            new("zero", "全零：转速 0 / 时速 0 / 1 档：指针应停在起点而不是飞出", TelemetryFields.Default with
            {
                CurrentEngineRpm = 0f,
                Gear = 1,
                SpeedMetersPerSecond = 0f,
            }),
            // 换挡中必须两步：先发 9 档让它稳定，再发 11。
            // 所有绘制路径收到 11 都返回「上一档的稳定文本」（见 AGENTS §8），
            // 单帧直接发 11 只会读到场景初值「N」，看不出任何东西。
            // 期望结果：图上显示的是 **9**，不是 11、不是 N。
            new(
                "gear-11",
                "换挡中（9→11）：应保持显示 9，不应出现「11」或崩溃",
                TelemetryFields.Default with
                {
                    Gear = 11,
                    CurrentEngineRpm = 7500f,
                },
                Warmup: TelemetryFields.Default with
                {
                    Gear = 9,
                    CurrentEngineRpm = 7200f,
                }),
            new("reverse", "倒挡（包内 0 → 界面 R）", TelemetryFields.Default with
            {
                Gear = 0,
                SpeedMetersPerSecond = 0f,
                CurrentEngineRpm = 900f,
            }),
            // 游戏在菜单 / 车库 / 暂停时不发量程（EngineMaxRpm 为 0）。
            // 正确处理在 HudScene.EffectiveMaxRpm()：记住最后一次有效值并沿用，不能兜底 8000。
            //
            // ⚠️ 预热值必须**不是 8000**：兜底值恰好也是 8000，若预热 8000 再发 0，
            //    「沿用上次」与「退回兜底」画出来完全一样，这个用例就证明不了任何东西。
            //    这里用 9500 —— 沿用时量程是 0~10（span 10000），兜底时会退回 0~8（span 8000），
            //    两者一眼可辨（读刻度终点即可）。
            // 期望：量程仍是 0~10（沿用 9500），盘面不突变。
            new(
                "menu-maxrpm-zero",
                "菜单态（量程 0）：应沿用上一次的 9500，不能退回兜底的 8000",
                TelemetryFields.Default with
                {
                    EngineMaxRpm = 0f,
                    CurrentEngineRpm = 7000f,
                    Gear = 6,
                    SpeedMetersPerSecond = 260f / 3.6f,
                },
                Warmup: TelemetryFields.Default with
                {
                    EngineMaxRpm = 9500f,
                    CurrentEngineRpm = 7000f,
                    Gear = 6,
                    SpeedMetersPerSecond = 260f / 3.6f,
                }),
            new("hot-tires", "轮胎过热 + 打滑：验证轮胎配色与打滑描边", TelemetryFields.Default with
            {
                TireTempFrontLeft = 32f + 135f * 1.8f,
                TireTempFrontRight = 32f + 135f * 1.8f,
                TireTempRearLeft = 32f + 130f * 1.8f,
                TireTempRearRight = 32f + 130f * 1.8f,
                SlipFrontLeft = 1.8f,
                SlipFrontRight = 1.8f,
                SlipRearLeft = 1.2f,
                SlipRearRight = 1.2f,
            }),
        ];

        // 逐样式追加该仪表特有的关注点。没有特有项的直接返回公共集。
        switch (style.ToLowerInvariant())
        {
            case "ring":
            case "driftchain":
            case "neon":
            case "rally":
            case "touge":
            case "timeattack":
            case "gridarray":
                // 这几个是单表盘，都有关键的「红区起点」与「超红区」表现。
                common.Add(new("redline", "转速刚好到红区起点：红区标识应出现", TelemetryFields.Default with
                {
                    CurrentEngineRpm = 7200f,
                    Gear = 4,
                }));
                common.Add(new("over-redline", "超过红区：极简弧环转紫、漂移锁链出斜纹、东京霓虹转淡黄、Rally King 红段爆闪、峠道 JDM 指针进红区且 SHIFT 灯亮", TelemetryFields.Default with
                {
                    CurrentEngineRpm = 7900f,
                    Gear = 4,
                }));

                // Rally King 与峠道 JDM 都有指针式增压小表（量程 -1.0~3.0 bar），
                // 单独加两个用例把「真空段（灰调）」和「正压段（琥珀）」都截到 ——
                // 这是本仪表与其它单表盘最大的差别，漏了等于没验。
                if (style.Equals("rally", StringComparison.OrdinalIgnoreCase)
                    || style.Equals("touge", StringComparison.OrdinalIgnoreCase))
                {
                    common.Add(new("boost-vacuum", "增压负值（进气真空）：小表走灰调并落在零位左侧", TelemetryFields.Default with
                    {
                        CurrentEngineRpm = 4000f,
                        Gear = 2,
                        BoostPsi = -0.5f / 0.0689476f,
                        Throttle = 0,
                    }));
                    common.Add(new("boost-positive", "增压正压：小表走琥珀色并落在零位右侧", TelemetryFields.Default with
                    {
                        CurrentEngineRpm = 7500f,
                        Gear = 4,
                        BoostPsi = 2.4f / 0.0689476f,
                        Throttle = 255,
                    }));
                }

                // 东京霓虹每帧要画约 150 个矩形（73 条扫描线 + 26 栋楼 + 窗光），
                // 是所有仪表里**绘制调用最密**的一个。下面这个用例不针对某个数值，
                // 它的作用是让 `--hold` 那段长跑采样有一个「背景最忙」的稳定工况，
                // 观察 alloc_kb / 工作集 / 句柄是否稳定（见 AGENTS §4.1 第 2 步）。
                if (style.Equals("neon", StringComparison.OrdinalIgnoreCase))
                {
                    common.Add(new("backdrop-busy", "盘内背景满载（中转速/亮剪影/全扫描线）：绘制密度最高工况", TelemetryFields.Default with
                    {
                        CurrentEngineRpm = 5500f,
                        Gear = 3,
                        SpeedMetersPerSecond = 120f / 3.6f,
                    }));
                }

                break;

            case "altezza":
                common.Add(new("three-gauges", "三表集群：增压/电压/水温小表都应绘制", TelemetryFields.Default with
                {
                    CurrentEngineRpm = 6000f,
                    BoostPsi = 1.5f / 0.0689476f,
                }));
                common.Add(Vacuum());
                break;

            case "shifttree":
                common.Add(new("leds", "换挡灯：10 颗灯应全部点亮（满表）", TelemetryFields.Default with
                {
                    CurrentEngineRpm = 7900f,
                    Gear = 8,
                }));
                break;

            case "nfs19":
                // 量程是 ±2 bar，所以「满压」必须取 2.0，不能用 3.0。
                // 原来的 +3 bar 落在量程外，指针甩到 +180°，与 vacuum 的 −180° 重合，
                // 两个用例画出同一张图 —— 满压与超量程要分成两个用例才有区分度。
                common.Add(new("boost-gauge", "增压小表满压（量程上限 +2 bar）", TelemetryFields.Default with
                {
                    BoostPsi = 2f / 0.0689476f,
                }));
                common.Add(new("boost-over", "增压超量程（+3 bar）：指针允许越出刻度但不崩", TelemetryFields.Default with
                {
                    BoostPsi = 3f / 0.0689476f,
                }));
                common.Add(Vacuum());
                break;

            case "festival":
            case "ghost":
                common.Add(new("ghost-speed", "速度数字定槽：验证 3 位/2 位切换不抖动", TelemetryFields.Default with
                {
                    SpeedMetersPerSecond = 99f / 3.6f,
                }));
                // GHOST 的增压条对负压单独换色（GhostPanel，boostBar < 0 走另一套配色），
                // 所以这里必须发负压，否则那条分支永远测不到。
                common.Add(Vacuum());
                break;

            case "classic":
                common.Add(new("classic-rows", "经典仪表三行数值：马力/扭矩/增压", TelemetryFields.Default with
                {
                    PowerWatts = 400000f,
                    TorqueNm = 600f,
                    BoostPsi = 2f / 0.0689476f,
                }));
                common.Add(Vacuum());
                break;
        }

        if (keyviz)
        {
            // 按键可视化：遥测驱动的 5 个键（离合 / 手刹 / 油门 / 刹车 / 转向）全亮，
            // 覆盖「按下态」的发光描边；升 / 降档两格走物理键，verify 不伪造键盘输入。
            common.Add(new("keyviz-pressed", "按键可视化：离合/手刹/油门/刹车/右转全亮", TelemetryFields.Default with
            {
                Throttle = 255,
                Brake = 255,
                Clutch = 255,
                HandBrake = 255,
                Steer = 127,
            }));
            common.Add(new("keyviz-steer-left", "按键可视化：左转灯亮（Steer = −127）", TelemetryFields.Default with
            {
                Throttle = 255,
                Brake = 0,
                Clutch = 0,
                HandBrake = 0,
                Steer = unchecked((byte)-127),
            }));
        }

        return common;
    }

    /// <summary>
    /// 负增压用例，只给**真的画增压表**的样式用（nfs19 / altezza / classic）。
    /// <para>
    /// 两个坑：
    /// ① 值必须落在表盘量程内。Nfs19Scene 的 <c>value = bar / 2.0</c> 再乘 120°，
    ///    取 −3 bar 会得到 −180°，而满压 +3 bar 是 +180° —— 同一个旋转，
    ///    两用例画出逐字节相同的图，等于没测。
    /// ② shifttree / ring / driftchain / festival 根本不渲染增压，
    ///    给它们发真空值不会改变任何像素，只会多存一张和 cruise 相同的图。
    /// </para>
    /// </summary>
    private static VerifyScenario Vacuum() => new(
        "vacuum",
        "负增压（进气真空）：增压小表应显示负值而不是归零",
        TelemetryFields.Default with { BoostPsi = -0.5f / 0.0689476f });
}
