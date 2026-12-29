"""生成可分发的发布包：dist/NanoExplorer-<ver>[-win64.zip] / .7z

包内容：
    NanoExplorer-<ver>/
        NanoExplorer.exe
        NanoExplorer.exe.config
        install.cmd
        uninstall.cmd
        README.txt

打完包默认还会做"上传"：commit → 打 v<ver> 标签 → push 到 GitHub
（rose84211/NanoExplorer）。加 --no-push 可在本地只出包不联网。

脚本用 GBK 写盘 + CRLF：cmd 在中文 Windows 上默认按 OEM 代码页读脚本，
UTF-8 的中文会被打成乱码。
"""
import os
import shutil
import subprocess
import sys
import zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BIN = os.path.join(ROOT, "src", "NanoExplorer", "bin", "Release", "net48")
DIST = os.path.join(ROOT, "dist")
VERSION = "0.9.43"

# 上传目标（GitHub）。凭据不入库：见 gh_token()。
OWNER = "rose84211"
REPO = "NanoExplorer"
VERSION_ARCHIVE = "NanoExplorer-%s.7z" % VERSION
VERSION_ARCHIVE_ZIP = "NanoExplorer-%s-win64.zip" % VERSION
VERSION_SETUP = "NanoExplorer-%s-Setup.exe" % VERSION

# 可选代码签名：给主程序和安装器做 Authenticode 签名（减少 SmartScreen / 360 拦截的根本办法）。
# 设置环境变量后打包时自动签：先签主程序，再把它嵌进安装器，最后签安装器本身；未设置则跳过。
#   NANOEXPLORER_SIGN_PFX      .pfx 证书路径
#   NANOEXPLORER_SIGN_PASSWORD 证书密码（无密码可不设）
#   NANOEXPLORER_SIGNTOOL      可选：指定 signtool.exe 路径
SIGN_PFX = os.environ.get("NANOEXPLORER_SIGN_PFX", "")
SIGN_PASSWORD = os.environ.get("NANOEXPLORER_SIGN_PASSWORD", "")
SIGN_TIMESTAMP_URL = "http://timestamp.digicert.com"


def find_signtool():
    cand = os.environ.get("NANOEXPLORER_SIGNTOOL", "")
    if cand and os.path.exists(cand):
        return cand
    kits = r"C:\Program Files (x86)\Windows Kits\10\bin"
    if os.path.isdir(kits):
        found = []
        for ver in os.listdir(kits):
            p = os.path.join(kits, ver, "x64", "signtool.exe")
            if os.path.exists(p):
                found.append(p)
        if found:
            return sorted(found)[-1]
    return None


def sign_file(path):
    """给单个 exe 签名。没配证书直接跳过；配了证书却签失败就终止出包，不能悄悄发未签名的包。"""
    if not SIGN_PFX:
        return False
    tool = find_signtool()
    if not tool:
        print("签名：找不到 signtool.exe（安装 Windows SDK 或设 NANOEXPLORER_SIGNTOOL）")
        sys.exit(1)
    cmd = [tool, "sign", "/fd", "sha256", "/f", SIGN_PFX,
           "/tr", SIGN_TIMESTAMP_URL, "/td", "sha256"]
    if SIGN_PASSWORD:
        cmd += ["/p", SIGN_PASSWORD]
    cmd.append(path)
    r = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if r.returncode != 0:
        print("签名失败: %s" % os.path.basename(path))
        print((r.stdout or "") + (r.stderr or ""))
        sys.exit(1)
    print("已签名: %s" % os.path.basename(path))
    return True

# 安装/卸载只在"从旧版本升级"时需要用管理员权限：旧版（≤0.9.17）以管理员运行，
# 普通权限既杀不掉那个进程，也删不掉它注册的两个计划任务。程序本身不再需要提权。
ELEVATE_HEAD = r"""@echo off
setlocal
title NanoExplorer %VER% %TITLE%

rem 程序本身以普通用户运行、启动不弹 UAC。这里提权只为两件事：
rem 1) 从 0.9.17 及更早版本升级时，结束那个以管理员运行的旧进程；
rem 2) 删掉旧版本注册的计划任务（NanoExplorer / NanoExplorer.Run）。
net session >nul 2>&1
if errorlevel 1 (
    echo 正在请求管理员权限（仅用于清理旧版本，程序本身不需要）...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b 0
)
"""

INSTALL = (ELEVATE_HEAD.replace("%TITLE%", "安装") + r"""
set "SRC=%~dp0"
set "DEST=%LOCALAPPDATA%\Programs\NanoExplorer"

echo ==================================================
echo    NanoExplorer %VER%  安装程序
echo ==================================================
echo.

echo [1/5] 检查 .NET Framework 4.8
set "REL="
for /f "usebackq delims=" %%v in (`powershell -NoProfile -Command "(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full' -Name Release -ErrorAction SilentlyContinue).Release"`) do set "REL=%%v"
if not defined REL goto nodotnet
if %REL% LSS 528040 goto nodotnet
echo        已安装（Release=%REL%）
echo.

echo [2/5] 结束正在运行的 NanoExplorer
taskkill /IM NanoExplorer.exe /F >nul 2>&1
ping -n 2 127.0.0.1 >nul
echo        完成
echo.

echo [3/5] 复制文件到 %DEST%（配置与日志也保存在这里）
if not exist "%DEST%" mkdir "%DEST%"
copy /y "%SRC%NanoExplorer.exe" "%DEST%\" >nul
if errorlevel 1 goto copyfail
copy /y "%SRC%NanoExplorer.exe.config" "%DEST%\" >nul
echo        完成
echo.

echo [4/5] 清理旧版注册表残留并写入卸载登记
start "" /wait "%DEST%\NanoExplorer.exe" /unregister
start "" /wait "%DEST%\NanoExplorer.exe" /register
echo        完成
echo.

echo [5/5] 创建桌面与开始菜单快捷方式
powershell -NoProfile -ExecutionPolicy Bypass -Command "$exe=Join-Path $env:LOCALAPPDATA 'Programs\NanoExplorer\NanoExplorer.exe'; $ws=New-Object -ComObject WScript.Shell; foreach($p in @([Environment]::GetFolderPath('Desktop'),[Environment]::GetFolderPath('Programs'))){ $l=$ws.CreateShortcut((Join-Path $p 'NanoExplorer.lnk')); $l.TargetPath=$exe; $l.WorkingDirectory=(Split-Path $exe); $l.IconLocation=$exe; $l.Save() }"
echo        完成
echo.

set "AUTO="
set /p "AUTO=要随 Windows 开机启动吗？输入 Y 开启，直接回车跳过："
if /i "%AUTO%"=="Y" (
    start "" /wait "%DEST%\NanoExplorer.exe" /autostart
    echo        已设置开机启动
)

echo.
echo 安装完成，正在启动 NanoExplorer ...
rem 本脚本是提权的，直接 start 会让程序也带上管理员令牌。
rem 经 explorer.exe 转一手，程序就以普通用户身份启动（0.9.18 起本来就该这样）。
explorer.exe "%DEST%\NanoExplorer.exe"
ping -n 4 127.0.0.1 >nul
tasklist /fi "IMAGENAME eq NanoExplorer.exe" 2>nul | find /i "NanoExplorer.exe" >nul || start "" "%DEST%\NanoExplorer.exe"
echo.
echo 配置 settings.json 与日志已保存在安装目录：%DEST%
echo.
echo 提示：关闭窗口不会退出程序，它会留在托盘里继续接管 Win+E 等请求；
echo       要真正退出请用托盘右键菜单「退出 NanoExplorer」。
echo.
pause
exit /b 0

:nodotnet
echo.
echo [错误] 没有检测到 .NET Framework 4.8。
echo        Windows 10 1903 及以上、Windows 11 自带；Windows 7/8.1 需要先安装：
echo        https://dotnet.microsoft.com/download/dotnet-framework/net48
echo.
pause
exit /b 1

:copyfail
echo.
echo [错误] 复制文件失败：目标可能被占用，或被安全软件拦截。
echo        目标目录：%DEST%
echo.
pause
exit /b 1
""").replace("%VER%", VERSION)

