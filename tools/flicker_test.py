"""接管瞬间有没有闪一下系统资源管理器：连续采样应用区域，统计"发白帧"。

用法: python tools/flicker_test.py   （应用会自动重启，采样 3 秒，期间触发 Win+E 与压缩包打开）
"""
import os
import subprocess
import time
import ctypes

import numpy as np

import wincap

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
EXE = os.environ.get("NANO_TEST_EXE",
                     os.path.join(ROOT, "src", "NanoExplorer", "bin", "Release", "net48", "NanoExplorer.exe"))
TEMP_DIR = os.path.join(os.environ["TEMP"], "nanotake2")
NZ = os.path.join(TEMP_DIR, "demo.nz")


def sample(app, seconds, trigger_at, trigger):
    frames = []
    start = time.time()
    fired = False

    while time.time() - start < seconds:
        if not fired and time.time() - start >= trigger_at:
            trigger()
            fired = True

        arr = wincap.grab(app, 0, 60, 240, 60)
        if arr.size:
            frames.append(float(arr.mean()))
        time.sleep(0.012)

    return frames


def main():
    import winreg
    import shutil

    if not os.path.exists(NZ):
        shutil.copyfile(os.path.join(TEMP_DIR, "demo.zip"), NZ)
    key = winreg.CreateKey(winreg.HKEY_CURRENT_USER, r"Software\Classes\.nz")
    winreg.SetValueEx(key, "", 0, winreg.REG_SZ, "CompressedFolder")
    key.Close()

    subprocess.run(["taskkill", "/IM", "NanoExplorer.exe", "/F"],
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    time.sleep(1.2)
    subprocess.Popen([EXE])
    time.sleep(7.0)

    app = wincap.find_app()
    wincap.foreground(app)
    time.sleep(1.0)

    try:
        frames = sample(app, 3.5, 0.6, lambda: subprocess.Popen(["explorer.exe"]))
        print("Win+E  帧数=%d 最大亮度=%.1f 发白帧=%d" % (
            len(frames), max(frames), sum(1 for v in frames if v > 150)))

        time.sleep(2.0)
        frames = sample(app, 4.0, 0.6, lambda: os.startfile(NZ))
        print("压缩包 帧数=%d 最大亮度=%.1f 发白帧=%d" % (
            len(frames), max(frames), sum(1 for v in frames if v > 150)))
    finally:
        try:
            winreg.DeleteKey(winreg.HKEY_CURRENT_USER, r"Software\Classes\.nz")
        except FileNotFoundError:
            pass
        if os.path.exists(NZ):
            os.remove(NZ)


main()
