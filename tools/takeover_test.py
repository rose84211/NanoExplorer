"""接管系统资源管理器窗口的端到端测试。

模拟微信/浏览器的动作：用 explorer.exe /select 开一个系统资源管理器窗口，
看 NanoExplorer 是否把它关掉、改在自己窗口里打开同一目录并选中同一个文件。
"""
import os
import sys
import time
import json
import ctypes
import ctypes.wintypes as wt
import subprocess

import cv2

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import wincap

user32 = wincap.user32
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "src", "NanoExplorer", "bin", "Release", "net48", "NanoExplorer.exe")
CFG = os.path.join(os.environ["APPDATA"], "NanoExplorer", "settings.json")
SHOT = os.path.join(ROOT, "shot")


def explorer_windows():
    """当前所有系统资源管理器窗口：{hwnd: 标题}。"""
    found = {}

    @ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
    def cb(h, l):
        buf = ctypes.create_unicode_buffer(128)
        user32.GetClassNameW(h, buf, 128)
        if buf.value in ("CabinetWClass", "ExploreWClass"):
            title = ctypes.create_unicode_buffer(512)
            user32.GetWindowTextW(h, title, 512)
            found[int(h)] = title.value
        return True

    user32.EnumWindows(cb, 0)
    return found


def set_cfg(**kw):
    data = json.load(open(CFG, encoding="utf-8"))
    data.update(kw)
    json.dump(data, open(CFG, "w", encoding="utf-8"), ensure_ascii=False)


def launch():
    subprocess.run(["taskkill", "/IM", "NanoExplorer.exe", "/F"],
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    time.sleep(1.2)
    proc = subprocess.Popen([EXE])
    time.sleep(8)
    app = wincap.find_app()
    hidden = wincap.minimize_others(app)
    wincap.foreground(app)
    time.sleep(1.5)
    return proc, app, hidden


def main():
    target_dir = os.path.join(os.environ["TEMP"], "nanotake-test")
    os.makedirs(target_dir, exist_ok=True)
    for name in ("alpha.txt", "beta.txt", "gamma.txt"):
        with open(os.path.join(target_dir, name), "w") as handle:
            handle.write("x")

    set_cfg(theme="Dark", viewMode="details", windowMaximized=False,
            lastPath="C:\\Windows\\System32", takeOverExplorerWindows=True)

    proc, app, hidden = launch()
    try:
        before = explorer_windows()
        print("启动后已存在的资源管理器窗口:", {hex(k): v for k, v in before.items()})

        # 1) 微信式：打开所在文件夹并选中文件
        target = os.path.join(target_dir, "beta.txt")
        subprocess.Popen('explorer.exe /select,"%s"' % target)
        time.sleep(1.0)
        mid = explorer_windows()
        print("1s 后新出现的窗口:", {hex(k): v for k, v in mid.items() if k not in before})
        time.sleep(2.5)
        after = explorer_windows()
        print("3.5s 后新出现的窗口:", {hex(k): v for k, v in after.items() if k not in before})
        cv2.imwrite(os.path.join(SHOT, "tmp-take-select.png"), wincap.grab(app))

        # 2) 只开目录（浏览器"在文件夹中显示"的另一种形态）
        subprocess.Popen('explorer.exe "%s"' % target_dir)
        time.sleep(3.5)
        after2 = explorer_windows()
        print("开目录后残留的新窗口:", {hex(k): v for k, v in after2.items() if k not in before})
        cv2.imwrite(os.path.join(SHOT, "tmp-take-folder.png"), wincap.grab(app))

        # 3) 关掉接管后应当还给系统
        set_cfg(takeOverExplorerWindows=False)
        subprocess.Popen(["taskkill", "/IM", "NanoExplorer.exe", "/F"],
                         stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        time.sleep(1.5)
        proc, app, hidden = launch()
        base = explorer_windows()
        subprocess.Popen('explorer.exe /select,"%s"' % target)
        time.sleep(3.0)
        left = {k: v for k, v in explorer_windows().items() if k not in base}
        print("关闭接管后新窗口（应保留系统资源管理器）:", {hex(k): v for k, v in left.items()})
        cv2.imwrite(os.path.join(SHOT, "tmp-take-off.png"), wincap.grab(app))
        for hwnd in left:
            user32.PostMessageW(hwnd, 0x0010, 0, 0)
    finally:
        set_cfg(takeOverExplorerWindows=True)
        proc.kill()
        time.sleep(0.5)
        wincap.restore(hidden)


if __name__ == "__main__":
    main()
