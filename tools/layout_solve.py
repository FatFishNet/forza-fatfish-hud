"""
布局参数反推：给定基准宽高，算出 ContentShift / 默认 X·Y / WidthRatio，并检查各分辨率是否越界。

存在的理由（2026-12-01 实测得出）：
「新设计稿进来」这条流程里，渲染、抽常量、量图都已经能自动化，
但**基准尺寸 → ContentShift → 默认 Y/WR** 这三步一直靠人脑推导。
实测做「东京霓虹」时，同一个 WR 我算错了 3 次（0.62 → 0.36 → 0.25），
原因是方表盘和长条表的「基准高/基准宽」不同，代进同一个公式结果差好几倍。

而这套公式**代码里早就写清楚过**（见 `HudLayoutDefaults.DriftChainDefault` 的注释），
说明它是能被机器算的 —— 只是没人把它变成工具，每次都靠记性。

用法：
  python tools/layout_solve.py --width 302 --height 302
  python tools/layout_solve.py --width 302 --height 302 --content 292x292 --shift-from 190,176
  python tools/layout_solve.py --self-check

⚠️ 公式（与 Rendering 里的实现一致）：
    scale   = WidthRatio × 视口宽 / 基准宽
    实际宽   = WidthRatio × 视口宽
    实际高   = 实际宽 × 基准高 / 基准宽
    下边缘   = Y + WidthRatio × (视口宽/视口高) × (基准高/基准宽)
   `Y` **只定位顶边**，不定位底边 —— 这是历史上出过越界的地方。
"""
import argparse
import sys

sys.stdout.reconfigure(encoding="utf-8")

# 常见视口。带鱼屏是最容易越界的情形，必须验。
VIEWPORTS = [
    (1920, 1080, "1080p 16:9"),
    (2560, 1440, "1440p 16:9"),
    (3840, 2160, "4K 16:9"),
    (1920, 1200, "16:10"),
    (3440, 1440, "带鱼屏 21:9"),
    (5120, 1440, "超宽 32:9"),
]

# 「设计目标视口」= 反推 Y/WR 时真正要考虑的那些。
#
# **只认 16:9**（2026-12-01 用户拍板：「主要还是按照 16:9 适配」）。
# 31:9 / 32:9 这类极端比例刻意排除：若拿它们当约束，方表盘的 Y 会被逼到 0.15（贴顶），
# 而 16:9 下边缘只有 0.56 —— 等于为极少数人把正常场景做丑了。
#
# 16:10 放在「只报告」，因为它和 16:9 只差一点（下边缘差约 0.04），
# 按 16:9 调好的参数在 16:10 上基本看不出问题。
DESIGN_TARGETS = [
    (1920, 1080, "1080p 16:9"),
]

# 现有模块的真值（从 HudLayoutDefaults.cs 抄的），用作自检与参照。
# 新模块的默认值应当和同类基准尺寸的模块**落在同一档** ——
# 实测教训：我最初给方表盘填 WR=0.62，而同样方形的 ES 用的是 0.26，差了一倍多。
EXISTING = [
    # 名字,             基宽, 基高,  X,      Y,      WR
    ("经典 820x150",     820,  150, 0.2592, 0.7794, 0.4654),
    ("GHOST 420x238",    420,  238, 0.6844, 0.6759, 0.2888),
    ("SHIFT TREE",       820,  320, 0.3005, 0.6632, 0.3996),
    ("仿NFS19 601x416",  601,  416, 0.6875, 0.6113, 0.2946),
    ("咬地鲨 1054x722",  1054, 722, 0.4200, 0.5500, 0.3400),
    ("ES 500x500",       500,  500, 0.6950, 0.5000, 0.2600),
    ("极简弧环 312x330", 312,  330, 0.7150, 0.4200, 0.2400),
    ("漂移锁链 304x289", 304,  289, 0.7150, 0.5800, 0.2300),
]


def bottom_edge(y, wr, base_w, base_h, vp_w, vp_h):
    """按代码里的真实公式算下边缘（归一化，>1.0 就是跑出屏幕）。"""
    aspect = vp_w / vp_h
    return y + wr * aspect * (base_h / base_w)


def actual_size(wr, base_w, base_h, vp_w, vp_h):
    w = wr * vp_w
    h = w * base_h / base_w
    return w, h


def worst_target(include_extreme=False):
    """
    参与反推的最坏视口。
    默认只看 16:9 设计目标（用户 2026-12-01 拍板：只按 16:9 适配）。
    `include_extreme=True` 时纳入 21:9 / 32:9，供想兼顾带鱼屏时使用。
    """
    if include_extreme:
        return max(VIEWPORTS, key=lambda v: v[0] / v[1])
    return DESIGN_TARGETS[0]


