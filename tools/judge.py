#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""判定线 — 把截图和基准图比出「通过 / 失败」，并指出差在哪。

## 它和 diff.py 的分工

`diff.py` 回答「两张图像素差在哪」，`judge.py` 回答「这次改动**该不该**通过」。
后者要有容差、要有判据，还要能说出失败的原因。

## 为什么不用像素差率

本项目有两类像素天然会变（见 `tools/verify/baseline/README.md`）：

  · `ring` / `driftchain` 的呼吸辉光，`deltaSeconds` 相位不同亮度就不同
  · 打滑红闪的相位

实测跨运行噪声：`ring-gear-11` 有 7130 个像素差、打滑红闪的 `hot-tires` 用例有 2837 个，
但**幅度都很低**（max 16 / 131），而且集中在辉光与红闪边缘。
反过来，真正改错配色时是**小面积、高幅度**（167 个像素，max 255）。
按差率判会把噪声算成失败、把改色算成通过 —— 方向正好相反。

所以这里按三个统计判据判，全部与「差率」无关：

  ① 主色集合   —— 墨迹的主色必须在基准的同色附近找得到（LAB 距离）
  ② 墨迹几何   —— 非透明/非黑像素的包围盒尺寸（不取质心，见下）
  ③ 分区内容   —— 16×16 网格里每格的墨迹占比 + 亮像素总量

## 为什么不用全局质心

实测：呼吸辉光跨过 `lum>40` 阈值时，墨迹会整块进出，**全局质心能漂 137px**
（`ring-hot-tires`），而任何单一阈值都救不回来（`ring-gear-11` 在 thr=40 稳、
thr=96 稳，`ring-hot-tires` 却相反）。分格统计对同样的噪声只差 0.048，
真实用例差异是 0.16~0.28 —— 差了 3~5 倍，这才是有区分度的判据。

## 语义边界（重要）

基准记录的是「当前代码长什么样」，**不是「正确应该长什么样」**。
所以本工具是**回归检测**（和上次比变了吗），不是**正确性验证**（画对了吗）。
正确性只能靠 `measure.py` 量几何、对回设计值。两件事不能混。

## 用法

    # 判定一次 verify 的输出目录
    python tools/judge.py temp/verify-all

    # 只判某个样式
    python tools/judge.py temp/verify-all --style ring

    # 基准自检（应全过）
    python tools/judge.py --self-check

    # 调整容差 / 输出 JSON
    python tools/judge.py temp/verify-all --tolerance loose --json out.json
