#!/usr/bin/env python3
"""把 tools/verify 的全屏截图裁剪成基准图。

用法：
    python tools/verify/make_baseline.py <截图根目录> [输出根目录]

目录结构约定（两侧一致）：
    <根>/<样式>/<样式>-<用例>.png

为什么要裁剪：全屏 1920×1080 合计 37.5 MB，裁到 HUD 视口后只有 2.85 MB（-92%），
而且全屏图里含桌面壁纸、任务栏、终端窗口 —— 这些每次不同，会把无关变化算进差异里。

视口为什么是常量：模拟游戏窗口固定建在 (20,20)、尺寸 1280×720，
HUD 会取它的客户区作为视口，实测稳定为 x=28 y=51 w=1264 h=681。
如果哪天改了 FakeGameWindow 的位置或尺寸，这个常量要跟着改。
"""

from __future__ import annotations

import glob
import os
import sys

from PIL import Image

# HUD 视口：由 FakeGameWindow 的窗口位置与尺寸决定，实测值。
VIEWPORT = (28, 51, 28 + 1264, 51 + 681)

EXPECTED_SIZE = (1920, 1080)


def main() -> int:
    if len(sys.argv) < 2:
        print(__doc__)
        return 2

    src_root = sys.argv[1]
    dst_root = sys.argv[2] if len(sys.argv) > 2 else os.path.join(
        os.path.dirname(__file__), "baseline"
    )

    if not os.path.isdir(src_root):
        print(f"截图根目录不存在: {src_root}")
        return 2

    total_in = 0
    total_out = 0
    count = 0

    for style_dir in sorted(glob.glob(os.path.join(src_root, "*"))):
        if not os.path.isdir(style_dir):
            continue

        style = os.path.basename(style_dir)
        out_dir = os.path.join(dst_root, style)
        os.makedirs(out_dir, exist_ok=True)

        for png in sorted(glob.glob(os.path.join(style_dir, "*.png"))):
            name = os.path.basename(png)
            image = Image.open(png)

            if image.size != EXPECTED_SIZE:
                # 尺寸不对说明屏幕分辨率或缩放变了，基准不能混用。
                print(f"  跳过（尺寸 {image.size}，期望 {EXPECTED_SIZE}）: {style}/{name}")
                continue

            destination = os.path.join(out_dir, name)
            image.crop(VIEWPORT).save(destination, optimize=True)

            total_in += os.path.getsize(png)
            total_out += os.path.getsize(destination)
            count += 1

    print(f"裁剪 {count} 张：{total_in / 1024 / 1024:.1f} MB -> {total_out / 1024 / 1024:.1f} MB")
    print(f"输出目录: {os.path.abspath(dst_root)}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
