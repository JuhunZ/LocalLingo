# -*- coding: utf-8 -*-
"""
LocalLingo 图标生成脚本
------------------------------------------------------------------
输入：Assets/source/icon_source.png（蓝色原图，白底）
输出：Assets/png/LocalLingo-{16..1024}.png、Assets/LocalLingo.ico

处理步骤
1. 抠出主体轮廓（按饱和度判定，外圈白底 + 底部淡蓝阴影一并丢弃）
2. 边缘颜色外扩（bleed），避免透明后出现白边
3. 拉伸到正方形 1024x1024（源图主体 1169x1151，非正方形）
4. OKLCh 色彩空间做色相重映射：蓝 -> 绿，亮度 L 与彩度 C 保持不变
5. 叠加解析生成的圆角矩形 alpha（4 倍超采样抗锯齿）
6. 导出各尺寸 PNG 与多尺寸 .ico
"""
import os
import sys
import numpy as np
from PIL import Image, ImageDraw

HERE = os.path.dirname(os.path.abspath(__file__))
SRC = os.path.join(HERE, "source", "icon_source.png")
OUT_PNG = os.path.join(HERE, "png")
OUT_ICO = os.path.join(HERE, "LocalLingo.ico")

MASTER = 1024
SIZES = [1024, 512, 256, 128, 64, 48, 32, 24, 16]
CORNER_RATIO = 0.25          # 圆角半径 / 边长

# 目标色相（OKLCh，度）。source 蓝在 OKLCh 里大致落在 215~265 之间
SRC_H0, SRC_H1 = 215.0, 265.0
DST_H0, DST_H1 = 150.0, 166.0   # 祖母绿；想要草绿改 143/159，想要青柠改 134/152
CHROMA_GAIN = 1.10              # 彩度增益（绿色在同亮度下比蓝色显得灰，稍微补一点）
LIGHT_GAMMA = 0.88              # 亮度曲线，<1 提亮中间调，补回蓝版那种通透感


# ---------- 色彩空间 ----------
def srgb_to_linear(c):
    return np.where(c <= 0.04045, c / 12.92, ((c + 0.055) / 1.055) ** 2.4)


def linear_to_srgb(c):
    c = np.clip(c, 0.0, 1.0)
    return np.where(c <= 0.0031308, c * 12.92, 1.055 * np.power(c, 1 / 2.4) - 0.055)


M1 = np.array([[0.4122214708, 0.5363325363, 0.0514459929],
               [0.2119034982, 0.6806995451, 0.1073969566],
               [0.0883024619, 0.2817188376, 0.6299787005]])
M2 = np.array([[0.2104542553, 0.7936177850, -0.0040720468],
               [1.9779984951, -2.4285922050, 0.4505937099],
               [0.0259040371, 0.7827717662, -0.8086757660]])


def rgb_to_oklab(rgb):
    lin = srgb_to_linear(rgb)
    lms = lin @ M1.T
    lms = np.cbrt(lms)
    return lms @ M2.T


def oklab_to_rgb(lab):
    lms = lab @ np.linalg.inv(M2).T
    lms = lms ** 3
    lin = lms @ np.linalg.inv(M1).T
    return linear_to_srgb(lin)


def recolor(rgb):
    """rgb: float array (H,W,3) in [0,1]"""
    lab = rgb_to_oklab(rgb)
    L = np.clip(lab[..., 0], 0.0, 1.0) ** LIGHT_GAMMA
    a, b = lab[..., 1], lab[..., 2]
    C = np.sqrt(a * a + b * b)
    h = np.degrees(np.arctan2(b, a)) % 360.0

    # 蓝 -> 绿：线性压缩映射
    t = np.clip((h - SRC_H0) / (SRC_H1 - SRC_H0), 0.0, 1.0)
    h2 = DST_H0 + t * (DST_H1 - DST_H0)

    C2 = C * CHROMA_GAIN
    a2 = C2 * np.cos(np.radians(h2))
    b2 = C2 * np.sin(np.radians(h2))
    out = oklab_to_rgb(np.stack([L, a2, b2], axis=-1))

    # 超出 sRGB 色域的部分：沿彩度方向回退，保持亮度与色相
    bad = (out.min(axis=-1) < -0.001) | (out.max(axis=-1) > 1.001)
    if bad.any():
        lo, hi = np.zeros(bad.sum()), np.ones(bad.sum())
        for _ in range(18):
            mid = (lo + hi) / 2
            test = oklab_to_rgb(np.stack([L[bad], a2[bad] * mid, b2[bad] * mid], axis=-1))
            ok = (test.min(axis=-1) >= -0.001) & (test.max(axis=-1) <= 1.001)
            hi = np.where(ok, mid, hi)
            lo = np.where(ok, lo, mid)
        out[bad] = oklab_to_rgb(np.stack([L[bad], a2[bad] * hi, b2[bad] * hi], axis=-1))
    return np.clip(out, 0.0, 1.0)


# ---------- 几何 ----------
def body_bbox(arr):
    """按饱和度找出主体（图标本体是饱和蓝，外圈白底与淡蓝阴影不饱和）"""
    mn = arr.min(axis=2)
    S = mn < 0.70
    rows = np.where(S.any(axis=1))[0]
    cols = np.where(S.any(axis=0))[0]
    return cols.min(), cols.max() + 1, rows.min(), rows.max() + 1, S


