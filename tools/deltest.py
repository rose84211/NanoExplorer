"""测 Del / Shift+Del 删除文件或目录：在临时目录里备好目标，真实点击选中后按键，看是否被删掉。

用法:
    python tools/deltest.py                 # Del 删文件
    python tools/deltest.py shift           # Shift+Del 删文件（会有系统确认框，脚本自动回车）
    python tools/deltest.py plain dir       # Del 删目录
"""
import ctypes
import ctypes.wintypes as wt
import json
import os
import shutil
import subprocess
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import wincap

user32 = wincap.user32

HERE = os.path.dirname(os.path.abspath(__file__))
EXE = os.path.abspath(os.path.join(HERE, "..", "src", "NanoExplorer", "bin", "Release", "net48", "NanoExplorer.exe"))
CFG = os.path.join(os.environ["APPDATA"], "NanoExplorer", "settings.json")
TARGET = os.path.join(os.environ["TEMP"], "nanodel-test")

VK_DELETE = 0x2E
VK_SHIFT = 0x10
VK_RETURN = 0x0D
KEYEVENTF_KEYUP = 0x0002

MOUSEEVENTF_LEFTDOWN = 0x0002
MOUSEEVENTF_LEFTUP = 0x0004


class GUITHREADINFO(ctypes.Structure):
    _fields_ = [("cbSize", wt.DWORD), ("flags", wt.DWORD), ("hwndActive", wt.HWND),
                ("hwndFocus", wt.HWND), ("hwndCapture", wt.HWND), ("hwndMenuOwner", wt.HWND),
                ("hwndMoveSize", wt.HWND), ("hwndCaret", wt.HWND), ("rcCaret", wt.RECT)]


def prepare(kind):
    if os.path.isdir(TARGET):
        shutil.rmtree(TARGET, ignore_errors=True)
    os.makedirs(TARGET)

    if kind == "dir":
        # 目录排在前面，第一行就是它
        victim = os.path.join(TARGET, "aaa-victim-dir")
        os.makedirs(victim)
        with open(os.path.join(victim, "inner.txt"), "w", encoding="utf-8") as f:
            f.write("inner\n")
        for i in (1, 2):
            with open(os.path.join(TARGET, "keep-%d.txt" % i), "w", encoding="utf-8") as f:
                f.write("keep\n")
        return victim

    victim = os.path.join(TARGET, "aaa-victim.txt")
    with open(victim, "w", encoding="utf-8") as f:
        f.write("victim\n")
    for i in (1, 2):
        with open(os.path.join(TARGET, "keep-%d.txt" % i), "w", encoding="utf-8") as f:
            f.write("keep\n")
    return victim


def focus_hwnd():
    info = GUITHREADINFO()
    info.cbSize = ctypes.sizeof(info)
    tid = user32.GetWindowThreadProcessId(wincap.find_app(), None)
    if not user32.GetGUIThreadInfo(tid, ctypes.byref(info)):
        return 0
    return info.hwndFocus or 0


def main():
    shift = "shift" in sys.argv[1:]
    kind = "dir" if "dir" in sys.argv[1:] else "file"

    victim = prepare(kind)

    with open(CFG, encoding="utf-8") as f:
        data = json.load(f)
    data["lastPath"] = TARGET
    data["viewMode"] = "details"
    data["windowMaximized"] = False
    with open(CFG, "w", encoding="utf-8") as f:
        json.dump(data, f, ensure_ascii=False)

    subprocess.run(["taskkill", "/IM", "NanoExplorer.exe", "/F"],
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    time.sleep(1.2)
    proc = subprocess.Popen([EXE])
    hidden = []
    try:
        time.sleep(8.0)
        app = wincap.find_app()
        hidden = wincap.minimize_others(app)
        wincap.foreground(app)
        time.sleep(1.0)

        lv = wincap.find_list(app)
        r = wincap.RECT()
        user32.GetWindowRect(lv, ctypes.byref(r))
        x, y = r.left + 260, r.top + 27 + 18

        user32.SetCursorPos(x, y)
        user32.mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, 0)
        user32.mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, 0)
        time.sleep(0.8)
        before = len(os.listdir(TARGET))
        print("focus:", hex(focus_hwnd()), " items before:", before)

        if shift:
            user32.keybd_event(VK_SHIFT, 0, 0, 0)
        user32.keybd_event(VK_DELETE, 0, 0, 0)
        time.sleep(0.06)
        user32.keybd_event(VK_DELETE, 0, KEYEVENTF_KEYUP, 0)
        if shift:
            user32.keybd_event(VK_SHIFT, 0, KEYEVENTF_KEYUP, 0)
        print("sent %sDelete on %s" % ("Shift+" if shift else "", kind))

        time.sleep(1.5)
        if shift:
            # 系统会弹"确定要永久删除吗"，回车确认
            user32.keybd_event(VK_RETURN, 0, 0, 0)
            user32.keybd_event(VK_RETURN, 0, KEYEVENTF_KEYUP, 0)
            time.sleep(1.5)

        exists = os.path.exists(victim)
        left = sorted(os.listdir(TARGET))
        print("victim exists:", exists, " remaining:", left)
        print("RESULT:", "PASS 已删除" if not exists else "FAIL 目标还在")
    finally:
        proc.kill()
        wincap.restore(hidden)


main()
