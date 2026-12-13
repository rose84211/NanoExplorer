@echo off
setlocal
title NanoExplorer 0.9.13 安装

rem 全盘实时搜索需要管理员权限：读 NTFS 变更日志、创建开机启动/免 UAC 启动的计划任务都要提权。
rem 安装只需授权这一次，之后启动不再弹 UAC（任务由系统的任务计划服务拉起，直接是管理员令牌）。
net session >nul 2>&1
if errorlevel 1 (
    echo 正在请求管理员权限 ...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b 0
)

set "SRC=%~dp0"
set "DEST=%LOCALAPPDATA%\Programs\NanoExplorer"

echo ==================================================
echo    NanoExplorer 0.9.13  安装程序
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

echo [3/5] 复制文件到 %DEST%
if not exist "%DEST%" mkdir "%DEST%"
copy /y "%SRC%NanoExplorer.exe" "%DEST%\" >nul
if errorlevel 1 goto copyfail
copy /y "%SRC%NanoExplorer.exe.config" "%DEST%\" >nul
echo        完成
echo.

echo [4/5] 注册"双击文件夹用 NanoExplorer 打开"与免 UAC 启动任务
start "" /wait "%DEST%\NanoExplorer.exe" /register
echo        完成：以后启动不再弹 UAC
echo.

echo [5/5] 创建桌面与开始菜单快捷方式
powershell -NoProfile -ExecutionPolicy Bypass -Command "$exe=Join-Path $env:LOCALAPPDATA 'Programs\NanoExplorer\NanoExplorer.exe'; $ws=New-Object -ComObject WScript.Shell; foreach($p in @([Environment]::GetFolderPath('Desktop'),[Environment]::GetFolderPath('Programs'))){ $l=$ws.CreateShortcut((Join-Path $p 'NanoExplorer.lnk')); $l.TargetPath=$exe; $l.WorkingDirectory=(Split-Path $exe); $l.IconLocation=$exe; $l.Save() }"
echo        完成
echo.

set "AUTO="
set /p "AUTO=要随 Windows 开机启动吗（计划任务，登录即管理员，不弹 UAC）？输入 Y 开启，直接回车跳过："
if /i "%AUTO%"=="Y" (
    start "" /wait "%DEST%\NanoExplorer.exe" /autostart
    echo        已设置开机启动
)

echo.
echo 安装完成，正在启动 NanoExplorer ...
start "" "%DEST%\NanoExplorer.exe"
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
