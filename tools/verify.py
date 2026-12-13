import ctypes
import os
import ctypes.wintypes as wt
import subprocess
import sys
import time

import numpy as np
import cv2

user32 = ctypes.windll.user32
gdi32 = ctypes.windll.gdi32

# 自己先声明 DPI 感知，否则 GetWindowRect / BitBlt 拿到的都是虚拟化坐标，
# 截图会被系统缩放一次，点坐标也就全错位了。
try:
    user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
except Exception:
    try:
        user32.SetProcessDPIAware()
    except Exception:
        pass

WM_MOUSEMOVE = 0x0200
WM_LBUTTONDOWN = 0x0201
WM_LBUTTONUP = 0x0202
WM_LBUTTONDBLCLK = 0x0203
MK_LBUTTON = 0x0001
MOUSEEVENTF_LEFTDOWN = 0x0002
MOUSEEVENTF_LEFTUP = 0x0004

SW_MINIMIZE = 6
SW_RESTORE = 9
SRCCOPY = 0x00CC0020
CAPTUREBLT = 0x40000000
SWP_NOSIZE = 0x0001
SWP_NOMOVE = 0x0002
SWP_SHOWWINDOW = 0x0040
SWP_NOACTIVATE = 0x0010
HWND_TOP = 0

SHELL_CLASSES = {"Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
                 "DV2ControlHost", "Windows.UI.Core.CoreWindow", "IME"}


class RECT(ctypes.Structure):
    _fields_ = [("left", wt.LONG), ("top", wt.LONG), ("right", wt.LONG), ("bottom", wt.LONG)]


def find_app():
    hwnd = user32.FindWindowW(None, "NanoExplorer")
    if hwnd:
        return hwnd

    hits = []

    @ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
    def cb(h, l):
        buf = ctypes.create_unicode_buffer(256)
        user32.GetWindowTextW(h, buf, 256)
        if "NanoExplorer" in buf.value:
            hits.append(h)
        return True

    user32.EnumWindows(cb, 0)
    return hits[0] if hits else None


def minimize_others(app):
    hidden = []

    @ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
    def cb(h, l):
        if h == app or not user32.IsWindowVisible(h):
            return True
        buf = ctypes.create_unicode_buffer(256)
        user32.GetWindowTextW(h, buf, 256)
        if not buf.value:
            return True
        cls = ctypes.create_unicode_buffer(256)
        user32.GetClassNameW(h, cls, 256)
        if cls.value in SHELL_CLASSES:
            return True
        if user32.GetWindowLongW(h, -20) & 0x00000080:  # WS_EX_TOOLWINDOW
            return True
        user32.ShowWindow(h, SW_MINIMIZE)
        hidden.append(h)
        return True

    user32.EnumWindows(cb, 0)
    return hidden


def foreground(app):
    # 只在真的最小化时才 SW_RESTORE：对最大化窗口调用它会让 WPF 回到普通状态，
    # 窗口矩形随之变化，之后所有点击坐标就全错位了。
    if user32.IsIconic(app):
        user32.ShowWindow(app, SW_RESTORE)
    user32.SetWindowPos(app, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW)
    user32.SetForegroundWindow(app)
    time.sleep(0.6)


def capture_window(app, out):
    rect = RECT()
    user32.GetWindowRect(app, ctypes.byref(rect))
    w, h = rect.right - rect.left, rect.bottom - rect.top
    if w <= 0 or h <= 0:
        print("bad rect")
        return

    hdc = user32.GetDC(0)
    mem = gdi32.CreateCompatibleDC(hdc)
    bmp = gdi32.CreateCompatibleBitmap(hdc, w, h)
    gdi32.SelectObject(mem, bmp)
    gdi32.BitBlt(mem, 0, 0, w, h, hdc, rect.left, rect.top, SRCCOPY | CAPTUREBLT)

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
    print("captured %s %dx%d" % (out, w, h), flush=True)


def click(hwnd, x, y, double=False):
    """用真实鼠标输入点击。

    之前用 PostMessage 发 WM_LBUTTONDOWN，坐标要自己换算成客户区像素，稍有偏差就点错目标；
    这里改成 SetCursorPos + mouse_event，直接给屏幕绝对坐标（截图坐标 + 窗口原点），所见即所点。
    """
    rect = RECT()
    user32.GetWindowRect(hwnd, ctypes.byref(rect))
    sx, sy = rect.left + x, rect.top + y

    user32.SetCursorPos(sx, sy)
    time.sleep(0.15)
    user32.mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, 0)
    time.sleep(0.08)
    user32.mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, 0)

    if double:
        time.sleep(0.12)
        user32.mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, 0)
        time.sleep(0.08)
        user32.mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, 0)

    print("click screen %d,%d (win %d,%d)" % (sx, sy, x, y), flush=True)


def main():
    exe = sys.argv[1]
    steps = sys.argv[2:]

    subprocess.run(["taskkill", "/IM", "NanoExplorer.exe", "/F"],
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    time.sleep(1.0)
    args = [exe] + os.environ.get("APP_ARGS", "").split()
    subprocess.Popen(args)
    time.sleep(5.0)

    app = find_app()
    if not app:
        print("window not found")
        return

    hidden = minimize_others(app)
    foreground(app)

    print("app=%d covered=%d fg=%d" % (app, len(hidden), user32.GetForegroundWindow()), flush=True)

    wr = RECT(); user32.GetWindowRect(app, ctypes.byref(wr))
    cr = wt.RECT(); user32.GetClientRect(app, ctypes.byref(cr))
    pt = wt.POINT(0, 0); user32.ClientToScreen(app, ctypes.byref(pt))
    print("win=(%d,%d)-(%d,%d) client=%dx%d clientOrigin=(%d,%d)" % (
        wr.left, wr.top, wr.right, wr.bottom, cr.right, cr.bottom, pt.x, pt.y), flush=True)

    scale = 1.0
    try:
        scale = user32.GetDpiForWindow(app) / 96.0
    except Exception:
        pass

    try:
        for step in steps:
            name, _, value = step.partition(":")
            if name == "wait":
                time.sleep(float(value))
            elif name == "shot":
                foreground(app)
                capture_window(app, value)
            elif name == "click":
                x, y = value.split(",")
                click(app, int(x), int(y))
                time.sleep(0.9)
            elif name == "focus":
                foreground(app)
            elif name == "hotkey":
                vks = [int(v, 0) for v in value.split(",")]
                for vk in vks:
                    user32.keybd_event(vk, 0, 0, 0)
                    time.sleep(0.05)
                for vk in reversed(vks):
                    user32.keybd_event(vk, 0, 2, 0)
                    time.sleep(0.05)
                print("hotkey %s" % value, flush=True)
                time.sleep(0.8)
            elif name == "key":
                user32.PostMessageW(app, 0x0100, int(value), 0)
                time.sleep(0.05)
                user32.PostMessageW(app, 0x0101, int(value), 0)
                print("key %s" % value, flush=True)
                time.sleep(0.5)
            elif name == "dclick":
                x, y = value.split(",")
                click(app, int(x), int(y), True)
                time.sleep(1.8)
    finally:
        subprocess.run(["taskkill", "/IM", "NanoExplorer.exe", "/F"],
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        for h in hidden:
            user32.ShowWindow(h, SW_RESTORE)


main()