def solve_y(wr, base_w, base_h, margin=0.03, include_extreme=False):
    """
    反推安全的 Y：让**最坏的视口**也不越界，且下边缘留 `margin` 余量。
    最坏视口 = 高宽比最大的那个（带鱼屏），因为下边缘随宽高比线性增长。
    """
    worst_vp = worst_target(include_extreme)
    aspect = worst_vp[0] / worst_vp[1]
    return 1.0 - margin - wr * aspect * (base_h / base_w)


def suggest_wr(base_w, base_h, y, margin=0.03, include_extreme=False):
    """给定 Y，反推在**最坏视口**下不越界的最大 WR。"""
    worst_vp = worst_target(include_extreme)
    aspect = worst_vp[0] / worst_vp[1]
    return (1.0 - margin - y) / (aspect * (base_h / base_w))


def peer_reference(base_w, base_h):
    """
    找基准尺寸最接近的现有模块，供 WR 取值参照。
    比对的是「宽高比 + 量级」，不是精确相等 —— 目的是让人别凭空填数。
    """
    target_aspect = base_w / base_h
    target_size = (base_w ** 2 + base_h ** 2) ** 0.5
    scored = []
    for name, bw, bh, x, y, wr in EXISTING:
        aspect_diff = abs((bw / bh) - target_aspect) / target_aspect
        size_diff = abs(((bw ** 2 + bh ** 2) ** 0.5) - target_size) / target_size
        scored.append((aspect_diff * 2 + size_diff, name, bw, bh, wr))
    scored.sort()
    return scored[:3]


def check_all(label, x, y, wr, base_w, base_h, verbose=True, strict_all=False):
    """
    列出所有视口下的实际尺寸与下边缘。
    返回值只反映**设计目标视口**（默认 16:9）是否越界 ——
    其余比例标「超界」但不判失败，因为用户拍板只按 16:9 适配，
    让工具因为带鱼屏退出码 1 会把正常参数误判成错误。
    """
    bad = False
    if verbose:
        print(f"\n{label}  (基准 {base_w:g}×{base_h:g}, X={x:g} Y={y:g} WR={wr:g})")
        print(f"  {'视口':<16}{'实际尺寸':<16}{'右边缘':<10}{'下边缘':<10}状态")
    for vw, vh, name in VIEWPORTS:
        w, h = actual_size(wr, base_w, base_h, vw, vh)
        be = bottom_edge(y, wr, base_w, base_h, vw, vh)
        re = x + wr
        is_target = any(name == t[2] for t in DESIGN_TARGETS)
        overflow = be > 1.0 or re > 1.0

        if overflow and (is_target or strict_all):
            bad = True
            status = "越界!"
        elif overflow:
            status = "超界(非目标)"
        else:
            status = "OK"

        if verbose:
            print(f"  {name:<16}{w:>5.0f}×{h:<10.0f}{re:<10.3f}{be:<10.3f}{status}")
    return bad


def self_check():
    """
    自检：用现有模块的真值跑一遍，看算出来的下边缘与代码注释里记的实测值是否一致。
    这是整份工具的可信度来源 —— 算不对就说明公式理解错了。
    """
    print("自检：用现有模块真值验证公式")
    print("=" * 66)

    # 代码注释里明确记过实测下边缘的（16:9）
    known = {
        "漂移锁链 304x289": 0.969,   # DriftChainDefault 注释：下边缘 0.969
        "仿NFS19 601x416": 0.974,    # 注释：与 NFS19(0.974) 同档
        "咬地鲨 1054x722": 0.971,
    }

    fails = 0
    for name, bw, bh, x, y, wr in EXISTING:
        be = bottom_edge(y, wr, bw, bh, 1920, 1080)
        note = ""
        if name in known:
            expect = known[name]
            ok = abs(be - expect) < 0.01
            note = f"  期望 {expect:.3f}  {'✓' if ok else '✗ 不符!'}"
            if not ok:
                fails += 1
        print(f"  {name:<20} 16:9 下边缘 = {be:.4f}{note}")

    print()
    if fails:
        print(f"✗ 自检失败：{fails} 个模块与代码注释记录不符，公式理解有误")
        return 1
    print("✓ 自检通过：公式与代码注释里的实测值一致")
    return 0


