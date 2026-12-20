namespace ForzaOverlay.Core.Configuration;

public enum HudInstrumentStyle
{
    Classic = 0,
    Festival = 1,
    ShiftTree = 2,
    Nfs19 = 3,

    /// <summary>咬地鲨三表（Lexus Altezza / IS200 仪表集群）。</summary>
    Altezza = 4,

    // 5 原为 ES（数字转速盘），2026-12-20 随样式移除；不要复用，旧配置的 5 会被 SettingsStore.Normalize 回落 Classic。

    /// <summary>极简弧环（FH4 极简语言：白色细弧 + 中央档位，超红区转紫并呼吸辉光）。</summary>
    Ring = 6,

    /// <summary>漂移锁链（FH5：紫→青渐变转速弧 + 红区斜纹，中央档位/车速 + 底部增压弧）。</summary>
    DriftChain = 7,

    /// <summary>东京霓虹（FH6：青外环 + 品红转速弧，盘内城市剪影与扫描线，中央大档位/车速）。</summary>
    TokyoNeon = 8,

    /// <summary>
    /// Rally King（FH5 越野拉力：28 段琥珀分段环 + 螺栓中央盘 + 左下指针式增压小表）。
    /// 原型 <c>temp/Rally King.html</c>。
    /// </summary>
    RallyKing = 9,

    /// <summary>
    /// 峠道 JDM（FH6 老派日系：转速主盘 + 红区弧 + SHIFT 灯 + 七段档位窗 + 左下指针式增压小表）。
    /// 原型 <c>temp/峠道JDM.html</c>。
    /// </summary>
    TougeJdm = 10,

    /// <summary>
    /// Time Attack（青色全息彗星转速尾迹 + 旋转虚线环）。
    /// 原型 <c>temp/Time Attack.html</c>。
    /// </summary>
    TimeAttack = 11,

    /// <summary>
    /// 格阵 GRID-6（橙色矩形横带：通栏转速条 + 速度/档位 + 扭矩·功率·增压 + 四轮温度/悬挂）。
    /// 第一款矩形长带式仪表。原型 <c>temp/格阵.html</c>。
    /// </summary>
    GridArray = 12,
}