UNINSTALL = (ELEVATE_HEAD.replace("%TITLE%", "卸载") + r"""
set "DEST=%LOCALAPPDATA%\Programs\NanoExplorer"

echo ==================================================
echo    NanoExplorer 卸载程序
echo ==================================================
echo.
echo 将移除：开机启动快捷方式、桌面/开始菜单快捷方式、程序文件，
echo 以及安装目录里的配置与日志（%DEST%）；同时清理旧版写过的注册表残留。
echo 要保留配置请先备份 settings.json。
echo.
set "OK="
set /p "OK=确认卸载？输入 Y 继续："
if /i not "%OK%"=="Y" exit /b 0
echo.

echo 结束正在运行的 NanoExplorer ...
taskkill /IM NanoExplorer.exe /F >nul 2>&1
ping -n 2 127.0.0.1 >nul

if exist "%DEST%\NanoExplorer.exe" (
    echo 清理旧版注册表残留与开机启动 ...
    start "" /wait "%DEST%\NanoExplorer.exe" /unregister
) else (
    echo 程序文件已不存在，跳过清理。
    echo 手工清理残留的旧版注册表与计划任务 ...
    reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v NanoExplorer /f >nul 2>&1
    reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\NanoExplorer" /f >nul 2>&1
    schtasks /Delete /TN "NanoExplorer" /F >nul 2>&1
    schtasks /Delete /TN "NanoExplorer.Run" /F >nul 2>&1
)

echo 删除快捷方式 ...
powershell -NoProfile -ExecutionPolicy Bypass -Command "foreach($p in @([Environment]::GetFolderPath('Desktop'),[Environment]::GetFolderPath('Programs'),[Environment]::GetFolderPath('Startup'))){ foreach($n in @('NanoExplorer.lnk','卸载 NanoExplorer.lnk')){ $f=Join-Path $p $n; if(Test-Path $f){ Remove-Item $f -Force } } }"

echo 删除程序文件 ...
if exist "%DEST%" rmdir /s /q "%DEST%"

echo.
echo 卸载完成。
pause
""").replace("%VER%", VERSION)

