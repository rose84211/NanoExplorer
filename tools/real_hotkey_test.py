"""真实按键复现 Win+E / 打开压缩包，并抓接管日志。

用法：
    python real_hotkey_test.py wine
    python real_hotkey_test.py zip <文件路径>
一次性完成启动应用 -> 触发 -> 观察日志 -> 枚举窗口。
"""
import ctypes
import ctypes.wintypes as wt
import json
import os
import subprocess
import sys
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.environ.get("NANO_TEST_EXE", os.path.join(ROOT, "dist", "NanoExplorer.exe"))
LOG = os.path.join(os.environ["APPDATA"], "NanoExplorer", "app.log")

user32 = ctypes.windll.user32
CB = ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)


def cabinets():
    out = []

    def cb(h, l):
        c = ctypes.create_unicode_buffer(64)
        user32.GetClassNameW(h, c, 64)
        if c.value in ("CabinetWClass", "ExploreWClass"):
            n = user32.GetWindowTextLengthW(h)
            b = ctypes.create_unicode_buffer(n + 1)
            user32.GetWindowTextW(h, b, n + 1)
            r = wt.RECT()
            user32.GetWindowRect(h, ctypes.byref(r))
            out.append((hex(h), b.value, bool(user32.IsWindowVisible(h)),
                        (r.left, r.top, r.right, r.bottom)))
        return True

    user32.EnumWindows(CB(cb), 0)
    return out


def close_cabinets():
    for h, *_ in cabinets():
        user32.PostMessageW(int(h, 16), 0x0010, 0, 0)


def log_tail(offset):
    if not os.path.exists(LOG):
        return ""
    with open(LOG, "rb") as f:
        f.seek(offset)
        return f.read().decode("utf-8", "replace")


def main():
    action = sys.argv[1] if len(sys.argv) > 1 else "wine"

    subprocess.run(["taskkill", "/IM", "NanoExplorer.exe", "/F"], capture_output=True)
    time.sleep(1.0)
    close_cabinets()
    time.sleep(1.5)

    env = dict(os.environ)
    env["NANOEXPLORER_DIAG"] = "1"
    proc = subprocess.Popen([EXE], env=env)
    time.sleep(7.0)
    print("app alive =", proc.poll() is None)
    print("cabinet before =", cabinets())

    offset = os.path.getsize(LOG) if os.path.exists(LOG) else 0

    if action == "wine":
        # 真实按下 Win+E
        VK_LWIN, VK_E = 0x5B, 0x45
        KEYUP = 0x0002
        user32.keybd_event(VK_LWIN, 0, 0, 0)
        time.sleep(0.05)
        user32.keybd_event(VK_E, 0, 0, 0)
        time.sleep(0.08)
        user32.keybd_event(VK_E, 0, KEYUP, 0)
        time.sleep(0.05)
        user32.keybd_event(VK_LWIN, 0, KEYUP, 0)
    else:
        path = sys.argv[2]
        shell32 = ctypes.windll.shell32
        shell32.ShellExecuteW(None, "open", path, None, None, 1)

    for i in range(8):
        time.sleep(1.0)
        print("t+%ds cabinet = %s" % (i + 1, cabinets()))

    print("--- new log ---")
    print(log_tail(offset))
    print("app alive =", proc.poll() is None)


main()
