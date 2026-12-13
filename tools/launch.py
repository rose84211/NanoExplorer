"""启动 NanoExplorer（已有的先杀掉），等窗口出现后返回，不截图。
用法: python tools/launch.py [等待秒]
"""
import ctypes
import ctypes.wintypes as wt
import os
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
EXE = os.path.join(HERE, "..", "src", "NanoExplorer", "bin", "Release", "net48", "NanoExplorer.exe")

user32 = ctypes.windll.user32


def main():
    wait = float(sys.argv[1]) if len(sys.argv) > 1 else 7.0
    subprocess.run(["taskkill", "/IM", "NanoExplorer.exe", "/F"],
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    time.sleep(1.2)
    subprocess.Popen([os.path.abspath(EXE)])
    time.sleep(wait)
    hwnd = user32.FindWindowW(None, "NanoExplorer")
    if hwnd:
        user32.SetWindowPos(hwnd, -1, 100, 80, 0, 0, 0x0001 | 0x0040)
        user32.SetForegroundWindow(hwnd)
        time.sleep(0.8)
    print("app", hwnd)


main()
