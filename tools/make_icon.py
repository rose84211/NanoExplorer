"""生成 NanoExplorer 的应用图标（多尺寸 .ico + 预览 PNG）。

思路：在 1024 画布上 4 倍超采样绘制（圆角矩形/圆/线条都是离散像素，
放大后缩小能拿到干净的抗锯齿边），再按需降到各档尺寸打包成 ICO。
ICO 内部用 PNG 负载：Vista 以后系统都支持，文件也更小。
"""
import os
import struct

import cv2
import numpy as np

S = 1024          # 超采样画布
OUT_ICO = "src/NanoExplorer/Assets/app.ico"
OUT_PNG = "shot/icon-preview.png"


def rr_mask(w, h, radius, x0, y0, x1, y1):
    """圆角矩形掩码（0/1）。"""
    m = np.zeros((h, w), np.uint8)
    x0, y0, x1, y1 = [int(round(v)) for v in (x0, y0, x1, y1)]
    r = int(round(radius))
    cv2.rectangle(m, (x0 + r, y0), (x1 - r, y1), 255, -1)
    cv2.rectangle(m, (x0, y0 + r), (x1, y1 - r), 255, -1)
    for cx, cy in ((x0 + r, y0 + r), (x1 - r, y0 + r),
                   (x0 + r, y1 - r), (x1 - r, y1 - r)):
        cv2.circle(m, (cx, cy), r, 255, -1)
    return m


def blend(base, color, mask, alpha=1.0):
    """把纯色 color 按掩码（可乘 alpha）画到 base 上。"""
    a = (mask.astype(np.float32) / 255.0) * alpha
    a = a[..., None]
    return (base.astype(np.float32) * (1 - a) + np.array(color, np.float32) * a).astype(np.uint8)


def draw():
    top = np.array([246, 128, 56], np.float32)     # BGR #3880F6
    bottom = np.array([150, 58, 22], np.float32)   # BGR #163A96

    grad = np.zeros((S, S, 3), np.float32)
    for y in range(S):
        t = y / (S - 1)
        grad[y, :, :] = top * (1 - t) + bottom * t

    # ---------- 圆角方块底 ----------
    canvas = np.zeros((S, S, 3), np.uint8)
    tile = rr_mask(S, S, 232, 56, 56, 968, 968)
    canvas[:] = blend(canvas, grad.mean(axis=0), np.zeros_like(tile))  # 保持形状
    canvas = blend(canvas, (0, 0, 0), tile, 0.0)
    canvas = (grad * (tile.astype(np.float32) / 255.0)[..., None]).astype(np.uint8)

    # 顶部一道浅色高光，避免大色块发闷
    glow = np.zeros((S, S), np.uint8)
    cv2.ellipse(glow, (512, 150), (420, 260), 0, 0, 360, 255, -1)
    glow = cv2.GaussianBlur(glow, (0, 0), 150)      # 羽化，避免看到椭圆的硬边
    canvas = blend(canvas, (255, 255, 255), glow & tile, 0.16)

    # ---------- 文件夹 ----------
    white = (255, 255, 255)
    tab = rr_mask(S, S, 34, 214, 300, 566, 452)
    body = rr_mask(S, S, 52, 214, 396, 826, 792)
    canvas = blend(canvas, white, tab | body, 0.97)

    # 文件夹下沿压一点灰，给体积感
    shade = rr_mask(S, S, 52, 214, 700, 826, 792) & body
    canvas = blend(canvas, (222, 226, 234), shade, 0.55)

    # ---------- 右下角放大镜徽标 ----------
    cx, cy, R = 748, 700, 186
    disc = np.zeros((S, S), np.uint8)
    cv2.circle(disc, (cx, cy), R, 255, -1, lineType=cv2.LINE_AA)

    ring = np.zeros((S, S), np.uint8)
    cv2.circle(ring, (cx, cy), R, 255, 34, lineType=cv2.LINE_AA)

    canvas = blend(canvas, (150, 62, 24), disc)      # 深蓝底盘 BGR #183E96
    canvas = blend(canvas, white, ring)              # 白圈

    lens = np.zeros((S, S), np.uint8)
    cv2.circle(lens, (cx - 14, cy - 14), 96, 255, 30, lineType=cv2.LINE_AA)
    handle = np.zeros((S, S), np.uint8)
    cv2.line(handle, (cx + 56, cy + 56), (cx + 128, cy + 128), 255, 44, lineType=cv2.LINE_AA)
    cv2.circle(handle, (cx + 56, cy + 56), 22, 255, -1, lineType=cv2.LINE_AA)
    cv2.circle(handle, (cx + 128, cy + 128), 22, 255, -1, lineType=cv2.LINE_AA)
    canvas = blend(canvas, white, lens | handle)

    # 圆角之外的区域必须 alpha=0：否则任务栏/资源管理器会给图标套一个黑方框
    return np.dstack([canvas, tile])


def resize(img, size):
    return cv2.resize(img, (size, size), interpolation=cv2.INTER_AREA)


def bmp_entry(img):
    """把一张 BGRA 图打包成 ICO 里的经典 BMP 条目（BITMAPINFOHEADER + XOR + AND）。

    不能用 PNG 负载：WPF 的 IconBitmapDecoder 解不了 PNG 压缩的 ICO 条目，
    Window.Icon 会直接抛"图像解码器无法对此图像进行解码"。
    """
    h, w = img.shape[:2]
    header = struct.pack("<IiiHHIIiiII", 40, w, h * 2, 1, 32, 0, w * h * 4, 0, 0, 0, 0)

    bgra = img if img.shape[2] == 4 else cv2.cvtColor(img, cv2.COLOR_BGR2BGRA)
    xor = np.flipud(bgra).tobytes()          # BMP 是自下而上存

    # AND 掩码：32 位图主要靠 alpha 通道，但老组件仍会读掩码，
    # 所以按"alpha 透明处 = 1"再把掩码填对，行要按 4 字节对齐。
    alpha = np.flipud(bgra[:, :, 3])
    bits = (alpha < 128).astype(np.uint8)
    row_bytes = ((w + 31) // 32) * 4
    mask = np.zeros((h, row_bytes), np.uint8)
    for y in range(h):
        for byte_i in range(row_bytes):
            value = 0
            for bit in range(8):
                x = byte_i * 8 + bit
                if x < w and bits[y, x]:
                    value |= 1 << (7 - bit)
            mask[y, byte_i] = value
    and_mask = mask.tobytes()

    return header + xor + and_mask


def write_ico(path, images):
    """images: [(size, bytes)]，按尺寸升序写 ICO。"""
    count = len(images)
    header = struct.pack("<HHH", 0, 1, count)
    offset = 6 + 16 * count
    entries, blobs = b"", b""
    for size, data in images:
        dim = 0 if size >= 256 else size
        entries += struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(data), offset)
        offset += len(data)
        blobs += data

    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "wb") as f:
        f.write(header + entries + blobs)


def main():
    art = draw()
    sizes = [16, 24, 32, 48, 64, 128, 256]
    images = []
    for size in sizes:
        small = resize(art, size)
        if size >= 256:
            # 256 用 PNG 压缩（微软的约定），其余用 BMP：体积能小一半以上
            images.append((size, cv2.imencode(".png", small)[1].tobytes()))
        else:
            images.append((size, bmp_entry(small)))

    write_ico(OUT_ICO, images)
    cv2.imwrite(OUT_PNG, resize(art, 256))
    print("ico", OUT_ICO, os.path.getsize(OUT_ICO), "bytes;", len(sizes), "sizes")


if __name__ == "__main__":
    main()
