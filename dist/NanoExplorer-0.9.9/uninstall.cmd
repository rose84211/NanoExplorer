@echo off
setlocal
title NanoExplorer 卸载

set "DEST=%LOCALAPPDATA%\Programs\NanoExplorer"

echo ==================================================
echo    NanoExplorer 卸载程序
echo ==================================================
echo.
echo 将移除：打开方式接管（还原为系统默认）、开机启动项、快捷方式、程序文件。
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
)

echo 删除快捷方式 ...
powershell -NoProfile -ExecutionPolicy Bypass -Command "foreach($p in @([Environment]::GetFolderPath('Desktop'),[Environment]::GetFolderPath('Programs'))){ $f=Join-Path $p 'NanoExplorer.lnk'; if(Test-Path $f){ Remove-Item $f -Force } }"

echo 删除程序文件 ...
if exist "%DEST%" rmdir /s /q "%DEST%"

echo.
echo 卸载完成。
pause