def bleed(arr, valid, iters=10):
    """把内部有效像素的颜色向外扩，避免透明后露白边"""
    arr = arr.copy()
    valid = valid.copy()
    for _ in range(iters):
        if valid.all():
            break
        acc = np.zeros_like(arr)
        cnt = np.zeros(valid.shape, dtype=np.float32)
        v = valid.astype(np.float32)[..., None]
        for dy in (-1, 0, 1):
            for dx in (-1, 0, 1):
                if dx == 0 and dy == 0:
                    continue
                acc += np.roll(np.roll(arr * v, dy, 0), dx, 1)
                cnt += np.roll(np.roll(v[..., 0], dy, 0), dx, 1)
        new = (~valid) & (cnt > 0)
        arr[new] = acc[new] / cnt[new][..., None]
        valid = valid | new
    return arr, valid


def rounded_alpha(size, ratio, ss=4):
    S = size * ss
    r = int(round(S * ratio))
    img = Image.new("L", (S, S), 0)
    ImageDraw.Draw(img).rounded_rectangle([0, 0, S - 1, S - 1], radius=r, fill=255)
    return np.asarray(img.resize((size, size), Image.LANCZOS), dtype=np.float32) / 255.0


def build_master():
    src = Image.open(SRC).convert("RGB")
    arr = np.asarray(src, dtype=np.float32) / 255.0
    x0, x1, y0, y1, S = body_bbox(arr)

    # 主体轮廓：先取每行/每列的最外侧饱和像素，构成分布在边缘的"外轮廓"
    # 内部白色（羽毛、气泡）不参与轮廓判断
    inside = np.zeros(S.shape, dtype=bool)
    for y in range(y0, y1):
        r = np.where(S[y, x0:x1])[0]
        if r.size:
            inside[y, x0 + r.min():x0 + r.max() + 1] = True
    for x in range(x0, x1):
        c = np.where(S[y0:y1, x])[0]
        if c.size:
            inside[y0 + c.min():y0 + c.max() + 1, x] = True

    # 向内收 2px 得到"可信像素"，其余由 bleed 填充
    core = inside.copy()
    for _ in range(2):
        nxt = core.copy()
        for dy, dx in ((1, 0), (-1, 0), (0, 1), (0, -1)):
            nxt &= np.roll(np.roll(core, dy, 0), dx, 1)
        core = nxt

    art, valid = bleed(arr, core, iters=12)

    # 裁到主体外框（留 8px 余量）后拉伸到正方形
    pad = 8
    cx0, cx1 = max(0, x0 - pad), min(arr.shape[1], x1 + pad)
    cy0, cy1 = max(0, y0 - pad), min(arr.shape[0], y1 + pad)
    art = art[cy0:cy1, cx0:cx1]
    art_img = Image.fromarray((np.clip(art, 0, 1) * 255 + 0.5).astype(np.uint8), "RGB")
    art_img = art_img.resize((MASTER, MASTER), Image.LANCZOS)

    rgb = recolor(np.asarray(art_img, dtype=np.float32) / 255.0)
    alpha = rounded_alpha(MASTER, CORNER_RATIO)

    out = np.dstack([rgb, alpha[..., None]])
    return Image.fromarray((out * 255 + 0.5).astype(np.uint8), "RGBA")


def main():
    global DST_H0, DST_H1, CHROMA_GAIN, LIGHT_GAMMA
    import argparse
    p = argparse.ArgumentParser(description="LocalLingo 图标生成")
    p.add_argument("--hue0", type=float, default=DST_H0, help="浅色区目标色相（OKLCh 度）")
    p.add_argument("--hue1", type=float, default=DST_H1, help="深色区目标色相")
    p.add_argument("--chroma", type=float, default=CHROMA_GAIN, help="彩度增益")
    p.add_argument("--gamma", type=float, default=LIGHT_GAMMA, help="亮度曲线，<1 提亮")
    p.add_argument("--name", default="LocalLingo", help="输出文件名前缀")
    a = p.parse_args()
    DST_H0, DST_H1, CHROMA_GAIN, LIGHT_GAMMA = a.hue0, a.hue1, a.chroma, a.gamma

    os.makedirs(OUT_PNG, exist_ok=True)
    master = build_master()
    master.save(os.path.join(OUT_PNG, f"{a.name}-{MASTER}.png"))

    for s in SIZES:
        if s == MASTER:
            continue
        im = master.resize((s, s), Image.LANCZOS)
        im.save(os.path.join(OUT_PNG, f"{a.name}-{s}.png"))

    ico_base = master.resize((256, 256), Image.LANCZOS)
    ico_sizes = [(s, s) for s in (16, 24, 32, 48, 64, 128, 256)]
    ico_path = OUT_ICO if a.name == "LocalLingo" else os.path.join(HERE, f"{a.name}.ico")
    ico_base.save(ico_path, format="ICO", sizes=ico_sizes)
    print("ok ->", OUT_PNG, ico_path)


if __name__ == "__main__":
    main()
