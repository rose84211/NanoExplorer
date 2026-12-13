"""验证 0.9.5：关窗后进程留在托盘，Win+E 仍然被接管并把窗口唤出来。

步骤：启动 -> 发 WM_CLOSE（模拟点 X）-> 确认进程还在、窗口已隐藏
      -> 真实按 Win+E -> 确认被接管、主窗口重新出现。
"""
import ctypes
import ctypes.wintypes as wt
import os
import subprocess
import sys
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.environ.get("NANO_TEST_EXE", os.path.join(ROOT, "dist", "NanoExplorer.exe"))
LOG = os.path.join(os.environ["APPDATA"], "NanoExplorer", "app.log")

user32 = ctypes.windll.user32
CB = ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)


def top_windows(pid=None):
    out = []

    def cb(h, l):
        p = wt.DWORD()
        user32.GetWindowThreadProcessId(h, ctypes.byref(p))
        if pid is not None and p.value != pid:
            return True
        c = ctypes.create_unicode_buffer(128)
        user32.GetClassNameW(h, c, 128)
        n = user32.GetWindowTextLengthW(h)
        b = ctypes.create_unicode_buffer(n + 1)
        user32.GetWindowTextW(h, b, n + 1)
        r = wt.RECT()
        user32.GetWindowRect(h, ctypes.byref(r))
        out.append((int(h), c.value, b.value, bool(user32.IsWindowVisible(h)),
                    (r.left, r.top)))
        return True

    user32.EnumWindows(CB(cb), 0)
    return out


def main_window(pid):
    for h, c, t, vis, pos in top_windows(pid):
        if c in ("HwndWrapper", "Window") or "NanoExplorer" in t:
            if vis or True:
                return h, t, vis, pos
    return None, None, None, None


def main():
    subprocess.run(["taskkill", "/IM", "NanoExplorer.exe", "/F"], capture_output=True)
    time.sleep(1.0)
    for h, c, t, vis, pos in top_windows():
        if c in ("CabinetWClass", "ExploreWClass"):
            user32.PostMessageW(h, 0x0010, 0, 0)
    time.sleep(1.5)

    env = dict(os.environ)
    env["NANOEXPLORER_DIAG"] = "1"
    proc = subprocess.Popen([EXE], env=env)
    time.sleep(8.0)
    print("启动后进程存活 =", proc.poll() is None)

    wins = top_windows(proc.pid)
    print("应用窗口 =", [w for w in wins if w[2] or w[3]])
    hwnd = None
    for h, c, t, vis, pos in wins:
        if vis and c.startswith("HwndWrapper"):
            hwnd = h
            break
    print("主窗口句柄 =", hex(hwnd) if hwnd else None)

    offset = os.path.getsize(LOG) if os.path.exists(LOG) else 0

    print("-> 发送 WM_CLOSE（模拟点关闭按钮）")
    user32.PostMessageW(hwnd, 0x0010, 0, 0)
    time.sleep(2.5)
    print("关窗后进程存活 =", proc.poll() is None)
    print("关窗后窗口可见 =", user32.IsWindowVisible(hwnd))

    VK_LWIN, VK_E, KEYUP = 0x5B, 0x45, 0x0002
    print("-> 真实按 Win+E")
    user32.keybd_event(VK_LWIN, 0, 0, 0)
    time.sleep(0.05)
    user32.keybd_event(VK_E, 0, 0, 0)
    time.sleep(0.08)
    user32.keybd_event(VK_E, 0, KEYUP, 0)
    time.sleep(0.05)
    user32.keybd_event(VK_LWIN, 0, KEYUP, 0)

    for i in range(5):
        time.sleep(1.0)
        cab = [w for w in top_windows() if w[1] in ("CabinetWClass", "ExploreWClass")]
        print("t+%ds 主窗口可见=%s 资源管理器窗口=%s"
              % (i + 1, user32.IsWindowVisible(hwnd), cab))

    print("--- new log ---")
    with open(LOG, "rb") as f:
        f.seek(offset)
        print(f.read().decode("utf-8", "replace"))

    # 收进托盘后再启动一次：应当只是把窗口唤出来，不多开进程
    print("-> 再次收进托盘 + 二次启动")
    user32.PostMessageW(hwnd, 0x0010, 0, 0)
    time.sleep(2.0)
    print("  收进托盘后可见 =", user32.IsWindowVisible(hwnd))
    subprocess.Popen([EXE])
    time.sleep(4.0)
    print("  二次启动后窗口可见 =", user32.IsWindowVisible(hwnd))
    out = subprocess.run(["tasklist", "/FI", "IMAGENAME eq NanoExplorer.exe"],
                         capture_output=True)
    print("  进程数 =", out.stdout.decode("gbk", "replace").count("NanoExplorer.exe"))

    print("进程存活 =", proc.poll() is None)


main()
