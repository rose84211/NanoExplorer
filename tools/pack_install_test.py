"""回归：把打包好的 安装.cmd / 卸载.cmd 真跑一遍。

用中继 .bat 包装：cmd 的引号规则下直接拼 "路径" > "日志" 会被解析错，
所以在 ASCII 路径放一个包装脚本，由它 call 中文名脚本并重定向输出。
"""
import os
import subprocess
import sys

STAGE = os.path.join(os.environ["TEMP"], "ne-pack2", "NanoExplorer-0.9.6")
WORK = os.path.join(os.environ["TEMP"], "ne-pack2")
DEST = os.path.join(os.environ["LOCALAPPDATA"], "Programs", "NanoExplorer")
VERB = "NanoExplorerOpen"


def run(script, answers="", timeout=120):
    log = os.path.join(WORK, "run.log")
    wrapper = os.path.join(WORK, "call.bat")
    answer_file = os.path.join(WORK, "answers.txt")

    with open(wrapper, "w", encoding="gbk", newline="\r\n") as f:
        f.write("@echo off\r\n")
        f.write('call "%s" > "%s" 2>&1\r\n' % (os.path.join(STAGE, script), log))

    with open(answer_file, "w", encoding="gbk", newline="\r\n") as f:
        f.write(answers)

    if os.path.exists(log):
        os.remove(log)

    with open(answer_file, "r", encoding="gbk") as stdin:
        p = subprocess.Popen(["cmd", "/c", wrapper], stdin=stdin)
        try:
            p.wait(timeout=timeout)
            stuck = False
        except subprocess.TimeoutExpired:
            p.kill()
            stuck = True

    text = open(log, "rb").read().decode("gbk", "replace") if os.path.exists(log) else ""
    return text + ("\n[!] 脚本 %.0fs 未退出\n" % timeout if stuck else "")


def registry():
    import winreg

    out = {}
    for name, sub in (
        ("Directory", r"Software\Classes\Directory\shell"),
        ("Drive", r"Software\Classes\Drive\shell"),
        ("CLSID", r"Software\Classes\CLSID\{20D04FE0-3AEA-1069-A2D8-08002B30309D}\shell"),
    ):
        try:
            k = winreg.OpenKey(winreg.HKEY_CURRENT_USER, sub)
            try:
                default = winreg.QueryValueEx(k, "")[0]
            except FileNotFoundError:
                default = ""
            k.Close()
        except FileNotFoundError:
            default = "(键不存在)"
        out[name] = default

    try:
        k = winreg.OpenKey(winreg.HKEY_CURRENT_USER,
                           r"Software\Microsoft\Windows\CurrentVersion\Run")
        try:
            out["Run"] = winreg.QueryValueEx(k, "NanoExplorer")[0]
        except FileNotFoundError:
            out["Run"] = "(无)"
        k.Close()
    except FileNotFoundError:
        out["Run"] = "(无 Run 键)"

    return out


def report():
    print("程序目录 =", DEST, "存在 =", os.path.isdir(DEST))
    if os.path.isdir(DEST):
        print("  内容 =", sorted(os.listdir(DEST)))
    print("shell 键默认值 =", registry())
    links = []
    for base in (os.path.join(os.environ["USERPROFILE"], "Desktop"),
                 os.path.join(os.environ["APPDATA"], "Microsoft", "Windows",
                              "Start Menu", "Programs")):
        f = os.path.join(base, "NanoExplorer.lnk")
        if os.path.exists(f):
            links.append(os.path.basename(base))
    print("快捷方式 =", links or "无")


def main():
    which = sys.argv[1] if len(sys.argv) > 1 else "install"
    print(run("install.cmd", "N\n\n\n\n\n") if which == "install" else run("uninstall.cmd", "Y\n\n\n\n"))
    print("=== 核对 ===")
    report()


main()