GUIDE = r"""NanoExplorer %VER%  使用说明
==================================================

一、系统要求
  · Windows 10 / 11（64 位）
  · Windows 7 / 8.1 需先安装 .NET Framework 4.8
  · 不需要管理员权限：0.9.18 起程序以普通用户身份运行，启动不弹 UAC。
    安装脚本会请求一次管理员权限，但那只是为了从旧版本（≤0.9.17 以管理员运行）
    升级上来时能结束旧进程、清掉旧计划任务；装好之后程序自己从不请求提权。

二、安装（推荐）
  A. 安装程序（最省事）：双击 NanoExplorer-%VER%-Setup.exe
       选安装目录（默认 %LOCALAPPDATA%\Programs\NanoExplorer）→ 点"安装"即可；
       安装程序只复制文件、创建桌面/开始菜单快捷方式和开始菜单里的「卸载 NanoExplorer」，
       在注册表登记一条卸载信息（「设置 → 应用」里可见、可卸载），并可选在启动文件夹
       放开机启动快捷方式；除此之外不写注册表。默认不需要管理员权限。
  B. 脚本安装：包内文件名是英文（中文名在 zip 里容易解压成乱码）：
       install.cmd = 安装     uninstall.cmd = 卸载     README.txt = 本说明
  1. 把压缩包解压到任意目录，不要在压缩包里直接双击
  2. 若程序来自网络，先右键 NanoExplorer.exe → 属性 → 勾选"解除锁定"
  3. 双击 install.cmd（= 安装），它会：
       检查 .NET Framework 4.8
       复制到 %LOCALAPPDATA%\Programs\NanoExplorer（配置与日志也保存在这里）
       清理旧版本写过的注册表残留，并登记卸载信息（「设置 → 应用」可见）
       创建桌面与开始菜单快捷方式
       询问是否开机启动（在启动文件夹放快捷方式，不弹 UAC、不写注册表）
  4. 安装完会自动启动

三、便携用法（不安装）
  直接双击 NanoExplorer.exe 就能浏览文件。0.9.39 起不再接管"双击文件夹"
  （保持系统默认，由资源管理器打开）；程序运行时只在注册表登记一条卸载信息
  （HKCU\...\Uninstall\NanoExplorer，「设置 → 应用」里可见），其余不写注册表。
  NanoExplorer.exe /register 用来重写这条卸载登记；
  NanoExplorer.exe /unregister 用于清理旧版本写过的注册表残留并移除登记。

四、关窗不会退出（重要）
  关闭窗口后程序留在托盘继续运行 —— 只有这样，Win+E、微信"打开所在文件夹"
  才会被接管。程序彻底退出后，这些请求会回到系统资源管理器。
  · 托盘图标：双击 = 打开主窗口
  · 托盘右键：打开主窗口 / 接管系统文件管理器窗口 / 退出 NanoExplorer
  · 真正退出：托盘菜单「退出 NanoExplorer」，或 Shift + 点关闭按钮
  · 想关窗即退出：右上角设置菜单→ 关闭窗口时留在托盘（取消勾选）

五、接管范围（0.9.39 起不再通过注册表接管）
  已接管（靠本程序进程内的窗口接管，不改系统默认设置）
    · Win+E 打开的资源管理器窗口
    · 微信"打开所在文件夹"、浏览器"在文件夹中显示"
    · 资源管理器把 zip/cab 当文件夹打开的窗口（可直接浏览压缩包内容）
  不再接管
    · 双击文件夹、盘符、"此电脑"：保持系统默认，由资源管理器打开
    · 回收站、控制面板等虚拟位置，仍交给系统
    · .zip 关联到 Bandizip / 7-Zip / WinRAR 时，左键仍由那个软件打开
      （那是它自己的文件关联，本程序不抢）

六、卸载
  安装版：开始菜单里的「卸载 NanoExplorer」，或执行安装目录里主程序的
  NanoExplorer.exe /uninstall（会问是保留 settings.json 还是连配置一起删）。
  0.9.41 起也在「设置 → 应用（已安装程序）」和「控制面板 → 程序和功能」里登记，
  可以直接在那里点卸载（调用的就是 NanoExplorer.exe /uninstall）；卸载后登记一并移除。
  脚本版：双击 uninstall.cmd（= 卸载）：删除启动文件夹/桌面/开始菜单快捷方式、
  程序文件（以及安装目录里的配置与日志），并清理旧版本写过的注册表残留
  和旧计划任务（NanoExplorer / NanoExplorer.Run）。需要保留配置请先备份 settings.json。
  也可以先在程序里 右上角设置菜单 → 清理旧版注册表接管，再手工删除目录。

七、出问题时看日志
  安装目录\app.log       启动、接管判定、钩子状态
  安装目录\error.log     异常堆栈
  （0.9.33 起配置和日志都在安装目录里；旧版本在 %APPDATA%\NanoExplorer，
    升级时旧配置会自动复制过来。程序的设置菜单 →「打开配置目录」可直接打开它）
  注意：0.9.36 起日志默认关闭，要先在右上角设置菜单（齿轮按钮）的「诊断 → 记录运行日志」里打开才会写；
    排查问题前先打开它再复现，或者直接用 /diag 启动（诊断模式会强制记录，见第二十九节）。
  重点两行：
      启动 NanoExplorer x.y.z | 64 位进程=… | 管理员=…
      运行配置: 系统窗口接管=… 钩子运行=… 关窗留托盘=… 开机启动=… 对话框跟随=…

  觉得启动慢？日志里搜"启动耗时"，每一步都记了毫秒数：
      启动耗时 进入 OnStartup = ?ms                      ← 进程创建到进入自己的启动代码
      启动耗时 单实例就绪 = ?ms
      启动耗时 配置与主题就绪 = ?ms
      启动耗时 主窗口已构造 = ?ms                        ← 解析界面 + 建导航树取图标
      启动耗时 首帧已渲染 = ?ms                          ← 从进程创建到看见窗口，约 850ms
    0.9.18 起是单进程启动，上面这几个数基本就是全部耗时（旧版双进程要翻一倍）。
    已有窗口时再启动只会转发过去，日志里那一行"转发给已有实例"通常在 100ms 以内。

  启动后还显示"管理员=True"？
    · 0.9.18 起程序不会请求提权。这种情况一般是旧版本（≤0.9.17）的托盘实例还在运行，
      新启动的进程把请求转发给了那个管理员实例。
      托盘右键 →「退出 NanoExplorer」，再启动一次即可。
    · 旧版本遗留的两个计划任务（NanoExplorer / NanoExplorer.Run）：
      重新运行一次 install.cmd 会自动删除，也可以在"任务计划程序"里手动删。

八、搜索功能已移除（0.9.14）
  为了轻量化，0.9.14 去掉了全盘搜索框和内置的 USN 实时索引：
    · 不再枚举 NTFS 变更日志，也不再常驻上百万条文件名；
    · 启动就能用，没有"首次建索引十几秒"的等待；
    · 空闲内存从约 90MB 降到 5-10MB，连续浏览多个目录后约 50-60MB。
  找文件请用地址栏进入目录浏览（Ctrl+L 直接输路径）。
  旧版本遗留的缓存 %APPDATA%\NanoExplorer\search-index-*.bin 可以直接删除。

九、左侧导航的展开箭头（0.9.15）
  目录树不再常驻显示加号 / 减号：鼠标移到某一项上（或该项被选中）时才显形，
  收起是向右的尖号 ">"，展开是向下的尖号 "v"，与资源管理器一致。
  箭头位置始终占位，所以文字不会因显示 / 隐藏而左右跳动。

十、控制面板只当快捷方式（0.9.16）
  左侧"控制面板"点一下就用系统窗口打开，程序里不再列出控制面板的分类和各项设置。
  在地址栏里输入 ::{26EE0668-A00A-44D7-9371-BEB064C98683} 也是同样的效果。

十一、取消管理员运行（0.9.18）
  早期版本为了全盘搜索索引必须以管理员运行；搜索在 0.9.14 删掉之后，这层壳就没有
  存在的理由了，0.9.18 把整套提权通道拆掉：
    · 不再有"普通进程 → 计划任务 → 管理员实例"的双进程启动；
    · 冷启动从约 1.5s 降到约 0.85s，日志里"启动耗时 首帧已渲染"就是实际数字；
    · 设置菜单里的"免 UAC 启动"一项随之删除，开机启动改回当前用户的启动项；
    · 双击文件夹转发请求也不再需要管道权限的额外放宽。
  代价：由以管理员运行的程序（任务管理器、部分安装器）弹出的资源管理器窗口接管不了，
  那些窗口仍由系统资源管理器打开。

十二、文件列表不再"打开后闪一下"（0.9.19）
  现象：开窗后一两秒，文件列表整片重画一次；切目录、切查看方式时偶尔也会闪。
  原因都在系统文件视图的"补刷"逻辑上，逐条修掉了：
    · 主题补刷原来每次建视图会启动两三组定时器（建视图一次、下发查看方式又一次），
      每组末尾各强制整块重绘一遍。现在只保留一组，且是"重新计时"而不是叠加。
    · 整块重绘原来带"擦背景"，列表条目会先整片消失再画回来。现在不擦背景，
      而且只有这一轮真的改过东西（新控件刚建出来、刚套上主题）才重画。
    · 切目录时没停掉的补刷定时器会落到新视图上，等于又下发一次查看方式 = 整表重排。
      现在导航/销毁视图时一起取消。
    · 宿主窗口原来要等第一次导航才挂子类，暗色主题下开窗那一下会露系统浅色底。
      现在窗口一建出来就上色、挂子类；"此电脑"来回切导致宿主重建时也会重新挂。
    · 窗口大小没变时不再重复 SetWindowPos（WPF 启动时会连发几次位置通知，
      每次都让 DefView 重排一遍）。

十三、鼠标侧键前进/后退不再错乱（0.9.20）
  现象：用鼠标侧键（后退/前进）时，有时候一次退两格、有时候该退却往前跳。
  两处根因都修掉了：
    · 历史栈原来靠"落点像不像上一条/下一条"猜方向。目录来回切换后，栈里会出现
      相同路径，这时按后退会被判成"前进"，指针原地打转。现在由按下的动作明确写下
      方向（后退 -1 / 前进 +1），落点对上了才移动指针，不再靠猜。
      顺带：普通导航（点文件夹、点上一级）一律截断前进栈再追加，和资源管理器一致。
    · 一次物理按压可能同时产生两条消息（原生视图的 XBUTTON + 驱动补发的
      APPCOMMAND，后者还会沿父窗口链往上冒），视图处理一次、主窗口再处理一次，
      一下就退两格。现在两条消息合并去抖（同一方向 120ms 内只认第一条），
      并且在原生视图里就把消息吃掉，不让它往上冒。
    · 另外侧键触发的导航改为延后一拍执行：导航会重建系统视图，
      而这条鼠标消息正由那个窗口在派发，边派发边拆窗口容易让状态错乱。
  想复查：日志里搜"历史 "，能看到每次导航后的指针位置 x/y，一次按压只应该动一格。

十四、滚滚轮时文件列表不再闪（0.9.21）
  现象：文件/子目录多的目录里滚一下鼠标滚轮，列表整片"变底色再冒出条目"地闪。
  根因是"擦背景"和"画内容"分两趟做，落在屏幕上就是两帧：
    · 系统给窗口发擦背景（WM_ERASEBKGND）时拿到的是窗口 DC，填色当场可见；
      紧接着的 WM_PAINT 才是列表用双缓冲把"背景 + 行"整体贴出。
    · 现在列表上的擦背景平时只回"已擦过"、不真的填：底色交给双缓冲那一次贴出。
      填的颜色本来就和列表底色一样（亮 #FFFFFF / 暗 #232427），不会留下脏像素；
      只有新建视图 / 切主题那一次才真填（那时屏幕上还是旧颜色）。
    · 列表开着"背景透明"样式（暗色下让名称列不变白底的必需项），它会向父窗口要
      一块背景（WM_PRINTCLIENT）。这条原来没人接，位图里就是未初始化的内容，
      滚动时闪出来的白条/灰条就是它。现在统一填列表底色，DC 自带裁剪区，
      只会画到该画的条带上。

十五、启动提速：把读盘挪出 UI 线程（0.9.22）
  现象：在自己这台机器上开窗约 0.8 秒，换一台 Win10 电脑却要 3 秒左右。
  慢的那部分不是"程序算得慢"，而是"窗口出来了还在等 I/O"：
    · 驱动器枚举改到后台线程。DriveInfo 会真的去问每个卷（断开的网络映射盘
      单个就能卡一两秒，空读卡器、机械盘也慢），而左栏"此电脑"根节点每次启动
      都会自动展开；自绘的"此电脑"视图同样要读容量。这两处以前都跑在 UI 线程上。
    · 左栏三个根节点（此电脑 / 网络 / 控制面板）的图标也改到后台线程取。
      "网络"那一下会实例化 Shell 的网络命名空间，机器上网络发现慢时能卡一两秒。
    · 接管钩子、注册表检查、首次接管提示挪到首帧之后再启动：装钩子要起线程并
      碰 Shell，这些都不该算进"开窗"。
    · 新增一行日志"启动期界面最长停顿"（15ms 心跳）。报"启动慢"时，
      先看 app.log 里这几行打点：如果某个"启动耗时 xxx"数值特别大，说明卡在那一阶段；
      如果"最长停顿"很大，说明窗口出来后还有同步 I/O 占着 UI 线程。
  本机实测（冷启动、单进程）：首帧约 0.78~0.81 秒（0.9.21 为 0.83 秒），
  首帧后最长停顿 20~30ms。

十六、图标更清楚、磁盘占用条加厚（0.9.23）
  现象：左栏各图标和"此电脑"里的磁盘图标发虚，占用进度条偏薄。
  原因：系统图标不是矢量，是 ICO 里 16/20/24/32/48/256 这几个固定位图档，
        小图标档只有 16px。Windows 缩放设成 125% / 150% 时，16 DIP 的图标
        实际要占 20 / 24 个屏幕像素，拿 16px 的原图去铺就等于放大，边缘必糊。
  改法：按当前系统缩放比算出"设备像素"再向系统要图（125% 要 20px、150% 要 24px，
        磁盘图标 32 DIP 在 150% 下要 48px），显示时 1:1，不再二次拉伸；
        缩放屏上的文件夹图标改取 32px 大图再缩下来（下采样比上采样干净）；
        所有图标一律用高质量缩放，减少半像素错位带来的发虚。
  占用条：高度 12 → 16，圆角加大，填充条内缩 2px 留出一圈底槽，看起来有厚度；
        磁盘磁贴高度 70 → 76 以容纳加厚的条。

十七、Ctrl+C / Ctrl+X / Ctrl+V 一定能用（0.9.25）
  现象：选中文件按 Ctrl+C、Ctrl+V 有时完全没反应；Ctrl+X 剪切也没有。
  原因：文件区是用来宾原生列表托管的，键盘消息被那个子窗口直接收走；焦点一旦
        落在工具栏 / 侧栏 / 标签栏 / 地址栏外，按键又只走 WPF 那条路。原来只在
        原生视图的子类过程里接这两个键，所以"焦点在哪"决定了能不能用。
  改法：在消息泵层面（ComponentDispatcher.ThreadPreprocessMessage）统一拦一层，
        只要不是正在输入文字（地址栏 / 重命名框），Ctrl+C / Ctrl+X / Ctrl+V 都交给
        当前标签处理；原生视图里的老逻辑保留作兜底，同一条按键 300ms 内只执行一次，
        不会粘出两份。状态栏会给出"已复制 / 已剪切 / 已粘贴 / 已移动 / 没有选中文件"
        的提示，不再是按下去毫无声息。
  剪切：Ctrl+X 和复制写的是同一份 CF_HDROP，额外写一条系统格式
        "Preferred DropEffect" = 2（移动）。粘贴时读到这个标记就走 SHFileOperation
        的"移动"，搬完顺手把剪贴板清掉（和资源管理器一致），不会出现第二次粘贴去搬
        已经不存在的文件。从资源管理器剪切、到本程序里粘贴同样生效（反之亦然）。
        剪切后列表里的条目不会像资源管理器那样变灰——内嵌视图的绘制不归我们管，
        状态栏和"是否真的搬走"这两处能确认它生效了。
  另外：剪贴板被别的程序（输入法、截图工具）占用时原来一次失败就放弃，现在会重试
        几次；粘贴读不到文件时也会在日志里写明原因。

十八、显示隐藏文件 / 系统文件 / 扩展名（0.9.26，0.9.39 改为只读）
  「文件显示」这三项本来就是 Windows 的全局设置（HKCU\...\Explorer\Advanced 下的
  Hidden / ShowSuperHidden / HideFileExt），资源管理器和本程序读的是同一份。
  0.9.39 起程序不写注册表，所以不再在设置菜单里直接切换这三项：
    · 设置菜单 → 文件显示 → 「打开系统「文件夹选项」…」打开系统对话框去改；
    · 程序只读取这三项的值；在系统对话框里改完切回本窗口，会自动重新读取并刷新列表，
      不会出现"两处不一致"。
  说明：系统文件要打开「显示隐藏文件」才看得到效果（系统文件本身就是隐藏文件）。
  其余选项（比如鼠标单击打开项目、显示预览缩略图）也在「文件夹选项」里改。

十九、标签栏、Ctrl+A、改名时的按键（0.9.27）
  · 标签太多、名字太长时最右边那枚标签只露半截，关闭按钮跟着被裁掉。
    原来每个标签按标题自己撑（120~220），装不下就被标签栏裁掉。
    现在由标签栏统一分摊宽度：标签越多一起变窄、标题用省略号（鼠标停上去
    有完整标题），关闭按钮始终留在视野里；切到某个标签时还会自动滚到可见处。
  · Ctrl+A 原来没反应：内嵌的 DefView 没有外壳站点，这个键没人接。
    现在由本程序自己对系统列表发"全选"，状态栏会提示已全选。
  · 单击已选中的文件名进入"重命名"状态后，按 Del 会删掉整个文件、按
    Ctrl+C/X 会去操作文件——因为那时按键还被当成文件操作接走了。
    现在只要焦点在那个改名输入框里（原生 Edit），Del / Ctrl+C / Ctrl+X /
    Ctrl+V / Ctrl+A 全部交还给它，就是普通的文字编辑：删字、复制文字，
    不会碰到文件本身。
  · 顺带补了一项让外部工具能取到"当前目录"：本窗口会把自己登记进 Windows
    的 ShellWindows 集合，并按资源管理器的做法在导航/切标签/激活时上报路径
    （LocationURL 用标准的 file:///C:/.../ 形式，和资源管理器一致）。
    用独立进程验证过：条目可见、句柄是本窗口、路径是当前标签。

二十、复制当前目录路径（0.9.28）
  · 新增 Ctrl+Shift+C：把当前文件夹的完整路径复制到剪贴板（和资源管理器
    同款快捷键），状态栏会显示复制了什么。标签上右键也有"复制文件夹路径"。
    典型用法：在别的程序弹出的"打开/保存"对话框里按 Ctrl+L（或点它的地址栏），
    Ctrl+V 粘贴，回车即可跳到这个文件夹。
  · 为什么不用 Listary 的 Ctrl+G：Listary 5 的"快速切换"靠一个前台窗口检查
    定时器，只认它内置支持的几个文件管理器（资源管理器 CabinetWClass、
    Total Commander 等），拿窗口类名比对。本程序是 WPF 窗口，类名形如
    HwndWrapper[NanoExplorer.exe;;<每次启动都变的 GUID>]，它第一步就跳过了；
    实测让它在旁边看着本程序导航，它的历史库连一条记录都不写。这一版也没有
    给用户自定义窗口类型的界面入口。要让 Listary 认，只能把整个窗口宿主改成
    类名 CabinetWClass 的 Win32 外壳窗口，代价太大、风险太高，没做。
    所以这里给一条不依赖任何外部工具的路。
  · 注意：Ctrl+Shift+C 只作用于"当前目录"，即使用文件区选中了文件，
    它复制的仍是文件夹路径；普通 Ctrl+C 复制文件的老行为完全不变。

二十一、"打开/保存"对话框跟着你走（0.9.29）
  · 场景：在别的程序里点了"打开"或"另存为"，对话框停在一个不相干的目录。
    Ctrl+Shift+C 复制路径的方法能用，但还得回对话框里 Ctrl+L 粘贴。
    这一版把最后一步也省了：对话框开着的时候，切到本程序（任何标签）或任意
    一个系统资源管理器窗口，对话框自己就跳到那个目录；切回来接着选文件。
  · 在对话框里已经敲了一半的文件名不会丢：跳过去之后会自动补回去
    （只补纯文件名，粘进去的完整路径不补）。
  · 原理用的是对话框本来就有的行为："文件名框里是一个已存在的文件夹时按
    '打开'＝跳进去"，不是模拟鼠标键盘。消耗的是本程序 0.9.27 起就有的那个
    前台窗口钩子，不注入任何进程。
  · 限制（写清楚免得当成 bug 找）：
      - 只认系统标准的"打开/保存"对话框。Office、Adobe 这类自绘的对话框
        不响应；对方程序以管理员身份运行时，本程序写不进去（系统权限隔离）。
      - 本程序得在后台跑着（关窗留托盘时同样有效）。
      - 对话框里如果正处在"搜索"输入框里打字，切窗口回来时按的那一下
        "打开"可能被搜索框吃掉，这时再切一次即可。
  · 设置里可以单独关掉（设置菜单 ->「打开/保存对话框跟随目录」），关掉后本程序
    完全不碰别人的窗口。

二十二、Ctrl+G 当前目录快速跳转（0.9.30）
  · 在任何标签里按 Ctrl+G，窗口顶部弹出一个输入框：打几个字就把当前目录里
    匹配的文件夹/文件列出来（空格分隔的多个词要求全部命中，顺序随意，
    例如"报 27"能找到"报表2027.xlsx"），↑↓ 选、回车打开，Esc 或点外面关掉。
  · 回车的结果：目录＝跳进去（在同一个标签里，不新开）；文件＝先选中它，
    再交给默认程序打开。
  · 也能当"地址栏"用：直接输入或粘贴 C:\...、\\服务器\共享、.. （上一级）、
    .（当前）、~（用户目录），第一行会出现"跳转"，回车就过去。
  · 只读当前这一层目录，不做全盘搜索：所以它是"瞬间出结果"的，不怕大目录
    （实测 C:\Windows\System32 的 4625 项也能一开就有）；读盘放在后台线程，
    网络盘卡住也不会把界面冻住。
  · 这是本程序内建的功能，和 Listary 无关；Listary 认不了本程序的窗口，
    所以不要指望在别的程序的"打开/保存"对话框里按 Ctrl+G —— 那种场景用
    上面第二十一条（对话框自动跟随）或第二十条（Ctrl+Shift+C 复制路径）。

二十三、此电脑里的文件夹和磁盘也能右键了（0.9.31）
  · 在"此电脑"页面，对文件夹磁贴或磁盘磁贴点右键，弹出和 Windows 资源管理器
    同一份原生菜单：打开、固定到快速访问、在新窗口中打开、属性、格式化（磁盘）、
    弹出（U 盘）等系统外壳项都在；最下面还多了本程序的两项："在新标签页中打开"、
    "复制路径"。
  · 键盘同样可用：选中磁贴后按菜单键或 Shift+F10。
  · 只对磁贴生效，点空白处不会弹菜单。

二十四、插入 U 盘 / 手机时自动刷新（0.9.32）
  · 插上 U 盘、移动硬盘、读卡器或手机（MTP/PTP 便携设备），左侧导航栏和
    "此电脑"页面会自动更新，不用重启也不用手动刷新；拔出后同样自动消失。
    两种情况都覆盖：
      - 内存卡 / U 盘这类有盘符的设备：出现在"此电脑"和左栏"此电脑"下面，
        带可用/总容量占用条（和其他磁盘一样，占满 90% 会转红）。
      - 手机 / 相机这类便携设备：它们没有盘符，以前用 DriveInfo 根本看不见，
        现在直接问 Windows 外壳要"此电脑"里的条目，和资源管理器显示的一致；
        磁贴显示设备名和图标，不画容量条，下方写"便携设备"。
  · 左栏里点开手机可以逐级展开里面的文件夹（内部存储、SD 卡等），点开就是
    在标签页里浏览设备内容；右键菜单同样是系统原生那一份（弹出、属性等）。
  · 为什么以前不刷新：程序没有接系统的设备变化通知（WM_DEVICECHANGE），
    所以列表一直停在打开窗口时的样子。手机出现得慢一点（系统要装驱动、
    外壳要过一两秒才登记），所以收到通知后会多补刷两次。
  · 没有变化时不重排列表：重复的通知不会让左栏或"此电脑"闪一下，也不会把
    已经展开的目录收起来。

二十五、SmartScreen 提示
  程序未做代码签名，首次运行可能提示"Windows 已保护你的电脑"：
  点"更多信息" → "仍要运行"。（Setup.exe 也一样。）

二十六、安装包与配置保存在安装目录（0.9.33）
  · 新增标准安装程序 NanoExplorer-%VER%-Setup.exe：双击后选安装目录（默认
    %LOCALAPPDATA%\Programs\NanoExplorer）→ 点「安装」即可，装完自动启动。
    它负责：复制程序文件、创建桌面与开始菜单快捷方式、在开始菜单放「卸载 NanoExplorer」
    入口、按需在「启动」文件夹放开机启动快捷方式。
    0.9.39 起不再接管双击文件夹 / 盘符 / 此电脑，也不再写 Run 开机启动值；
    0.9.41 起恢复在 Windows「设置 → 应用」里的卸载登记（只写 HKCU\...\Uninstall\NanoExplorer
    这一个键，同时保留开始菜单的卸载快捷方式）。默认不需要管理员权限。
    也支持静默参数（脚本、批量安装用）：
      NanoExplorer-%VER%-Setup.exe /silent [/dir=目录] [/autostart] [/no-launch] [/no-shortcuts]
      NanoExplorer.exe /uninstall [/silent] [/keepconfig]      （开始菜单「卸载 NanoExplorer」调用的命令）
  · 配置搬家：settings.json、收藏和日志（app.log / error.log）从这一版起都保存在安装目录里
    （以前在 %APPDATA%\NanoExplorer）。
    把安装目录整个拷走就是一份便携版，配置跟着走。从旧版本升级时，首次启动自动把
    %APPDATA%\NanoExplorer 里的旧配置复制一份到安装目录（旧文件留着当备份，不删）。
    只有安装目录不可写（例如手动把 exe 解压进了 Program Files）才仍用
    %APPDATA%\NanoExplorer。
  · 卸载：开始菜单里的「卸载 NanoExplorer」，或执行安装目录里主程序的
    NanoExplorer.exe /uninstall，会问是保留配置还是连配置一起删；卸载会清理旧版写过的
    注册表残留、删除桌面/开始菜单/启动文件夹快捷方式和程序文件。
    设置菜单里的「打开配置目录」现在打开的就是安装目录。

二十七、收进托盘时关闭所有标签 + 鼠标中键关闭标签（0.9.34）
  · 关闭窗口收进托盘时，所有标签一并关闭：每个标签对应的系统文件视图、COM 引用
    和内存全部释放，后台只留系统接管钩子和托盘图标。
    再次从托盘打开窗口（或外部请求唤醒本程序）时自动新开一个标签，并回到收进托盘前
    所在的目录；打开新目录（如微信"打开所在文件夹"）时就直接开那个目录。
  · 标签支持鼠标中键（滚轮键）单击直接关闭，和浏览器一致。左键点 ×、Ctrl+W、
    标签右键"关闭"照旧可用；中键只对标签本身生效，点标签栏空白处不会关东西。

二十八、安装器不再自复制 / 不再用 cmd 自删（0.9.35）
  · 0.9.34 的安装器被 360 启发式报成"木马(银狐木马)"：单文件安装器内嵌主程序、安装时
    把自身复制成 Uninstall.exe、卸载时调用 cmd.exe 延时自删，这几条叠在一起正好撞上
    木马投递器的典型行为链，加上程序没有数字签名，就被按可疑家族直接隔离了。
  · 0.9.35 起：
      - 不再把安装器自身复制成 Uninstall.exe。卸载改由主程序自己完成：
        NanoExplorer.exe /uninstall（Windows「设置 → 应用」的卸载按钮调用的就是它），
        安装/升级时还会顺手清掉旧版留下的 Uninstall.exe；
      - 卸载不再调用 cmd.exe 的 ping & del/rmdir 延时自删：主程序删掉其他文件后，
        把正在运行的自身改名移出安装目录到临时目录（重启后删除，排不上就留在 %TEMP%
        由系统清理），安装目录随即整个删除；保留配置时只剩 settings.json。
      - 手动卸载：NanoExplorer.exe /uninstall [/keepconfig] [/silent]；
        直接运行 Setup.exe /uninstall /silent 也仍然可用。
  · 说明：安装器仍是未签名的单文件 exe，首次运行仍可能被 SmartScreen 或国产杀软提示；
    遇到误报可在 360 误报反馈页（https://open.soft.360.cn/report.php）提交样本，
    彻底减少误报需要给主程序和安装器做代码签名。

二十九、运行日志改为可选、默认关闭（0.9.36）
  · 0.9.36 起不再默认往安装目录写 app.log / error.log：之前每次启动、接管判定、健康检查
    都会记一行，长时间用下来日志会越积越大，而且绝大多数用户根本用不上它。
  · 需要排查问题时：右上角设置菜单（齿轮按钮）最下面「诊断 → 记录运行日志」点一下即开启，再点一下关闭，
    立即生效并保存在 settings.json（loggingEnabled，缺省关闭）。开启后文件仍保存在安装目录。
  · 开着日志也有上限：app.log 超过 1 MB、error.log 超过 512 KB 会自动清空重写，不会无限增长。
    关闭只是不再写，已有的 app.log / error.log 会保留，不会自动删除。
  · 诊断模式不受开关影响：命令行 /diag 或环境变量 NANOEXPLORER_DIAG=1 时照旧写日志
    （自动化验证与诊断自检依赖它）。
  · 未预期异常的弹窗：开着日志时照旧提示"已记录到日志：<安装目录>"；关着时只显示异常信息，
    并提示可在设置菜单（齿轮按钮）里打开「记录运行日志」后再反馈问题。

三十、继续降低杀软误报（0.9.37）
  · 背景：0.9.35 去掉了自复制和 cmd 自删，但安装器仍是未签名的单文件 exe，
    在部分电脑上仍会被 360 等国产杀软按启发式拦截。0.9.37 再把像木马投递器的行为特征拆掉：
      - 创建快捷方式不再调用 WScript.Shell 脚本宿主，改用系统原生 IShellLink 接口写 .lnk；
      - 安装后的"注册接管 + 开机启动"合并成一次调用（NanoExplorer.exe /register /autostart
        或 /register /noautostart），安装器不再连续起两个隐藏子进程；
      - /register 时先查计划任务缓存，本机没有旧版计划任务就不再白起 schtasks.exe；
      - 卸载时自我移除改名为 .tmp（不再用 .tmp.exe），少一个"把 exe 藏到临时目录"的特征。
  · 如果仍然被拦截，按这个顺序处理：
      1) 到 360 误报反馈页提交样本：https://open.soft.360.cn/report.php
         上传 NanoExplorer-<版本>-Setup.exe，填写邮箱、误报截图和说明（官方称 1~2 个工作日处理）。
         建议把 zip/7z 里的 NanoExplorer.exe 也单独提交一次（两个是不同文件，会分别判定）。
      2) 到 360 软件开放平台 https://open.soft.360.cn/ 登记软件做人工 + 多引擎检测，
         让后续版本有稳定的白名单来源。
      3) 根本办法是代码签名：给主程序和安装器购买代码签名证书（OV/EV）。打包脚本已支持：
         设置环境变量 NANOEXPLORER_SIGN_PFX（.pfx 路径）和 NANOEXPLORER_SIGN_PASSWORD，
         再运行 python tools/make_package.py，会自动用 signtool 先签主程序、再签安装器。
      4) 临时绕过：在 360 的恢复区把被隔离的文件恢复并加入信任；或解压 zip/7z 后
         直接运行 NanoExplorer.exe（不走安装器）。
  · 说明：未签名的单文件安装器本质上就是"释放并运行内嵌 exe"，无论怎么改都可能被个别
    启发式引擎误判；要稳定不被告警，最终还是要靠代码签名 + 厂商白名单。

三十一、安装器不再拉起隐藏子进程（0.9.38）
  · 背景：0.9.37 安装时仍会被 360「进程防护」拦截 NanoExplorer.exe —— 安装器隐藏拉起
    NanoExplorer.exe /register /autostart 子进程、由未签名安装器写文件夹接管键，正撞行为特征。
  · 安装器进程内直接注册：系统接管（三个根键的默认动词、NanoExplorerOpen\Icon\command）、
    备份 shell-backup.json、开机启动 Run 键，全部由安装器自己写，规则和备份格式与主程序一致；
    卸载时也由安装器自己按备份还原，不再调用 NanoExplorer.exe /unregister。
    （主程序的 /register /unregister /autostart 命令仍保留，供脚本与自愈使用。）
  · 快捷方式先删后写：360 的快捷方式防护会拒绝未知程序原地改写已有 .lnk（E_ACCESSDENIED），
    所以覆盖安装时先删除旧 .lnk 再新建，避免升级后快捷方式仍指向旧目录。
  · 仍建议：提交 360 误报反馈页 / 软件开放平台，条件允许时做代码签名（见第三十节）。

三十二、程序完全不写注册表（0.9.39）
  · 安装器：不再写 HKCU 的 Uninstall 卸载登记、Run 开机启动、文件夹/盘符/此电脑三个
    shell 根键 —— 安装过程对注册表零写入。升级旧版本（≤0.9.38）时只做一次清理：
    按旧版 shell-backup.json 还原默认动词、删 Run 值和旧卸载登记、清旧计划任务。
  · 开机启动：改为在「启动」文件夹放快捷方式
    （%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\NanoExplorer.lnk），
    纯文件操作；任务管理器「启动应用」里照样能看到、能禁用。
    提示：360 等安全软件的“开机启动项防护”可能弹窗询问是否允许，个别情况下会静默
    拦截约半分钟后再拒绝。被拒时安装器给出警告、/autostart 返回退出码 1、设置菜单
    提示检查安全软件，不会改写注册表绕过。
  · 命令行维护（/autostart、/noautostart、/unregister、/register）不再弹窗，
    只通过退出码反馈（0 成功、1 失败），便于脚本与自动化调用。
  · 卸载入口：改为开始菜单里的「卸载 NanoExplorer」快捷方式（参数 /uninstall）。
    （0.9.39–0.9.40 因此不在「设置 → 应用」的已安装应用列表里；0.9.41 已恢复登记，见第三十四节。）
  · 不再接管"双击文件夹 / 盘符 / 此电脑"：那必须改系统默认动词（只能写注册表）。
    现在双击文件夹仍由系统资源管理器打开；程序内的"接管系统文件管理器窗口"
    （Win+E、微信打开所在文件夹等）靠进程内钩子，不碰注册表，照常可用。
  · 「文件显示」三项（隐藏文件 / 系统文件 / 扩展名）不再在程序里直接切换：
    设置菜单只留「打开系统文件夹选项…」按钮；程序只读取这些系统设置，
    改了系统选项回到窗口会自动同步刷新。
  · 设置菜单底部「清理旧版注册表接管」：一次性清掉 ≤0.9.38 写过的接管键、Run 值、
    旧卸载登记和旧计划任务，并移除开机启动快捷方式；新装的版本点了是空操作。
  · 本程序运行时只读取注册表（文件夹选项、旧版残留判断），不创建、不修改任何键值。

三十三、0.9.40：拔盘自动关标签 / 大文件粘贴不卡 / 护眼绿主题
  · 拔掉 U 盘、移动硬盘或手机后，停在已移除设备上的标签页自动关闭；
    如果所有标签都在该设备上，当前标签退回「此电脑」，窗口不会退出。
  · 复制 / 移动大文件改在后台线程执行：进度条、重名覆盖确认仍由系统接管，
    拷贝期间窗口、标签和其它目录都能正常操作；完成后再刷新目录并提示"已粘贴/已移动到当前文件夹"。
  · 新增护眼绿主题（经典豆沙绿底色，文件列表、列标题、侧栏、状态栏一并换色）：
    工具栏主题按钮按「浅色 → 深色 → 护眼绿」循环，也可在设置菜单「主题」里直接三选一。

三十四、0.9.41：恢复「设置 → 应用 / 控制面板 → 程序和功能」卸载登记
  · 0.9.39 为了"零注册表"把卸载登记键也删了，结果系统「设置 → 已安装程序」和
    「控制面板 → 程序和功能」里都找不到 NanoExplorer，卸载只能去开始菜单或手动删目录。
  · 现恢复这唯一一个注册表键：HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\NanoExplorer
      DisplayName=NanoExplorer / DisplayVersion=当前版本 / Publisher=NanoExplorer
      InstallLocation=安装目录 / DisplayIcon=exe,0 / EstimatedSize=目录体积(KB)
      UninstallString="安装目录\NanoExplorer.exe" /uninstall
      QuietUninstallString="安装目录\NanoExplorer.exe" /uninstall /silent
      NoModify=1 / NoRepair=1 / InstallDate
  · 写入时机：安装器安装/升级时写一次；主程序启动后在后台核对一次，缺了或版本、目录、
    体积变了才重写（值没变完全不碰注册表，不拖慢启动）；NanoExplorer.exe /register 可手动重写。
  · 卸载时删除（NanoExplorer.exe /uninstall、Setup.exe /uninstall、/unregister 都会删）；
    设置菜单「清理旧版注册表接管」不再误删这条登记。
  · 其余保持 0.9.39 的约定：开机启动仍是启动文件夹快捷方式，不写 Run；不接管双击文件夹。

三十五、0.9.42：修复"控制面板打不开"（窗口被挪到屏幕外）
  · 现象：程序运行时打开控制面板（开始菜单 / Win+X / 程序左侧栏那一项）什么都不弹出来。
  · 原因：窗口接管功能把新出现的资源管理器窗口先挪到 (-32000,-32000) 藏起来，同时记下建窗瞬间的
    位置准备"还回去"。控制面板这类虚拟位置建窗时 Explorer 本身就把它放在 (-32000,-32000) 占位，
    还回系统时又照着这个坐标还原并显示 —— 窗口其实可见，只是永远停在屏幕外。
  · 修复：建窗位置不可用（宽高太小或坐标 ≤ -30000）时不再照搬，改按窗口大小在工作区居中显示；
    日志里会记「窗口原位置在屏幕外，已放回可见区域」。
  · 如果你的电脑上已经有一个"打不开"的控制面板窗口（在任务栏可能看得到缩略图但点不出来），
    升级后新打开一次即可；重启或任务栏右键关闭那个旧窗口也能清掉。

三十六、0.9.43："此电脑"里每个盘符的容量自动更新
  · 现象：停在"此电脑"页面时，往磁盘里拷了文件、删了东西（不管是在别的标签页、别的程序，
    还是资源管理器里操作的），盘符磁贴上的"xx GB 可用，共 xx GB"和占用条一直不变，
    必须切走再切回来或按 F5 才会刷新。
  · 原因：容量只在切换到"此电脑"或手动刷新时读一次，读完之后就没人再问了。
  · 现在：
    - 停在"此电脑"且窗口在前台时，每 3 秒在后台重读一次各盘容量；读之前先看上一轮
      是否还在读（网络盘卡住时不会越堆越多线程）。
    - 只有盘符/设备集合没变、只是容量数字变了时，直接改现有磁贴的数值（属性通知原地刷新），
      不重排磁贴 —— 选中的盘和滚动位置都不会丢，也不会闪一下。
    - 切出去再切回来（从别的程序拷完东西回来），窗口激活时立刻补读一次。
    - 按 F5 刷新"此电脑"也改成静默重读，不再先把整页清空。
    - 插拔 U 盘 / 手机时的刷新逻辑不变；离开"此电脑"、窗口失焦或收进托盘时停止轮询。
""".replace("%VER%", VERSION)


