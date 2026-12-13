"""0.9.4 接管回归：Win+E（此电脑）、/select 选中文件、只开目录、左键打开压缩包。

每个场景单独取日志、检查是否有残留的系统资源管理器窗口，并截图留证。
"""
import ctypes
import ctypes.wintypes as wt
import os
import shutil
import subprocess
import time
import winreg

import cv2

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
EXE = os.environ.get("NANO_TEST_EXE",
                     os.path.join(ROOT, "src", "NanoExplorer", "bin", "Release", "net48", "NanoExplorer.exe"))
LOG = os.path.join(os.environ["APPDATA"], "NanoExplorer", "app.log")
SHOT = os.path.join(ROOT, "shot")
TEMP_DIR = os.path.join(os.environ["TEMP"], "nanotake2")

user32 = ctypes.windll.user32
EnumProc = ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)


def cabinets():
    found = []

    def cb(hwnd, _):
        cls = ctypes.create_unicode_buffer(64)
        user32.GetClassNameW(hwnd, cls, 64)
        if cls.value in ("CabinetWClass", "ExploreWClass"):
            n = user32.GetWindowTextLengthW(hwnd)
            title = ctypes.create_unicode_buffer(n + 1)
            user32.GetWindowTextW(hwnd, title, n + 1)
            r = wt.RECT()
            user32.GetWindowRect(hwnd, ctypes.byref(r))
            found.append({"title": title.value, "visible": bool(user32.IsWindowVisible(hwnd)),
                          "pos": (r.left, r.top)})
        return True

    user32.EnumWindows(EnumProc(cb), 0)
    return found


def close_cabinets():
    for _ in range(3):
        for item in cabinets():
            pass
        def cb(hwnd, _):
            cls = ctypes.create_unicode_buffer(64)
            user32.GetClassNameW(hwnd, cls, 64)
            if cls.value in ("CabinetWClass", "ExploreWClass"):
                user32.PostMessageW(hwnd, 0x0010, 0, 0)
            return True
        user32.EnumWindows(EnumProc(cb), 0)
        time.sleep(1.0)


def log_since(offset):
    with open(LOG, "rb") as f:
        f.seek(offset)
        return f.read().decode("utf-8", "replace")


def shot(name):
    import wincap
    hwnd = user32.FindWindowW(None, "NanoExplorer")
    if not hwnd:
        print("  截图失败：找不到应用窗口")
        return
    user32.SetWindowPos(hwnd, -1, 10, 6, 0, 0, 0x0001 | 0x0040)
    user32.SetForegroundWindow(hwnd)
    time.sleep(1.0)
    arr = wincap.grab(hwnd)
    if arr.size:
        cv2.imwrite(os.path.join(SHOT, name), cv2.cvtColor(arr, cv2.COLOR_RGB2BGR))
        print("  截图:", name)


def scenario(name, action, wait=6.0, shot_name=None):
    offset = os.path.getsize(LOG)
    action()
    time.sleep(wait)
    lines = [ln for ln in log_since(offset).splitlines() if "接管" in ln or "发现资源管理器窗口" in ln]
    left = cabinets()
    print("\n=== " + name + " ===")
    for ln in lines:
        print("  " + ln)
    print("  残留资源管理器窗口:", left if left else "无")
    if shot_name:
        shot(shot_name)
    return left


def main():
    os.makedirs(TEMP_DIR, exist_ok=True)
    target_dir = os.path.join(TEMP_DIR, "folder")
    os.makedirs(target_dir, exist_ok=True)
    for name in ("alpha.txt", "beta.txt"):
        with open(os.path.join(target_dir, name), "w") as h:
            h.write("x")

    zip_src = os.path.join(TEMP_DIR, "demo.zip")
    nz_file = os.path.join(TEMP_DIR, "demo.nz")
    subprocess.run(["powershell", "-NoProfile", "-Command",
                    "Compress-Archive -Path '%s\\*' -DestinationPath '%s' -Force" % (target_dir, zip_src)],
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    shutil.copyfile(zip_src, nz_file)

    key = winreg.CreateKey(winreg.HKEY_CURRENT_USER, r"Software\Classes\.nz")
    winreg.SetValueEx(key, "", 0, winreg.REG_SZ, "CompressedFolder")
    key.Close()

    subprocess.run(["taskkill", "/IM", "NanoExplorer.exe", "/F"],
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    close_cabinets()

    env = dict(os.environ)
    env["NANOEXPLORER_DIAG"] = "1"
    proc = subprocess.Popen([EXE], env=env)
    time.sleep(7.0)
    print("app hwnd:", user32.FindWindowW(None, "NanoExplorer"))

    try:
        scenario("1 Win+E / 此电脑", lambda: subprocess.Popen(["explorer.exe"]), 6.0, "v094-thispc.png")

        scenario("2 /select 选中文件",
                 lambda: subprocess.Popen('explorer.exe /select,"%s"' % os.path.join(target_dir, "beta.txt")),
                 6.0, "v094-select.png")

        scenario("3 只开目录", lambda: subprocess.Popen('explorer.exe "%s"' % target_dir),
                 6.0, None)

        scenario("4 左键打开压缩包", lambda: os.startfile(nz_file), 7.0, "v094-zip.png")
    finally:
        try:
            winreg.DeleteKey(winreg.HKEY_CURRENT_USER, r"Software\Classes\.nz")
        except FileNotFoundError:
            pass
        if os.path.exists(nz_file):
            os.remove(nz_file)
        print("\n清理临时关联完成；进程存活:", proc.poll() is None)


main()
