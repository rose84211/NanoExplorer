"""明暗两套主题各跑一遍：截图 + 扫描列底色，检查名称列与其它列是否同色。

用法: python tools/check_colors.py [viewMode]
"""
import json
import os
import subprocess
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import cv2
import wincap

HERE = os.path.dirname(os.path.abspath(__file__))
EXE = os.path.abspath(os.path.join(HERE, "..", "src", "NanoExplorer", "bin", "Release", "net48", "NanoExplorer.exe"))
OUT = os.path.join(HERE, "..", "shot")
CFG = os.path.join(os.environ["APPDATA"], "NanoExplorer", "settings.json")


def set_theme(theme, view_mode):
    with open(CFG, encoding="utf-8") as f:
        data = json.load(f)
    data["theme"] = theme
    data["viewMode"] = view_mode
    data["lastPath"] = "C:\\Windows\\System32"
    data["windowMaximized"] = False
    with open(CFG, "w", encoding="utf-8") as f:
        json.dump(data, f, ensure_ascii=False)


def run(theme, view_mode):
    set_theme(theme, view_mode)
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

        arr = wincap.grab(app)
        path = os.path.join(OUT, "tmp-color-%s.png" % theme.lower())
        cv2.imwrite(path, arr)

        print("== %s ==" % theme)
        for y in (300, 660, 700):
            print("  y=%d" % y, wincap.segments(arr, y))
        print("  ->", path)
    finally:
        proc.kill()
        wincap.restore(hidden)


def main():
    view_mode = sys.argv[1] if len(sys.argv) > 1 else "details"
    for theme in ("Light", "Dark"):
        run(theme, view_mode)


main()
