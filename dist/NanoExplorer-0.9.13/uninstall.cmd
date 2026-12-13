@echo off
setlocal
title NanoExplorer 0.9.13 卸载

rem 全盘实时搜索需要管理员权限：读 NTFS 变更日志、创建开机启动/免 UAC 启动的计划任务都要提权。
rem 安装只需授权这一次，之后启动不再弹 UAC（任务由系统的任务计划服务拉起，直接是管理员令牌）。
net session >nul 2>&1
if errorlevel 1 (
    echo 正在请求管理员权限 ...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b 0
)

set "DEST=%LOCALAPPDATA%\Programs\NanoExplorer"

echo ==================================================
echo    NanoExplorer 卸载程序
echo ==================================================
echo.
echo 将移除：打开方式接管（还原为系统默认）、开机启动计划任务、快捷方式、程序文件。
echo.
set "OK="
set /p "OK=确认卸载？输入 Y 继续："
if /i not "%OK%"=="Y" exit /b 0
echo.

echo 结束正在运行的 NanoExplorer ...
taskkill /IM NanoExplorer.exe /F >nul 2>&1
ping -n 2 127.0.0.1 >nul

if exist "%DEST%\NanoExplorer.exe" (
    echo 还原系统默认打开方式 ...
    start "" /wait "%DEST%\NanoExplorer.exe" /unregister
) else (
    echo 程序文件已不存在，跳过注册还原。
    echo 手工清理残留的计划任务 ...
    schtasks /Delete /TN "NanoExplorer" /F >nul 2>&1
    schtasks /Delete /TN "NanoExplorer.Run" /F >nul 2>&1
)

echo 删除快捷方式 ...
powershell -NoProfile -ExecutionPolicy Bypass -Command "foreach($p in @([Environment]::GetFolderPath('Desktop'),[Environment]::GetFolderPath('Programs'))){ $f=Join-Path $p 'NanoExplorer.lnk'; if(Test-Path $f){ Remove-Item $f -Force } }"

echo 删除程序文件 ...
if exist "%DEST%" rmdir /s /q "%DEST%"

echo.
echo 卸载完成。
pause