def write(path, text):
    with open(path, "w", encoding="gbk", newline="\r\n") as f:
        f.write(text)


def main():
    name = "NanoExplorer-%s" % VERSION
    stage = os.path.join(DIST, name)

    if os.path.isdir(stage):
        shutil.rmtree(stage)
    os.makedirs(stage)

    # 有证书就先签主程序，再把签过名的主程序嵌进安装器
    sign_file(os.path.join(BIN, "NanoExplorer.exe"))
    for f in ("NanoExplorer.exe", "NanoExplorer.exe.config"):
        shutil.copy2(os.path.join(BIN, f), os.path.join(stage, f))

    # 安装程序：重新编译（把刚构建好的主程序内嵌进去），产出单文件 Setup.exe
    setup_proj = os.path.join(ROOT, "tools", "setup", "NanoExplorerSetup", "NanoExplorerSetup.csproj")
    setup_build = subprocess.run(["dotnet", "build", setup_proj, "-c", "Release", "-v", "q"], cwd=ROOT)
    if setup_build.returncode != 0:
        print("安装程序编译失败，停止出包")
        sys.exit(1)
    setup_src = os.path.join(ROOT, "tools", "setup", "NanoExplorerSetup", "bin", "Release", "net48",
                             "NanoExplorerSetup.exe")
    sign_file(setup_src)
    shutil.copy2(setup_src, os.path.join(stage, VERSION_SETUP))
    shutil.copy2(setup_src, os.path.join(DIST, VERSION_SETUP))
    print("安装程序: %s (%.0f KB)" % (VERSION_SETUP, os.path.getsize(setup_src) / 1024))

    # 文件名只用 ASCII：中文名在 zip 里没有可靠编码（资源管理器按 OEM 代码页读），
    # 换台机器解压可能变成乱码。中文都在文件内容里。
    write(os.path.join(stage, "install.cmd"), INSTALL)
    write(os.path.join(stage, "uninstall.cmd"), UNINSTALL)
    write(os.path.join(stage, "README.txt"), GUIDE)

    zip_path = os.path.join(DIST, name + "-win64.zip")
    if os.path.exists(zip_path):
        os.remove(zip_path)

    with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED) as z:
        for f in sorted(os.listdir(stage)):
            z.write(os.path.join(stage, f), os.path.join(name, f))

    # 7z：Bandizip 命令行在版本目录内按相对路径打包。
    # 注意不要加 -t7z，加了会返回 RC=5 且不生成文件。
    bc = r"C:\Program Files\Bandizip\bc.exe"
    made_7z = False
    if os.path.exists(bc):
        files = sorted(os.listdir(stage))
        rc = subprocess.run([bc, "a", name + ".7z"] + files, cwd=stage).returncode
        src7z = os.path.join(stage, name + ".7z")
        if rc == 0 and os.path.exists(src7z):
            shutil.copy2(src7z, os.path.join(DIST, name + ".7z"))
            made_7z = True
            print("7z: OK")
        else:
            print("7z 打包失败 rc=%s" % rc)
    else:
        print("未找到 Bandizip，跳过 7z")

    size = os.path.getsize(zip_path)
    print("打包完成: %s (%.0f KB)" % (zip_path, size / 1024))
    if made_7z:
        print("          %s (%.0f KB)" % (os.path.join(DIST, name + ".7z"),
                                         os.path.getsize(os.path.join(DIST, name + ".7z")) / 1024))
    for f in sorted(os.listdir(stage)):
        print("   %-28s %8.0f B" % (f, os.path.getsize(os.path.join(stage, f))))

    # dist 根目录留一份可直接双击的 exe / config
    for f in ("NanoExplorer.exe", "NanoExplorer.exe.config"):
        shutil.copy2(os.path.join(BIN, f), os.path.join(DIST, f))

    if "--no-push" in sys.argv:
        print("（--no-push：跳过上传 GitHub）")
        return

    publish()


