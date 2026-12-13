"""验证两件事：地址栏 / 搜索框分界可拖动，以及搜索结果弹层里 ↑↓ 能选行。

用法:
    python tools/split_search_test.py            # 拖动分界 + 搜索框方向键
    python tools/split_search_test.py drag       # 只测拖动
    python tools/split_search_test.py keys       # 只测方向键
"""
import ctypes
import ctypes.wintypes as wt
import json
import os
import subprocess
import sys
import time

import cv2

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import wincap

user32 = wincap.user32

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.abspath(os.path.join(HERE, ".."))
EXE = os.path.join(ROOT, "src", "NanoExplorer", "bin", "Release", "net48", "NanoExplorer.exe")
CFG = os.path.join(os.environ["APPDATA"], "NanoExplorer", "settings.json")
SHOT = os.path.join(ROOT, "shot")

VK_DOWN, VK_UP, VK_RETURN, VK_ESCAPE, VK_CONTROL = 0x28, 0x26, 0x0D, 0x1B, 0x11
KEYEVENTF_KEYUP = 0x0002
KEYEVENTF_UNICODE = 0x0004
INPUT_KEYBOARD = 1


class KEYBDINPUT(ctypes.Structure):
    _fields_ = [("wVk", wt.WORD), ("wScan", wt.WORD), ("dwFlags", wt.DWORD),
                ("time", wt.DWORD), ("dwExtraInfo", ctypes.POINTER(ctypes.c_ulong))]


class _INPUTUNION(ctypes.Union):
    _fields_ = [("ki", KEYBDINPUT), ("padding", ctypes.c_byte * 32)]


class INPUT(ctypes.Structure):
    _fields_ = [("type", wt.DWORD), ("u", _INPUTUNION)]


def send_inputs(items):
    arr = (INPUT * len(items))()
    for i, it in enumerate(items):
        arr[i].type = INPUT_KEYBOARD
        arr[i].u.ki = it
    user32.SendInput(len(items), arr, ctypes.sizeof(INPUT))


def type_text(text):
    for ch in text:
        down = KEYBDINPUT(0, ord(ch), KEYEVENTF_UNICODE, 0, None)
        up = KEYBDINPUT(0, ord(ch), KEYEVENTF_UNICODE | KEYEVENTF_KEYUP, 0, None)
        send_inputs([down, up])
        time.sleep(0.03)


def press(vk, times=1):
    for _ in range(times):
        send_inputs([KEYBDINPUT(vk, 0, 0, 0, None),
                     KEYBDINPUT(vk, 0, KEYEVENTF_KEYUP, 0, None)])
        time.sleep(0.35)


def click(x, y):
    user32.SetCursorPos(x, y)
    time.sleep(0.12)
    user32.mouse_event(0x0002, 0, 0, 0, 0)
    time.sleep(0.05)
    user32.mouse_event(0x0004, 0, 0, 0, 0)
    time.sleep(0.35)


def drag(x1, y1, x2, y2, steps=18):
    user32.SetCursorPos(x1, y1)
    time.sleep(0.25)
    user32.mouse_event(0x0002, 0, 0, 0, 0)
    time.sleep(0.15)
    for i in range(1, steps + 1):
        user32.SetCursorPos(int(x1 + (x2 - x1) * i / steps), int(y1 + (y2 - y1) * i / steps))
        time.sleep(0.02)
    time.sleep(0.2)
    user32.mouse_event(0x0004, 0, 0, 0, 0)
    time.sleep(0.5)


def write_cfg(**kw):
    d = {}
    if os.path.exists(CFG):
        d = json.load(open(CFG, encoding="utf-8"))
    d.update(kw)
    os.makedirs(os.path.dirname(CFG), exist_ok=True)
    json.dump(d, open(CFG, "w", encoding="utf-8"), ensure_ascii=False)
    return d


def toolbar_rows(app):
    """工具栏的横坐标分段，用来看分界线的位置。"""
    arr = wincap.grab(app)
    h, w, _ = arr.shape
    r = wincap.window_rect(app)
    seg = wincap.segments(arr, 96, min_len=2)
    return arr, r, w, seg


