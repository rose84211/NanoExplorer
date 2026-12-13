"""启动应用 -> 收进托盘 -> 截整屏，确认托盘图标确实出现了。"""
import ctypes
import ctypes.wintypes as wt
import os
import subprocess
import time

import cv2
import numpy as np

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.environ.get("NANO_TEST_EXE", os.path.join(ROOT, "dist", "NanoExplorer.exe"))
SHOT = os.path.join(ROOT, "shot", "v095-tray.png")

user32 = ctypes.windll.user32
gdi32 = ctypes.windll.gdi32
CB = ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)


def grab_screen():
    user32.SetProcessDPIAware()
    w = user32.GetSystemMetrics(78)   # SM_CXVIRTUALSCREEN
    h = user32.GetSystemMetrics(79)
    x = user32.GetSystemMetrics(76)
    y = user32.GetSystemMetrics(77)

    hdc = user32.GetDC(0)
    mem = gdi32.CreateCompatibleDC(hdc)
    bmp = gdi32.CreateCompatibleBitmap(hdc, w, h)
    gdi32.SelectObject(mem, bmp)
    gdi32.BitBlt(mem, 0, 0, w, h, hdc, x, y, 0x00CC0020)

    class BITMAPINFOHEADER(ctypes.Structure):
        _fields_ = [("biSize", wt.DWORD), ("biWidth", wt.LONG), ("biHeight", wt.LONG),
                    ("biPlanes", wt.WORD), ("biBitCount", wt.WORD),
                    ("biCompression", wt.DWORD), ("biSizeImage", wt.DWORD),
                    ("biXPelsPerMeter", wt.LONG), ("biYPelsPerMeter", wt.LONG),
                    ("biClrUsed", wt.DWORD), ("biClrImportant", wt.DWORD)]

    bi = BITMAPINFOHEADER()
    bi.biSize = ctypes.sizeof(BITMAPINFOHEADER)
    bi.biWidth = w
    bi.biHeight = -h
    bi.biPlanes = 1
    bi.biBitCount = 32
    bi.biCompression = 0

    buf = ctypes.create_string_buffer(w * h * 4)
    gdi32.GetDIBits(mem, bmp, 0, h, buf, ctypes.byref(bi), 0)
    gdi32.DeleteObject(bmp)
    gdi32.DeleteDC(mem)
    user32.ReleaseDC(0, hdc)

    img = np.frombuffer(buf, dtype=np.uint8).reshape(h, w, 4)
    return cv2.cvtColor(img[:, :, :3], cv2.COLOR_BGR2RGB)


def main():
    subprocess.run(["taskkill", "/IM", "NanoExplorer.exe", "/F"], capture_output=True)
    time.sleep(1.0)

    proc = subprocess.Popen([EXE])
    time.sleep(8.0)
    print("启动 =", proc.poll() is None)

    hwnd = None

    def cb(h, l):
        nonlocal hwnd
        p = wt.DWORD()
        user32.GetWindowThreadProcessId(h, ctypes.byref(p))
        if p.value != proc.pid:
            return True
        c = ctypes.create_unicode_buffer(64)
        user32.GetClassNameW(h, c, 64)
        if c.value.startswith("HwndWrapper") and user32.IsWindowVisible(h):
            hwnd = int(h)
        return True

    user32.EnumWindows(CB(cb), 0)
    print("主窗口 =", hex(hwnd) if hwnd else None)

    user32.PostMessageW(hwnd, 0x0010, 0, 0)
    time.sleep(2.5)
    print("收进托盘后进程存活 =", proc.poll() is None,
          "窗口可见 =", user32.IsWindowVisible(hwnd))

    img = grab_screen()
    print("屏幕尺寸 =", img.shape)
    cv2.imwrite(SHOT, cv2.cvtColor(img, cv2.COLOR_RGB2BGR))
    print("截图 =", SHOT)


main()