def git(*args):
    env = dict(os.environ)
    # 没凭据时宁可报错也不要卡在交互式输入上（脚本是无人值守跑的）
    env["GIT_TERMINAL_PROMPT"] = "0"
    return subprocess.run(["git"] + list(args), cwd=ROOT, env=env,
                          capture_output=True, text=True,
                          encoding="utf-8", errors="replace")


def publish():
    """把这一版的改动、发布包和版本标签提交并推到 GitHub。

    凭据走本机 ~/.git-credentials（credential.helper=store），仓库里不含任何 token。
    推送失败只打印原因、不抛异常：包已经打好了，不该因为网络把整个流程判成失败。
    """
    if git("rev-parse", "--is-inside-work-tree").returncode != 0:
        print("上传：当前目录不是 git 仓库，跳过")
        return

    tag = "v" + VERSION

    git("add", "-A")
    staged = git("status", "--porcelain").stdout.strip()
    if staged:
        msg = "NanoExplorer %s：发版" % VERSION
        r = git("commit", "-m", msg)
        if r.returncode != 0:
            print("上传：提交失败\n" + (r.stderr or r.stdout))
            return
        print("上传：已提交 %s（%d 个文件变动）" % (msg, len(staged.splitlines())))
    else:
        print("上传：没有新的改动需要提交")

    if git("rev-parse", "-q", "--verify", "refs/tags/" + tag).returncode != 0:
        r = git("tag", "-a", tag, "-m", "NanoExplorer " + VERSION)
        if r.returncode != 0:
            print("上传：打标签失败\n" + (r.stderr or r.stdout))
    else:
        # 同一版本又出了包（修完 bug 重打），标签要跟着走到最新提交，
        # 否则 tag 停留在半成品那次，拿 tag 校验的人会对不上。
        old = git("rev-list", "-n", "1", tag).stdout.strip()
        new = git("rev-parse", "HEAD").stdout.strip()
        if old != new:
            git("tag", "-f", "-a", tag, "-m", "NanoExplorer " + VERSION)
            print("上传：标签 %s 已移动到最新提交" % tag)
        else:
            print("上传：标签 %s 已是最新" % tag)

    r = git("push", "origin", "HEAD")
    if r.returncode != 0:
        print("上传：推送分支失败\n" + (r.stderr or r.stdout))
        return

    r = git("push", "--force", "origin", tag)
    if r.returncode != 0:
        print("上传：推送标签失败\n" + (r.stderr or r.stdout))
        return

    print("上传：代码已推送")
    make_release(tag)


