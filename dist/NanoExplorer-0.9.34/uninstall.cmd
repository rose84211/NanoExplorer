@echo off
setlocal
title NanoExplorer 0.9.34 卸载

rem 程序本身以普通用户运行、启动不弹 UAC。这里提权只为两件事：
rem 1) 从 0.9.17 及更早版本升级时，结束那个以管理员运行的旧进程；
rem 2) 删掉旧版本注册的计划任务（NanoExplorer / NanoExplorer.Run）。
net session >nul 2>&1
if errorlevel 1 (
    echo 正在请求管理员权限（仅用于清理旧版本，程序本身不需要）...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b 0
)

set "DEST=%LOCALAPPDATA%\Programs\NanoExplorer"

echo ==================================================
echo    NanoExplorer 卸载程序
echo ==================================================
echo.
echo 将移除：打开方式接管（还原为系统默认）、开机启动项、快捷方式、程序文件，
echo 以及安装目录里的配置与日志（%DEST%）。要保留配置请先备份 settings.json。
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
    echo 手工清理残留的注册表与计划任务 ...
    reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v NanoExplorer /f >nul 2>&1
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
