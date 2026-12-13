"""截图 / 找窗口的公共辅助（供 tools 下几个探针脚本共用）。

踩过的坑：
- 直接 BitBlt 屏幕会抓到挡在前面的窗口（WorkBuddy 自己），必须先让目标窗口置顶、
  把其它带标题的窗口最小化（verify.py 里那套）；
- 窗口最大化时不要用 SW_RESTORE 拉前景，否则 WPF 会退回普通状态、坐标全乱。
"""
import ctypes
import ctypes.wintypes as wt
import time

user32 = ctypes.windll.user32
gdi32 = ctypes.windll.gdi32

try:
    user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
except Exception:
    pass

SRCCOPY = 0x00CC0020
CAPTUREBLT = 0x40000000
SW_MINIMIZE = 6
SW_RESTORE = 9
SWP_NOSIZE = 0x0001
SWP_NOMOVE = 0x0002
SWP_SHOWWINDOW = 0x0040
HWND_TOP = 0
HWND_TOPMOST = -1

SHELL_CLASSES = {"Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
                 "DV2ControlHost", "Windows.UI.Core.CoreWindow", "IME"}


class RECT(ctypes.Structure):
    _fields_ = [("left", wt.LONG), ("top", wt.LONG), ("right", wt.LONG), ("bottom", wt.LONG)]


class BIH(ctypes.Structure):
    _fields_ = [("biSize", wt.DWORD), ("biWidth", wt.LONG), ("biHeight", wt.LONG),
                ("biPlanes", wt.WORD), ("biBitCount", wt.WORD), ("biCompression", wt.DWORD),
                ("biSizeImage", wt.DWORD), ("biXPelsPerMeter", wt.LONG),
                ("biYPelsPerMeter", wt.LONG), ("biClrUsed", wt.DWORD), ("biClrImportant", wt.DWORD)]


class BI(ctypes.Structure):
    _fields_ = [("bmiHeader", BIH), ("bmiColors", wt.DWORD * 3)]


def find_app(title="NanoExplorer"):
    return user32.FindWindowW(None, title)


def find_list(app):
    """返回第一个 SysListView32 句柄（文件列表）。"""
    found = []

    @ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
    def cb(h, l):
        b = ctypes.create_unicode_buffer(64)
        user32.GetClassNameW(h, b, 64)
        if b.value == "SysListView32":
            found.append(h)
        return True

    user32.EnumChildWindows(app, cb, 0)
    return found[0] if found else 0


def minimize_others(keep):
    """最小化其它带标题的普通窗口，避免截到遮挡物。返回被最小化的句柄。"""
    hidden = []

    @ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
    def cb(h, l):
        if h == keep or not user32.IsWindowVisible(h):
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
    if user32.IsIconic(app):
        user32.ShowWindow(app, SW_RESTORE)
    user32.SetWindowPos(app, HWND_TOPMOST, 0, 0, 0, 0,
                        SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW)
    user32.SetForegroundWindow(app)
    time.sleep(0.5)


def restore(hidden):
    for h in hidden:
        user32.ShowWindow(h, SW_RESTORE)


def window_rect(app):
    r = RECT()
    user32.GetWindowRect(app, ctypes.byref(r))
    return r


def grab(app, x=0, y=0, w=None, h=None):
    """抓窗口（或窗口内一块区域）的像素，返回 BGR ndarray。"""
    r = window_rect(app)
    if w is None:
        w = r.right - r.left
    if h is None:
        h = r.bottom - r.top

    hdc = user32.GetDC(0)
    mem = gdi32.CreateCompatibleDC(hdc)
    bmp = gdi32.CreateCompatibleBitmap(hdc, w, h)
    gdi32.SelectObject(mem, bmp)
    gdi32.BitBlt(mem, 0, 0, w, h, hdc, r.left + x, r.top + y, SRCCOPY | CAPTUREBLT)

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

    import numpy as np
    return np.frombuffer(buf.raw, dtype=np.uint8).reshape((h, w, 4))[:, :, :3]


def segments(arr, y, min_len=12):
    """横线颜色分段，用来判断某块像素是谁画的。"""
    row = arr[y]
    out = []
    start, prev = 0, tuple(row[0])
    for x in range(1, row.shape[0]):
        cur = tuple(row[x])
        if cur != prev:
            if x - start >= min_len:
                out.append((start, x - 1, "#%02X%02X%02X" % (prev[2], prev[1], prev[0])))
            start, prev = x, cur
    out.append((start, row.shape[0] - 1, "#%02X%02X%02X" % (prev[2], prev[1], prev[0])))
    return [s for s in out if s[1] - s[0] >= min_len]
