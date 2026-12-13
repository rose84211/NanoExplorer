"""验证：NanoExplorer 在后台（非焦点）时收到"打开文件夹"请求，能否自动抢到焦点。

流程：
  1) 启动 NanoExplorer（诊断模式），找到主窗口 hwnd；
  2) 用一个记事本窗口占据前台，确认 NanoExplorer 不是前台；
  3) 通过命名管道发送 "OPEN\\tC:\\Windows"（等价于双击文件夹的第二进程转发）；
  4) 轮询检查 GetForegroundWindow() 是否变成 NanoExplorer 主窗口；
  5) 打印 app.log 里新增的"窗口激活"诊断行。

用法: python tools/focus_test.py
"""
import ctypes
import ctypes.wintypes as wt
import os
import subprocess
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.environ.get("NANO_TEST_EXE", os.path.join(ROOT, "dist", "NanoExplorer.exe"))
LOG = os.path.join(os.environ["APPDATA"], "NanoExplorer", "app.log")
PIPE = r"\\.\pipe\NanoExplorer.Ipc.v1"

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
        out.append((int(h), c.value, b.value, bool(user32.IsWindowVisible(h))))
        return True

    user32.EnumWindows(CB(cb), 0)
    return out


def main_window(pid):
    for h, c, t, vis in top_windows(pid):
        if c.startswith("HwndWrapper") and vis:
            return h
    for h, c, t, vis in top_windows(pid):
        if "NanoExplorer" in t and vis:
            return h
    return None


def send_open(path):
    with open(PIPE, "w", encoding="utf-8") as f:
        f.write("OPEN\t" + path + "\n")
        f.flush()


def main():
    subprocess.run(["taskkill", "/IM", "NanoExplorer.exe", "/F"], capture_output=True)
    time.sleep(1.0)

    env = dict(os.environ)
    env["NANOEXPLORER_DIAG"] = "1"
    proc = subprocess.Popen([EXE], env=env)
    time.sleep(8.0)
    if proc.poll() is not None:
        print("!! 进程启动后已退出")
        return

    hwnd = main_window(proc.pid)
    print("NanoExplorer 主窗口 =", hex(hwnd) if hwnd else None)
    if not hwnd:
        print("!! 找不到主窗口")
        return

    offset = os.path.getsize(LOG) if os.path.exists(LOG) else 0

    # 让记事本占据前台，制造"NanoExplorer 处于非焦点状态"
    notepad = subprocess.Popen(["notepad.exe"])
    time.sleep(2.0)
    fg = user32.GetForegroundWindow()
    print("打开记事本后前台 =", hex(fg), " 是否 NanoExplorer =", fg == hwnd)
    notepad_hwnd = fg

    print("-> 通过命名管道发送 打开文件夹 请求: C:\\Windows")
    send_open(r"C:\Windows")

    gained = False
    for i in range(10):
        time.sleep(0.5)
        fg = user32.GetForegroundWindow()
        mark = "  <== 已抢到焦点" if fg == hwnd else ""
        print("  t+%.1fs 前台=%s%s" % ((i + 1) * 0.5, hex(fg), mark))
        if fg == hwnd:
            gained = True
            break

    print("\n结果:", "PASS 自动激活焦点成功" if gained else "FAIL 未拿到焦点")

    # 关掉记事本
    if notepad_hwnd and notepad_hwnd != hwnd:
        user32.PostMessageW(notepad_hwnd, 0x0010, 0, 0)
    try:
        notepad.terminate()
    except Exception:
        pass

    print("\n--- 新增日志 ---")
    with open(LOG, "rb") as f:
        f.seek(offset)
        data = f.read().decode("utf-8", "replace")
    for line in data.splitlines():
        if "激活" in line or "外部请求" in line or "窗口激活" in line:
            print(line)


main()
