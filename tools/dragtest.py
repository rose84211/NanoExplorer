"""验证标签栏空白处按住左键拖动窗口位置，以及拖动标签重排。

用法：
    python tools/dragtest.py <exe> <mode>
mode:
    drag-window   最大化状态下从标签栏空白处拖动，应先还原再跟随光标
    drag-tab      拖第 1 个标签到最右侧空白处，检查顺序变化
"""
import ctypes
import ctypes.wintypes as wt
import os
import subprocess
import sys
import time

import cv2
import numpy as np

user32 = ctypes.windll.user32
gdi32 = ctypes.windll.gdi32

try:
    user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
except Exception:
    try:
        user32.SetProcessDPIAware()
    except Exception:
        pass

MOUSEEVENTF_LEFTDOWN = 0x0002
MOUSEEVENTF_LEFTUP = 0x0004
SW_MINIMIZE = 6
SW_RESTORE = 9
SWP_NOMOVE = 0x0001
SWP_NOSIZE = 0x0002
SWP_SHOWWINDOW = 0x0040
SWP_NOACTIVATE = 0x0010
HWND_TOP = 0
HWND_TOPMOST = -1
HWND_NOTOPMOST = -2
SRCCOPY = 0x00CC0020
CAPTUREBLT = 0x40000000


class RECT(ctypes.Structure):
    _fields_ = [("left", wt.LONG), ("top", wt.LONG), ("right", wt.LONG), ("bottom", wt.LONG)]


def rect_of(hwnd):
    r = RECT()
    user32.GetWindowRect(hwnd, ctypes.byref(r))
    return r.left, r.top, r.right - r.left, r.bottom - r.top


def capture(hwnd, out):
    x, y, w, h = rect_of(hwnd)
    hdc = user32.GetDC(0)
    mem = gdi32.CreateCompatibleDC(hdc)
    bmp = gdi32.CreateCompatibleBitmap(hdc, w, h)
    gdi32.SelectObject(mem, bmp)
    gdi32.BitBlt(mem, 0, 0, w, h, hdc, x, y, SRCCOPY | CAPTUREBLT)

    class BIH(ctypes.Structure):
        _fields_ = [("biSize", wt.DWORD), ("biWidth", wt.LONG), ("biHeight", wt.LONG),
                    ("biPlanes", wt.WORD), ("biBitCount", wt.WORD), ("biCompression", wt.DWORD),
                    ("biSizeImage", wt.DWORD), ("biXPelsPerMeter", wt.LONG),
                    ("biYPelsPerMeter", wt.LONG), ("biClrUsed", wt.DWORD), ("biClrImportant", wt.DWORD)]

    class BI(ctypes.Structure):
        _fields_ = [("bmiHeader", BIH), ("bmiColors", wt.DWORD * 3)]

    bi = BI()
    bi.bmiHeader.biSize = ctypes.sizeof(BIH)
    bi.bmiHeader.biWidth = w
    bi.bmiHeader.biHeight = -h
    bi.bmiHeader.biPlanes = 1
    bi.bmiHeader.biBitCount = 32

    buf = ctypes.create_string_buffer(w * h * 4)
    gdi32.GetDIBits(mem, bmp, 0, h, buf, ctypes.byref(bi), 0)
    gdi32.DeleteObject(bmp)
    gdi32.DeleteDC(mem)
    user32.ReleaseDC(0, hdc)

    arr = np.frombuffer(buf.raw, dtype=np.uint8).reshape((h, w, 4))
    cv2.imwrite(out, arr[:, :, :3])
    print("captured", out, w, h, flush=True)


def click(hwnd, x, y):
    left, top, _, _ = rect_of(hwnd)
    sx, sy = left + x, top + y
    user32.SetCursorPos(sx, sy)
    time.sleep(0.15)
    user32.mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, 0)
    time.sleep(0.08)
    user32.mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, 0)
    time.sleep(0.2)