"""
from __future__ import annotations

import argparse
import glob
import json
import os
import sys

import numpy as np
from PIL import Image

from imgload import DEFAULT_FLATTEN, add_flatten_args, load_rgb

HERE = os.path.dirname(os.path.abspath(__file__))
DEFAULT_BASELINE = os.path.join(HERE, "verify", "baseline")

# HUD 视口：由 FakeGameWindow 的窗口位置与尺寸决定，与 verify/make_baseline.py 同一个常量。
# 截图是全屏 1920x1080，基准是裁剪过的，所以候选图要先裁到同一区域。
VIEWPORT = (28, 51, 28 + 1264, 51 + 681)
EXPECTED_CAPTURE_SIZE = (1920, 1080)

# 裁掉四周 8px：基准图左下角有一个亮像素（rgb≈187,202,198）、底边还有稀疏杂点，
# 它们会把「墨迹包围盒」撑到整幅，几何判据直接失效。
INSET = 8

INK_LUM = 40        # 墨迹阈值（暗于这个算背景）
BRIGHT_LUM = 96     # 亮像素阈值
GRID = 16           # 分区数（每边）

# 容差档位。default 按实测噪声定，见模块 docstring 里的数字。
TOLERANCES = {
    "strict": {
        "ink_frac": 0.004, "bright_frac": 0.002, "bbox": 4,
        "cell_ink": 0.030, "dE": 14, "color_min_px": 40,
    },
    "default": {
        "ink_frac": 0.008, "bright_frac": 0.005, "bbox": 10,
        "cell_ink": 0.050, "dE": 30, "color_min_px": 40,
    },
    "loose": {
        "ink_frac": 0.015, "bright_frac": 0.010, "bbox": 16,
        "cell_ink": 0.080, "dE": 45, "color_min_px": 80,
    },
}

# 逐样式覆盖：只给真正需要的那一个，不要图省事全局放宽。
#
# ring 有呼吸辉光（`工具/README.md` 与 baseline/README 都提到），辉光涨落会让
# 环附近的墨迹整块跨过 `lum>40` 阈值。两次真机运行实测：
#   ring 最大单格差 0.071（p99 = 0.088），而其余样式全部 ≤ 0.004。
# 也就是说这不是「整体噪声偏大」，而是 ring 独有的相位效应 —— 所以只调 ring。
#
# 上限的依据：本次改真空值造成的真实变化是 0.115（festival-vacuum 0.363->0.248），
# 取 0.09 仍能把「真实改动」和「辉光相位」分开，再大就会漏报。
STYLE_TOLERANCE_OVERRIDES = {
    "ring": {"cell_ink": 0.090},
    "driftchain": {"cell_ink": 0.070},
}


def resolve_tolerance(tier, style=None):
    """取某样式实际使用的容差：先拿档位基线，再叠加样式覆盖。"""
    tol = dict(TOLERANCES[tier])
    if style:
        tol.update(STYLE_TOLERANCE_OVERRIDES.get(style.lower(), {}))
    return tol


# ----------------------------------------------------------------------------
# 颜色距离
# ----------------------------------------------------------------------------


def lab(rgb):
    """粗略 CIELAB（用于感知距离），与 colors.py 同一套换算。"""
    r, g, b = [v / 255.0 for v in rgb]
    x = r * 0.4124 + g * 0.3576 + b * 0.1805
    y = r * 0.2126 + g * 0.7152 + b * 0.0722
    z = r * 0.0193 + g * 0.1192 + b * 0.9505

    def f(t):
        return t ** (1 / 3.0) if t > 0.008856 else 7.787 * t + 16 / 116.0

    fx, fy, fz = f(x / 0.9505), f(y / 1.0), f(z / 1.089)
    return (116 * fy - 16, 500 * (fx - fy), 200 * (fy - fz))


def delta_e(c1, c2):
    a, b = lab(c1), lab(c2)
    return float(sum((x - y) ** 2 for x, y in zip(a, b)) ** 0.5)


def hex_of(rgb):
    return "#%02X%02X%02X" % tuple(int(round(max(0, min(255, v)))) for v in rgb)


# ----------------------------------------------------------------------------
# 特征提取
# ----------------------------------------------------------------------------


def _color_set(pixels, min_px, quantize=24, max_colors=24):
    """墨迹像素的主色集合。

    先按 quantize 粗分桶，再用**桶内真实均值**作为代表色 —— 只用桶中心会把
    抗锯齿边缘的颜色算偏，和 colors.py 的做法保持一致。
    """
    if len(pixels) == 0:
        return []

    key = (np.round(pixels / quantize) * quantize).astype(np.int32)
    code = (key[:, 0] << 16) | (key[:, 1] << 8) | key[:, 2]
    uniq, counts = np.unique(code, return_counts=True)

    out = []
    for i in np.argsort(-counts)[:max_colors]:
        if counts[i] < min_px:
            break
        mean = pixels[code == uniq[i]].mean(axis=0)
        out.append({
            "rgb": [float(mean[0]), float(mean[1]), float(mean[2])],
            "hex": hex_of(mean),
            "count": int(counts[i]),
        })
    return out


def features(path, crop=None, flatten=DEFAULT_FLATTEN, premultiplied=False, min_color_px=40):
    """把一张图变成一组可比较的统计量。"""
    image = load_rgb(path, flatten, premultiplied)
    if crop is not None:
        image = image.crop(crop)

    array = np.asarray(image).astype(np.float64)
    # 去掉四周，避开边缘杂散像素（见 INSET 的注释）
    array = array[INSET:-INSET, INSET:-INSET]
    lum = array.mean(axis=2)
    height, width = lum.shape

    ink = lum > INK_LUM
    bright = lum > BRIGHT_LUM

    ys, xs = np.nonzero(ink)
    if len(ys) == 0:
        bbox = [0, 0, 0, 0]
    else:
        bbox = [int(xs.min()), int(ys.min()), int(xs.max()), int(ys.max())]

    cells = []
    for gy in range(GRID):
        row = []
        y0, y1 = gy * height // GRID, (gy + 1) * height // GRID
        for gx in range(GRID):
            x0, x1 = gx * width // GRID, (gx + 1) * width // GRID
            row.append(float(ink[y0:y1, x0:x1].mean()))
        cells.append(row)

    return {
        "size": [int(width), int(height)],
        "ink_frac": float(ink.mean()),
        "bright_frac": float(bright.mean()),
        "ink_px": int(ink.sum()),
        "bbox": bbox,
        "bbox_wh": [bbox[2] - bbox[0] + 1, bbox[3] - bbox[1] + 1],
        "colors": _color_set(array[ink], min_color_px),
        "cells": cells,
    }


# ----------------------------------------------------------------------------
# 比对
# ----------------------------------------------------------------------------


def compare(base, cand, tol):
    """返回失败项列表；空列表即通过。每项是 (判据, 说明)。"""
    issues = []

    if base["size"] != cand["size"]:
        issues.append(("尺寸", f"图像尺寸 {base['size']} -> {cand['size']}"))
        # 尺寸不同后面所有逐格比较都没意义，直接返回
        return issues

    # ① 墨迹总量
    d_ink = cand["ink_frac"] - base["ink_frac"]
    if abs(d_ink) > tol["ink_frac"]:
        issues.append((
            "墨迹占比",
            f"{base['ink_frac']:.4f} -> {cand['ink_frac']:.4f} (Δ{d_ink:+.4f}，容差 ±{tol['ink_frac']})",
        ))

    # ② 亮像素总量（抓「本该亮的地方暗了」）
    d_bright = cand["bright_frac"] - base["bright_frac"]
    if abs(d_bright) > tol["bright_frac"]:
        issues.append((
            "亮像素占比",
            f"{base['bright_frac']:.4f} -> {cand['bright_frac']:.4f} (Δ{d_bright:+.4f}，容差 ±{tol['bright_frac']})",
        ))

    # ③ 墨迹包围盒尺寸（不比较绝对位置：整幅平移属预期容忍范围）
    dw = cand["bbox_wh"][0] - base["bbox_wh"][0]
    dh = cand["bbox_wh"][1] - base["bbox_wh"][1]
    if abs(dw) > tol["bbox"] or abs(dh) > tol["bbox"]:
        issues.append((
            "墨迹包围盒",
            f"{base['bbox_wh']} -> {cand['bbox_wh']} (Δ{dw:+d},{dh:+d}px，容差 ±{tol['bbox']})",
        ))

    # ④ 分区内容
    changed = []
    for gy in range(GRID):
        for gx in range(GRID):
            a = base["cells"][gy][gx]
            b = cand["cells"][gy][gx]
            if abs(a - b) > tol["cell_ink"]:
                changed.append((gx, gy, a, b))
    if changed:
        changed.sort(key=lambda c: -abs(c[3] - c[2]))
        detail = "; ".join(f"格({gx},{gy}) {a:.3f}->{b:.3f}" for gx, gy, a, b in changed[:5])
        issues.append(("分区内容", f"{len(changed)} 格超容差 ±{tol['cell_ink']}：{detail}"))

    # ⑤ 主色集合
    lost = []
    for c in base["colors"]:
        best = min((delta_e(c["rgb"], o["rgb"]) for o in cand["colors"]), default=999.0)
        if best > tol["dE"]:
            lost.append(f"{c['hex']}({c['count']}px，最近 dE={best:.0f})")
    if lost:
        issues.append(("主色消失", ", ".join(lost[:5])))

    added = []
    for c in cand["colors"]:
        best = min((delta_e(c["rgb"], o["rgb"]) for o in base["colors"]), default=999.0)
        if best > tol["dE"]:
            added.append(f"{c['hex']}({c['count']}px)")
    if added:
        issues.append(("新增主色", ", ".join(added[:5])))

    return issues


# ----------------------------------------------------------------------------
# 目录级判定
# ----------------------------------------------------------------------------


def _candidate_path(style, name, candidates):
    """在候选目录里找同名截图。

    两种布局都要认，因为 verify 的原始输出是扁平的：
      · 扁平：<根>/<样式>-<用例>.png     —— verify -o 直接产出的样子
      · 分级：<根>/<样式>/<用例>.png     —— make_baseline.py 整理后的样子
    基准目录用分级，直接拿 verify 输出目录判定走的是扁平那条。

    注意基准文件名**本身就带样式前缀**（ring-cruise.png），所以扁平布局下
    直接用 name，不能再拼一次 style，否则会找成 ring-ring-cruise.png。
    """
    for root in candidates:
        for path in (os.path.join(root, style, name),
                     os.path.join(root, name)):
            if os.path.exists(path):
                return path, root
    return None, None


def judge_run(candidates, baseline_root, tol, styles=None, flatten=DEFAULT_FLATTEN,
              premultiplied=False, verbose=False):
    """比对 baseline_root 下所有基准图，返回结果字典。"""
    if not os.path.isdir(baseline_root):
        raise SystemExit(f"基准目录不存在: {baseline_root}")

    style_dirs = sorted(
        d for d in os.listdir(baseline_root)
        if os.path.isdir(os.path.join(baseline_root, d))
    )
    if styles:
        wanted = {s.lower() for s in styles}
        style_dirs = [d for d in style_dirs if d.lower() in wanted]

    results = []
    for style in style_dirs:
        # 容差按样式解析：ring 有呼吸辉光，需要更松的分格容差（见 STYLE_TOLERANCE_OVERRIDES）
        style_tol = dict(tol)
        style_tol.update(STYLE_TOLERANCE_OVERRIDES.get(style.lower(), {}))

        for base_path in sorted(glob.glob(os.path.join(baseline_root, style, "*.png"))):
            name = os.path.basename(base_path)
            cand_path, root_used = _candidate_path(style, name, candidates)

            entry = {"style": style, "case": name, "baseline": base_path}
            if cand_path is None:
                entry.update({"status": "missing", "issues": [["缺失", "候选目录里没有这张截图"]]})
                results.append(entry)
                continue

            entry["candidate"] = cand_path
            entry["source_root"] = root_used

            crop = None
            try:
                with Image.open(cand_path) as im:
                    if im.size == EXPECTED_CAPTURE_SIZE:
                        crop = VIEWPORT
                    elif im.size != Image.open(base_path).size:
                        entry.update({
                            "status": "fail",
                            "issues": [["尺寸", f"候选 {im.size}，基准 {Image.open(base_path).size}"]],
                        })
                        results.append(entry)
                        continue
            except Exception as exc:                     # noqa: BLE001 坏图要报出来而不是崩
                entry.update({"status": "fail", "issues": [["读图失败", str(exc)]]})
                results.append(entry)
                continue

            try:
                base_feat = features(base_path, None, flatten, premultiplied, style_tol["color_min_px"])
                cand_feat = features(cand_path, crop, flatten, premultiplied, style_tol["color_min_px"])
            except Exception as exc:                     # noqa: BLE001
                entry.update({"status": "fail", "issues": [["读图失败", str(exc)]]})
                results.append(entry)
                continue

            issues = compare(base_feat, cand_feat, style_tol)
            entry["issues"] = issues
            entry["status"] = "fail" if issues else "pass"
            if verbose:
                entry["metrics"] = {
                    "ink_frac": [round(base_feat["ink_frac"], 4), round(cand_feat["ink_frac"], 4)],
                    "bright_frac": [round(base_feat["bright_frac"], 4), round(cand_feat["bright_frac"], 4)],
                    "bbox_wh": [base_feat["bbox_wh"], cand_feat["bbox_wh"]],
                }
            results.append(entry)

    return {
        "baseline": baseline_root,
        "tolerance": tol,
        "total": len(results),
        "passed": sum(1 for r in results if r["status"] == "pass"),
        "failed": sum(1 for r in results if r["status"] == "fail"),
        "missing": sum(1 for r in results if r["status"] == "missing"),
        "results": results,
    }


# ----------------------------------------------------------------------------
# 输出
# ----------------------------------------------------------------------------


def print_report(report, verbose=False):
    total, passed = report["total"], report["passed"]
    failed, missing = report["failed"], report["missing"]

    shown_missing = 0
    for r in report["results"]:
        if r["status"] == "pass":
            if verbose:
                print(f"  ✓ {r['style']}/{r['case']}")
            continue

        if r["status"] == "missing":
            # 缺失通常是「这个目录只跑了一种样式」，逐条打印会刷屏，
            # 合并成一行更好读；要明细就带 -v。
            shown_missing += 1
            if verbose:
                print(f"  - {r['style']}/{r['case']}  缺失")
            continue

        print(f"  ✗ {r['style']}/{r['case']}")
        for judge, detail in r["issues"]:
            print(f"      [{judge}] {detail}")
        if verbose and "metrics" in r:
            print(f"      metrics: {r['metrics']}")

    if missing and not verbose:
        print(f"  - 另有 {missing} 张在候选目录里找不到（多为没跑该样式，-v 看明细）")

    print()
    if failed == 0 and missing == 0:
        print(f"通过：{passed}/{total} 张全部一致")
        return 0

    print(f"结果：{passed} 通过 / {failed} 失败 / {missing} 缺失（共 {total} 张）")
    return 1


def main():
    # Windows 控制台默认 GBK，写 ✗ / ✓ 会抛 UnicodeEncodeError。
    # 与 colors.py / measure.py 保持一致：统一走 UTF-8。
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    except (AttributeError, OSError):
        pass

    parser = argparse.ArgumentParser(description="判定线：截图 vs 基准图")
    parser.add_argument("capture", nargs="?", help="截图根目录（内含 <样式>/<用例>.png）")
    parser.add_argument("--baseline", default=DEFAULT_BASELINE, help="基准图根目录")
    parser.add_argument("--style", action="append", default=None,
                        help="只判这些样式，可重复")
    parser.add_argument("--tolerance", choices=sorted(TOLERANCES), default="default",
                        help="容差档位（默认 default）")
    parser.add_argument("--self-check", action="store_true",
                        help="不比对截图，直接拿基准跟自己比（应全过）")
    parser.add_argument("--json", default=None, help="把完整结果写成 JSON")
    parser.add_argument("-v", "--verbose", action="store_true", help="逐张打印并通过的项")
    add_flatten_args(parser)
    args = parser.parse_args()

    tol = TOLERANCES[args.tolerance]

    if args.self_check:
        candidates = [args.baseline]
        if args.capture:
            print("--self-check 忽略位置参数", file=sys.stderr)
        print(f"基准自检：{args.baseline}（容差 {args.tolerance}）")
    else:
        if not args.capture:
            parser.error("需要截图根目录，或使用 --self-check")
        if not os.path.isdir(args.capture):
            raise SystemExit(f"截图目录不存在: {args.capture}")
        candidates = [args.capture]
        print(f"判定：{args.capture} vs {args.baseline}（容差 {args.tolerance}）")

    report = judge_run(
        candidates, args.baseline, tol,
        styles=args.style, flatten=args.flatten,
        premultiplied=args.premultiplied, verbose=args.verbose,
    )

    code = print_report(report, args.verbose)

    if args.json:
        with open(args.json, "w", encoding="utf-8") as f:
            json.dump(report, f, ensure_ascii=False, indent=2)
        print(f"JSON 已写入 {args.json}")

    return code


if __name__ == "__main__":
    raise SystemExit(main())