def gh_token():
    """GitHub 凭据：优先环境变量 GH_TOKEN，其次本机 ~/.gh_token（在仓库外，不会入库）。"""
    token = os.environ.get("GH_TOKEN", "").strip()
    if token:
        return token

    path = os.path.join(os.path.expanduser("~"), ".gh_token")
    try:
        with open(path, "r", encoding="utf-8") as f:
            return f.read().strip()
    except OSError:
        return ""


def github(method, path, body=None, token="", raw=None, content_type="application/json"):
    """调 GitHub REST。返回 (状态码, 解析后的 JSON 或 None)。"""
    import json
    import urllib.error
    import urllib.request

    url = "https://api.github.com" + path if path.startswith("/") else path
    data = raw if raw is not None else (json.dumps(body).encode() if body is not None else None)

    req = urllib.request.Request(url, data=data, method=method)
    req.add_header("Authorization", "token " + token)
    req.add_header("Accept", "application/vnd.github+json")
    req.add_header("User-Agent", "NanoExplorer-make-package")
    if data is not None:
        req.add_header("Content-Type", content_type)

    try:
        with urllib.request.urlopen(req, timeout=120) as resp:
            text = resp.read().decode() or "{}"
            return resp.status, json.loads(text) if text.strip().startswith(("{", "[")) else None
    except urllib.error.HTTPError as e:
        text = e.read().decode() or "{}"
        try:
            parsed = json.loads(text)
        except ValueError:
            parsed = {"message": text[:200]}
        return e.code, parsed
    except Exception as ex:                      # 网络断开、DNS 失败等
        return 0, {"message": str(ex)}


