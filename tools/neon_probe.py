"""
量「东京霓虹」设计稿的实际几何，验证读代码提取的常量对不对。

目的不只是这一次：它示范了「新设计稿进来 → 自动量出基准」这一步该怎么做。
HTML 是 canvas 绘制，几何写在 JS 里（cx/cy/R/SIZE/A0/SW），
但**代码写的和实际画的未必一致**（可能被 clip、被覆盖、被 CSS 缩放），
所以要拿渲染出来的 PNG 反向量一遍。

用法：
  python tools/neon_probe.py temp/neon/design-1440.png
"""
import sys
from PIL import Image

sys.stdout.reconfigure(encoding="utf-8")

# 设计稿里的声明值（从 东京霓虹.html 读出）
DECLARED_SIZE = 380
DECLARED_CX, DECLARED_CY, DECLARED_R = 190, 176, 146


def load_premultiplied_flat(path):
    """设计稿是深色不透明背景（#07080d），直接取 RGB 即可，不需要 alpha 处理。"""
    return Image.open(path).convert("RGB")


def find_canvas_bbox(img):
    """找出 canvas 在整页截图里的位置：背景色 #07080d 与盘面不同。"""
    w, h = img.size
    px = img.load()
    bg = px[5, 5]

    def differs(c, tol=12):
        return (abs(c[0] - bg[0]) > tol or abs(c[1] - bg[1]) > tol or abs(c[2] - bg[2]) > tol)

    # 逐行找第一/最后一条有非背景像素的行，逐列同理
    top = next((y for y in range(h) if any(differs(px[x, y]) for x in range(0, w, 3))), None)
    bottom = next((y for y in range(h - 1, -1, -1) if any(differs(px[x, y]) for x in range(0, w, 3))), None)
    left = next((x for x in range(w) if any(differs(px[x, y]) for y in range(0, h, 3))), None)
    right = next((x for x in range(w - 1, -1, -1) if any(differs(px[x, y]) for y in range(0, h, 3))), None)
    return (left, top, right, bottom)


def find_dial_circle(img, approx_center):
    """
    从圆心沿水平/垂直四个方向射线，找青色外环的最外缘。
    外环是 rgba(0,229,255,~.45) 的 1.5px 描边，颜色偏青。
    """
    px = img.load()
    cx, cy = approx_center
    w, h = img.size

    def is_cyan(c):
        r, g, b = c[0], c[1], c[2]
        return b > 90 and g > 70 and b > r + 40 and g > r + 25

    def scan(dx, dy, limit=400):
        last = None
        for d in range(1, limit):
            x, y = int(cx + dx * d), int(cy + dy * d)
            if not (0 <= x < w and 0 <= y < h):
                break
            if is_cyan(px[x, y]):
                last = d
        return last

    right = scan(1, 0)
    left = scan(-1, 0)
    up = scan(0, -1)
    down = scan(0, 1)
    return right, left, up, down


def main():
    if len(sys.argv) < 2:
        print("用法：python tools/neon_probe.py <渲染出来的 PNG>")
        return 2

    path = sys.argv[1]
    img = load_premultiplied_flat(path)
    w, h = img.size
    print(f"图像: {path}  {w}×{h}")

    bbox = find_canvas_bbox(img)
    print(f"整页可见内容包围盒: {bbox}")

    # 盘心在 canvas 内是 (190,176)，canvas 在页面里的位置未知 —— 先粗定位
    # canvas 是 380×380 逻辑尺寸，按 CSS_SIZE 缩放。用扫描找青色环来定圆心。
    px = img.load()

    def is_cyan(c):
        r, g, b = c[0], c[1], c[2]
        return b > 90 and g > 70 and b > r + 40 and g > r + 25

    xs, ys = [], []
    for y in range(h):
        for x in range(w):
            if is_cyan(px[x, y]):
                xs.append(x)
                ys.append(y)

    if not xs:
        print("✗ 没找到青色像素，无法定位表盘")
        return 1

    cx_est = (min(xs) + max(xs)) / 2
    cy_est = (min(ys) + max(ys)) / 2
    print(f"青色像素范围: x {min(xs)}~{max(xs)}, y {min(ys)}~{max(ys)}")
    print(f"估计圆心: ({cx_est:.1f}, {cy_est:.1f})")

    right, left, up, down = find_dial_circle(img, (cx_est, cy_est))
    print(f"四向扫描外环: 右={right} 左={left} 上={up} 下={down}")
    if right and left:
        print(f"  水平直径 = {right + left}px")
    if up and down:
        print(f"  垂直直径 = {up + down}px")

    # 换算回逻辑坐标
    if right and left:
        scale = (right + left) / (DECLARED_R * 2)
        print(f"\n缩放系数（实际像素 / 声明逻辑像素）= {scale:.4f}")
        print(f"  → 逻辑半径 R = {(right + left) / 2 / scale:.2f}（声明 {DECLARED_R}）")

    print("\n声明值（从 HTML 读出）:")
    print(f"  SIZE = {DECLARED_SIZE}")
    print(f"  cx, cy, R = {DECLARED_CX}, {DECLARED_CY}, {DECLARED_R}")
    print(f"  盘面占 canvas 比例 = {DECLARED_R * 2 / DECLARED_SIZE:.3f}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
