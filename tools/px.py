import cv2, sys, numpy as np
# 用法: px.py 图.png x,y  [x,y ...]  —— 打印每个点的 BGR 与周围 9x9 均值
im = cv2.imread(sys.argv[1])
print("shape", im.shape)
for tok in sys.argv[2:]:
    x, y = [int(v) for v in tok.split(",")]
    patch = im[max(0,y-4):y+5, max(0,x-4):x+5]
    b, g, r = patch.reshape(-1,3).mean(axis=0)
    px = im[y, x]
    print("%-10s px=#%02X%02X%02X  avg=#%02X%02X%02X" % (tok, px[2], px[1], px[0], int(r), int(g), int(b)))