def make_release(tag):
    """在 GitHub 上建/更新这一版的 Release，并把 .7z 与 -win64.zip 作为附件挂上去。

    这样"下载哪个版本"在网页上直接可点，不用去翻 dist/ 的历史目录。
    没有凭据或网络失败都只打印原因，不影响已经打好的包。
    """
    token = gh_token()
    if not token:
        print("上传：没有 GitHub 凭据（~/.gh_token 或 GH_TOKEN），跳过 Release")
        return

    repo = "/repos/%s/%s" % (OWNER, REPO)

    st, rel = github("GET", repo + "/releases/tags/" + tag, token=token)
    if st == 404:
        body = {
            "tag_name": tag,
            "name": "NanoExplorer " + VERSION,
            "body": "本版变更见 README 的「更新记录」：\n"
                    "https://github.com/%s/%s/blob/main/README.md\n\n"
                    "下载 NanoExplorer-%s-Setup.exe 后双击安装最省事（默认装到 %%LOCALAPPDATA%%\\Programs\\NanoExplorer，"
                    "不需要管理员权限，配置与日志保存在安装目录里）；也可以下载 zip / 7z 解压后双击 NanoExplorer.exe 直接运行。"
                    % (OWNER, REPO, VERSION),
            "draft": False,
            "prerelease": False,
        }
        st, rel = github("POST", repo + "/releases", body, token)
        if st not in (200, 201):
            print("上传：创建 Release 失败 %s %s" % (st, (rel or {}).get("message")))
            return
        print("上传：已创建 Release " + tag)
    elif st == 200:
        print("上传：Release %s 已存在，补挂缺失的附件" % tag)
    else:
        print("上传：查询 Release 失败 %s %s" % (st, (rel or {}).get("message")))
        return

    upload_url = rel.get("upload_url", "")
    if not upload_url:
        return
    base = upload_url.split("{")[0]

    st, assets = github("GET", repo + "/releases/" + str(rel["id"]) + "/assets", token=token)
    existing = set()
    if st == 200 and isinstance(assets, list):
        existing = set(a.get("name") for a in assets)

    for pattern, ctype in ((VERSION_SETUP, "application/octet-stream"),
                           (VERSION_ARCHIVE, "application/octet-stream"),
                           (VERSION_ARCHIVE_ZIP, "application/zip")):
        path = os.path.join(DIST, pattern)
        if not os.path.exists(path):
            print("上传：找不到附件 %s，跳过" % pattern)
            continue
        if pattern in existing:
            print("上传：附件 %s 已存在，跳过" % pattern)
            continue

        with open(path, "rb") as f:
            payload = f.read()
        st, res = github("POST", "%s?name=%s" % (base, pattern), token=token,
                         raw=payload, content_type=ctype)
        if st in (200, 201):
            print("上传：已挂附件 %s (%.0f KB)" % (pattern, len(payload) / 1024))
        else:
            print("上传：附件 %s 失败 %s %s" % (pattern, st, (res or {}).get("message")))

    print("上传：完成 → https://github.com/%s/%s/releases/tag/%s" % (OWNER, REPO, tag))


main()