def toolbar_row(arr):
    """地址栏 / 搜索框那一带的纵向中线（设备像素）。

    地址栏底色随主题变（浅色 #F1F3F4、深色 #303134），这里不认具体色：
    那一行里大部分像素是同一个"非工具栏底色"的颜色，就判定为输入条所在行。
    """
    h, w, _ = arr.shape
    band = []
    for y in range(70, min(h, 200)):
        row = arr[y]
        seg = [tuple(row[x][:3]) for x in range(340, min(900, w))]
        counts = {}
        for c in seg:
            counts[c] = counts.get(c, 0) + 1
        color, n = max(counts.items(), key=lambda kv: kv[1])
        bg = tuple(row[4][:3])
        if color != bg and n > len(seg) * 0.5:
            band.append(y)

    if not band:
        return 150

    runs, cur = [], [band[0]]
    for y in band[1:]:
        if y - cur[-1] <= 2:
            cur.append(y)
        else:
            runs.append(cur)
            cur = [y]
    runs.append(cur)
    best = max(runs, key=len)
    return (best[0] + best[-1]) // 2


def find_splitter(arr, y):
    """地址栏与搜索框之间那道分界竖线的 x（设备像素）。

    判据：一列像素在纵向上一段（±12px）颜色完全一致，而且既不是输入条底色
    也不是工具栏底色 —— 那就是我们画的分界线（文字笔画不会这么长）。
    """
    row = arr[y]
    bar = tuple(row[420][:3])      # 地址栏底色
    bg = tuple(row[4][:3])         # 工具栏底色

    for x in range(320, arr.shape[1] - 40):
        c = tuple(arr[y, x][:3])
        if c == bar or c == bg:
            continue
        if not all(tuple(arr[yy, x][:3]) == c for yy in range(y - 12, y + 13)):
            continue

        # 分界线两侧留白（工具栏底色），再往外才是输入条
        left_bg = tuple(arr[y, x - 3][:3]) == bg
        right_bg = tuple(arr[y, x + 3][:3]) == bg
        if left_bg and right_bg:
            return x
    return None


def main():
    mode = sys.argv[1] if len(sys.argv) > 1 else "all"

    write_cfg(theme="Light", viewMode="details", lastPath="C:\\Windows\\System32",
              windowMaximized=False, searchBoxWidth=232)

    subprocess.run(["taskkill", "/IM", "NanoExplorer.exe", "/F"],
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    time.sleep(1.2)
    proc = subprocess.Popen([EXE])
    hidden = []
    try:
        time.sleep(8)
        app = wincap.find_app()
        hidden = wincap.minimize_others(app)
        wincap.foreground(app)
        time.sleep(1.2)

        if mode in ("all", "drag"):
            arr = wincap.grab(app)
            cv2.imwrite(os.path.join(SHOT, "tmp-split-before.png"), arr)
            y = toolbar_row(arr)
            x = find_splitter(arr, y)
            print("toolbar row y=%d, splitter x=%s" % (y, x))

            if x:
                rect = wincap.window_rect(app)
                drag(rect.left + x, rect.top + y, rect.left + x - 130, rect.top + y)
                arr2 = wincap.grab(app)
                cv2.imwrite(os.path.join(SHOT, "tmp-split-after.png"), arr2)
                print("after drag splitter x=%s" % find_splitter(arr2, toolbar_row(arr2)))
            else:
                print("!! 没找到分界线")

        if mode in ("all", "keys"):
            # 点搜索框（工具栏最右侧那条，避开右边两个按钮）
            arr = wincap.grab(app)
            y = toolbar_row(arr)
            rect = wincap.window_rect(app)
            w = arr.shape[1]
            press(VK_ESCAPE)          # 先清掉可能残留的弹层
            click(rect.left + w - 180, rect.top + y)
            time.sleep(0.4)
            type_text("explorer.exe")
            time.sleep(1.6)
            cv2.imwrite(os.path.join(SHOT, "tmp-keys-0.png"), wincap.grab(app))

            press(VK_DOWN, 2)
            cv2.imwrite(os.path.join(SHOT, "tmp-keys-1.png"), wincap.grab(app))
            press(VK_UP)
            cv2.imwrite(os.path.join(SHOT, "tmp-keys-2.png"), wincap.grab(app))
            press(VK_DOWN, 3)
            cv2.imwrite(os.path.join(SHOT, "tmp-keys-3.png"), wincap.grab(app))
            print("keys done")
    finally:
        proc.kill()
        time.sleep(0.4)
        wincap.restore(hidden)
        if os.path.exists(CFG):
            d = json.load(open(CFG, encoding="utf-8"))
            print("saved searchBoxWidth =", d.get("searchBoxWidth"))


if __name__ == "__main__":
    main()