def main():
    p = argparse.ArgumentParser(description="布局参数反推")
    p.add_argument("--width", type=float, help="基准宽")
    p.add_argument("--height", type=float, help="基准高")
    p.add_argument("--content", help="内容包围盒 WxH（可选，用来推基准与 ContentShift）")
    p.add_argument("--shift-from", help="内容包围盒在原型画布里的左上角 x,y（配 --content）")
    p.add_argument("--y", type=float, help="指定 Y（不给就自动反推）")
    p.add_argument("--wr", type=float, help="指定 WidthRatio（不给就按参照推荐）")
    p.add_argument("--margin", type=float, default=0.03, help="下边缘保留余量，默认 0.03")
    p.add_argument("--extreme", action="store_true",
                   help="把带鱼屏/超宽也纳入约束（默认只按 16:9 适配，这是用户拍板的策略）")
    p.add_argument("--self-check", action="store_true")
    a = p.parse_args()

    if a.self_check:
        return self_check()

    if a.width is None or a.height is None:
        p.print_help()
        return 2

    bw, bh = a.width, a.height
    print(f"基准尺寸：{bw:g} × {bh:g}（高/宽 = {bh / bw:.4f}）")

    # ---- 1. ContentShift ----
    shift = None
    if a.content:
        try:
            cw, ch = (float(v) for v in a.content.lower().split("x"))
        except ValueError:
            print(f"✗ --content 格式应为 WxH，收到 {a.content}")
            return 2
        shift = (cw - bw, ch - bh)
        print(f"\n内容包围盒 {cw:g}×{ch:g} → 基准 {bw:g}×{bh:g} 的增量："
              f"({cw - bw:+g}, {ch - bh:+g})")
        print("  （四边各留 5px 时，基准 = 包围盒 + 10）")

    if a.shift_from:
        try:
            sx, sy = (float(v) for v in a.shift_from.split(","))
        except ValueError:
            print(f"✗ --shift-from 格式应为 x,y，收到 {a.shift_from}")
            return 2
        if a.content:
            cw, ch = (float(v) for v in a.content.lower().split("x"))
        else:
            print("✗ --shift-from 需要配 --content 使用")
            return 2
        # 让内容左上角落在基准的 (5,5)，即四边各留 5px
        csx = 5 - sx
        csy = 5 - sy
        print(f"\nContentShift（把原型坐标平移到基准坐标系，四边留 5px）：")
        print(f"  ContentShift = ({csx:+g}f, {csy:+g}f)")
        print(f"  验证：内容左上角 {sx:g},{sy:g} → 基准内 ({sx + csx:g}, {sy + csy:g})")
        print(f"  内容中心 {sx + cw / 2:g},{sy + ch / 2:g} → 基准内 "
              f"({sx + cw / 2 + csx:g}, {sy + ch / 2 + csy:g})，"
              f"基准中心 ({bw / 2:g}, {bh / 2:g})")

    # ---- 2. 同类参照 ----
    print(f"\n同类模块参照（别凭空填 WR）：")
    peers = peer_reference(bw, bh)
    for score, name, pbw, pbh, pwr in peers:
        peer_y = next(e[3] for e in EXISTING if e[0] == name)
        print(f"  {name:<20} WR={pwr:g}  Y={peer_y:g}")

    # ---- 3. WR / Y ----
    worst = worst_target(a.extreme)
    print(f"\n设计目标视口（决定上限）：{worst[2]}，宽高比 {worst[0] / worst[1]:.3f}")

    if a.wr is not None:
        wr = a.wr
        print(f"WidthRatio = {wr:g}（指定）")
    else:
        wr = peers[0][4]
        print(f"WidthRatio = {wr:g}（取最接近的同类模块 {peers[0][1]}）")

    if a.y is not None:
        y = a.y
        print(f"Y = {y:g}（指定）")
    else:
        # 默认沿用同类模块的 Y，而不是按极端比例反推。
        # 理由：同类模块的 Y 是用户实机调过的，比公式反推更贴近真实审美。
        # 公式只在「越界检查」时充当护栏。
        peer_y = next(e[3] for e in EXISTING if e[0] == peers[0][1])
        y = peer_y
        print(f"Y = {y:g}（沿用同类模块 {peers[0][1]} 的实测值）")

    y_safe = solve_y(wr, bw, bh, a.margin, a.extreme)
    wr_max = suggest_wr(bw, bh, y, a.margin, a.extreme)
    print(f"\n护栏：Y={y:g} 时 WR 上限 = {wr_max:.3f}（当前 {wr:g}，"
          f"{'超出!' if wr > wr_max else '安全'}）")
    print(f"       WR={wr:g} 时 Y 上限 = {y_safe:.4f}（当前 {y:g}，"
          f"{'超出!' if y > y_safe else '安全'}）")

    if shift:
        print(f"ContentShift 增量 = ({shift[0]:+g}, {shift[1]:+g})")

    # ---- 4. 逐分辨率检查 ----
    bad = check_all("检查结果", 0.0, y, wr, bw, bh, strict_all=a.extreme)

    if bad:
        print(f"\n⚠️ 设计目标视口（{worst[2]}）越界。建议 Y ≤ {y_safe:.4f}，"
              f"或把 WR 降到 {wr_max:.3f} 以下")
        return 1

    print(f"\n✓ 设计目标视口 {worst[2]} 通过。可直接用于 HudLayoutDefaults.XXXDefault()：")
    print(f"    return new HudModuleLayout {{ X = 0.7150, Y = {y:g}, WidthRatio = {wr:g} }};")
    if not a.extreme:
        print("  （其余比例标「超界(非目标)」属已知情况：本项目只按 16:9 适配）")
    return 0


if __name__ == "__main__":
    sys.exit(main())