def key_combo(hwnd, vk_mod, vk_key):
    user32.SetForegroundWindow(hwnd)
    time.sleep(0.25)
    user32.keybd_event(vk_mod, 0, 0, 0)
    user32.keybd_event(vk_key, 0, 0, 0)
    time.sleep(0.08)
    user32.keybd_event(vk_key, 0, 2, 0)
    user32.keybd_event(vk_mod, 0, 2, 0)


def drag(hwnd, x1, y1, x2, y2, steps=24):
    left, top, _, _ = rect_of(hwnd)
    sx, sy = left + x1, top + y1
    ex, ey = left + x2, top + y2

    user32.SetCursorPos(sx, sy)
    time.sleep(0.25)
    user32.mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, 0)
    time.sleep(0.2)

    for i in range(1, steps + 1):
        user32.SetCursorPos(sx + (ex - sx) * i // steps, sy + (ey - sy) * i // steps)
        time.sleep(0.03)

    time.sleep(0.2)
    user32.mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, 0)
    time.sleep(0.7)
    print("drag (%d,%d) -> (%d,%d)" % (x1, y1, x2, y2), flush=True)


def shot_path(name):
    out = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "shot", name)
    out = os.path.abspath(out)
    os.makedirs(os.path.dirname(out), exist_ok=True)
    return out


def main():
    exe = sys.argv[1]
    mode = sys.argv[2]

    subprocess.run(["taskkill", "/IM", "NanoExplorer.exe", "/F"],
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    time.sleep(1.2)

    subprocess.Popen([exe])
    time.sleep(5)

    hwnd = user32.FindWindowW(None, "NanoExplorer")
    print("hwnd", hwnd, "rect", rect_of(hwnd), flush=True)

    # 窗口可能还停在副屏或上一次拖到的位置：拉回主屏左上角并置前，截图和点击才稳。
    # 置顶再截图：窗口可能被别的程序盖住，BitBlt 只抓屏幕可见内容
    user32.SetWindowPos(hwnd, HWND_TOPMOST, 120, 60, 0, 0,
                        SWP_NOSIZE | SWP_SHOWWINDOW)
    user32.SetForegroundWindow(hwnd)
    time.sleep(1.0)
    print("placed", rect_of(hwnd), flush=True)

    if mode == "drag-window":
        before = rect_of(hwnd)
        # 标签栏右侧空白处（最大化时 + 按钮之后全是空白）
        drag(hwnd, 1400, 26, 1150, 330)
        after = rect_of(hwnd)
        print("before", before, "after", after, flush=True)
        capture(hwnd, shot_path("drag-window.png"))

    elif mode == "anim":
        # 用 Ctrl+T 建新标签，比点坐标可靠（不同 DPI 下 + 按钮位置会变）
        for _ in range(2):
            key_combo(hwnd, 0x11, 0x54)   # Ctrl + T
            time.sleep(1.0)
        capture(hwnd, shot_path("anim-0-before.png"))

        left, top, _, _ = rect_of(hwnd)
        user32.SetCursorPos(left + 80, top + 26)
        time.sleep(0.2)
        user32.mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, 0)
        time.sleep(0.2)
        step = 0
        for x in (200, 320, 460, 600, 760):
            user32.SetCursorPos(left + x, top + 26)
            time.sleep(0.35)
            step += 1
            capture(hwnd, shot_path("anim-%d-x%d.png" % (step, x)))
        user32.mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, 0)
        time.sleep(0.12)
        capture(hwnd, shot_path("anim-9-release.png"))
        time.sleep(0.6)
        capture(hwnd, shot_path("anim-10-final.png"))

    elif mode == "drag-tab":
        # 先建两个新标签（默认打开"此电脑"），这样第一格是 Windows、后面两格是此电脑
        for _ in range(2):
            click(hwnd, 190, 26)
            time.sleep(0.9)
        capture(hwnd, shot_path("drag-tab-before.png"))
        # 把第 1 个标签拖到标签条右侧的空白区域
        drag(hwnd, 80, 26, 900, 26, steps=30)
        capture(hwnd, shot_path("drag-tab-after.png"))
        print("tab order captured", flush=True)


if __name__ == "__main__":
    main()
