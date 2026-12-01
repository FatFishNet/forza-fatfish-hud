"""
从 HTML 设计稿里抽几何常量，生成 C# 场景骨架常量块。

存在的理由：新设计稿放进来的过程一直是「我读 JS → 手抄成 C# 常量」，
每抄一次就错一次（AGENTS §14 那 20 条易错点大半是这么来的）。
这个脚本把「读」这一步变成机器做的，人只需要核对生成的块。

用法：
  python tools/design_extract.py temp/东京霓虹.html
  python tools/design_extract.py temp/东京霓虹.html --style neon > temp/neon_consts.cs

设计稿是 canvas 而不是 SVG，所以走「正则读 JS 常量」这条路。
抽不出来时会明确报「未找到」，不会瞎猜 —— 瞎猜比不抽更糟。
"""
import re
import sys

sys.stdout.reconfigure(encoding="utf-8")


def read_text(path):
    for enc in ("utf-8-sig", "utf-8", "gbk"):
        try:
            with open(path, encoding=enc) as f:
                return f.read()
        except UnicodeDecodeError:
            continue
    raise SystemExit(f"无法解码文件：{path}")


def find_num(text, pattern, label, required=True):
    m = re.search(pattern, text)
    if not m:
        if required:
            print(f"  ✗ 未找到 {label}（模式 {pattern}）", file=sys.stderr)
        return None
    return float(m.group(1))


def find_dial_geometry(text):
    """
    设计稿里的圆心半径通常这样写：
      const cx = 190, cy = 176, R = 146, f = rf();
    或者单独的 const SKY_CX = 190, SKY_CY = 176, SKY_R = 146;
    """
    out = {}
    m = re.search(r"const\s+cx\s*=\s*([\d.]+)\s*,\s*cy\s*=\s*([\d.]+)\s*,\s*R\s*=\s*([\d.]+)", text)
    if m:
        out["cx"] = float(m.group(1))
        out["cy"] = float(m.group(2))
        out["R"] = float(m.group(3))
    else:
        m2 = re.search(r"SKY_CX\s*=\s*([\d.]+)\s*,\s*SKY_CY\s*=\s*([\d.]+)\s*,\s*SKY_R\s*=\s*([\d.]+)", text)
        if m2:
            out["cx"] = float(m2.group(1))
            out["cy"] = float(m2.group(2))
            out["R"] = float(m2.group(3))
    return out


def extract(path):
    text = read_text(path)
    g = {}

    g["SIZE"] = find_num(text, r"const\s+SIZE\s*=\s*([\d.]+)", "SIZE")
    g["A0"] = find_num(text, r"const\s+A0\s*=\s*Math\.PI\s*\*\s*([\d.]+)", "A0（π 倍数）")
    g["SW"] = find_num(text, r"const\s+SW\s*=\s*Math\.PI\s*\*\s*([\d.]+)", "SW（π 倍数）")
    g["MAXRPM"] = find_num(text, r"const\s+MAXRPM\s*=\s*([\d.]+)", "MAXRPM")
    g["REDLINE"] = find_num(text, r"REDLINE\s*=\s*([\d.]+)", "REDLINE")
    g["IDLE"] = find_num(text, r"IDLE\s*=\s*([\d.]+)", "IDLE", required=False)

    dial = find_dial_geometry(text)
    g.update(dial)

    # 刻度半径/长度：ticks(ctx, cx, cy, 124, 18, 2, 8, 4, ...)
    m = re.search(r"ticks\(\s*ctx\s*,\s*cx\s*,\s*cy\s*,\s*([\d.]+)\s*,\s*(\d+)\s*,\s*(\d+)\s*,\s*([\d.]+)\s*,\s*([\d.]+)", text)
    if m:
        g["TickR"] = float(m.group(1))
        g["TickCount"] = int(m.group(2))
        g["TickMajorEvery"] = int(m.group(3))
        g["TickLenMajor"] = float(m.group(4))
        g["TickLenMinor"] = float(m.group(5))

    # 数字环半径：polar(cx, cy, 102, ...)
    m = re.search(r"polar\(cx,\s*cy,\s*([\d.]+),\s*A0\s*\+\s*SW\s*\*\s*i", text)
    if m:
        g["NumberR"] = float(m.group(1))

    # 转速弧：ring(ctx, cx, cy, R - 12, A0, A0 + SW, 8, ...)
    m = re.search(r"ring\(\s*ctx\s*,\s*cx\s*,\s*cy\s*,\s*R\s*-\s*([\d.]+)\s*,\s*A0\s*,\s*A0\s*\+\s*SW\s*,\s*([\d.]+)", text)
    if m:
        g["ArcInset"] = float(m.group(1))
        g["ArcWidth"] = float(m.group(2))

    return g


def emit_csharp(g, style_name):
    lines = []
    a0_frac = g.get("A0")
    sw_frac = g.get("SW")
    start_deg = a0_frac * 180 if a0_frac is not None else None
    sweep_deg = sw_frac * 180 if sw_frac is not None else None

    lines.append(f"    // ===== 由 tools/design_extract.py 从设计稿生成，请核对后再用 =====")
    lines.append(f"    // HTML 原型：{g.get('_source', '?')}")
    lines.append(f"    // 设计稿是 canvas 绘制，几何写在 JS 常量里；本块是机器抽取的结果。")
    lines.append("")

    if "SIZE" in g:
        lines.append(f"    internal const float BaseSize = {g['SIZE']:g}f;")
    if "cx" in g:
        lines.append(f"    private const float DialCx = {g['cx']:g}f;")
    if "cy" in g:
        lines.append(f"    private const float DialCy = {g['cy']:g}f;")
    if "R" in g:
        lines.append(f"    private const float DialR = {g['R']:g}f;")
    lines.append("")

    if start_deg is not None:
        note = "  // 0°=正右（cos/sin），与 A0 = π×0.75 对应"
        lines.append(f"    private const float StartAngleDeg = {start_deg:g}f;{note}")
    if sweep_deg is not None:
        lines.append(f"    private const float SweepDeg = {sweep_deg:g}f;")
    lines.append("")

    if "ArcInset" in g:
        lines.append(f"    private const float ArcInset = {g['ArcInset']:g}f;   // 弧半径 = DialR - ArcInset")
    if "ArcWidth" in g:
        lines.append(f"    private const float ArcWidth = {g['ArcWidth']:g}f;")
    if "TickR" in g:
        lines.append(f"    private const float TickR = {g['TickR']:g}f;")
    if "TickLenMajor" in g:
        lines.append(f"    private const float TickLenMajor = {g['TickLenMajor']:g}f;")
    if "TickLenMinor" in g:
        lines.append(f"    private const float TickLenMinor = {g['TickLenMinor']:g}f;")
    if "NumberR" in g:
        lines.append(f"    private const float NumberR = {g['NumberR']:g}f;")
    lines.append("")

    if "MAXRPM" in g:
        lines.append(f"    private const float DesignMaxRpm = {g['MAXRPM']:g}f;   // 设计稿写死的量程，代码里应改用实际 maxRpm")
    if "REDLINE" in g and "MAXRPM" in g:
        frac = g["REDLINE"] / g["MAXRPM"]
        lines.append(f"    private const float DesignRedlineFrac = {frac:.4f}f;   // = {g['REDLINE']:g}/{g['MAXRPM']:g}，仅作核对基准")

    return "\n".join(lines)


def main():
    if len(sys.argv) < 2:
        print("用法：python tools/design_extract.py <设计稿.html> [--style 名字]")
        return 2

    path = sys.argv[1]
    style = "unknown"
    if "--style" in sys.argv:
        style = sys.argv[sys.argv.index("--style") + 1]

    print(f"读取设计稿：{path}")
    g = extract(path)
    g["_source"] = path

    found = {k: v for k, v in g.items() if not k.startswith("_") and v is not None}
    missing = [k for k in ("SIZE", "cx", "cy", "R", "A0", "SW", "MAXRPM") if k not in found]

    print(f"\n抽到 {len(found)} 个常量：")
    for k, v in found.items():
        print(f"  {k:16} = {v}")

    if missing:
        print(f"\n⚠️ 没抽到（可能是命名不同，需人工确认）：{', '.join(missing)}")

    print("\n" + "=" * 60)
    print("生成的 C# 常量块：")
    print("=" * 60)
    print(emit_csharp(g, style))
    return 0


if __name__ == "__main__":
    sys.exit(main())
