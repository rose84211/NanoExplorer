using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using Microsoft.Win32;

namespace NanoExplorer.Services
{
    /// <summary>
    /// 卸载（由主程序自己执行：NanoExplorer.exe /uninstall）。
    ///
    /// 0.9.35 起不再把安装器自身复制成 Uninstall.exe，也不再用 cmd.exe 延时自删：
    /// 系统「设置 → 应用」里的卸载项直接调用安装目录里的 NanoExplorer.exe /uninstall，
    /// 删完其他文件后把正在运行的自身改名移到临时目录（重启后删除，删不掉就留在 %TEMP%）。
    /// </summary>
    internal static class UninstallService
    {
        private const string SettingsFileName = "settings.json";
        private const string UninstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\NanoExplorer";

        private const int MoveFileReplaceExisting = 0x1;
        private const int MoveFileDelayUntilReboot = 0x4;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileEx(string existingFileName, string newFileName, int flags);

        /// <summary>返回进程退出码：0 表示卸载流程已执行完（可能带警告），非 0 表示未执行。</summary>
        public static int Run(bool silent, bool keepConfig)
        {
            string selfPath;
            try
            {
                selfPath = Process.GetCurrentProcess().MainModule.FileName;
            }
            catch (Exception)
            {
                selfPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "NanoExplorer.exe");
            }

            string target;
            try
            {
                target = Path.GetFullPath(Path.GetDirectoryName(selfPath) ?? string.Empty).TrimEnd('\\');
            }
            catch (Exception ex)
            {
                return Fail(silent, "安装目录无效：" + ex.Message);
            }

            if (string.IsNullOrEmpty(target))
                return Fail(silent, "无法确定安装目录。");

            string root = Path.GetPathRoot(target);
            if (string.Equals(target, (root ?? string.Empty).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                return Fail(silent, "安装目录无效，拒绝执行删除。");

            bool deleteConfig = !keepConfig;

            if (!silent)
            {
                MessageBoxResult answer = MessageBox.Show(
                    "确定要卸载 NanoExplorer 吗？\n\n" +
                    "「是」：卸载程序，保留配置文件（settings.json）\n" +
                    "「否」：卸载程序，并删除全部配置\n" +
                    "「取消」：不卸载\n\n" +
                    "安装目录：" + target,
                    "卸载 NanoExplorer",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question);
                if (answer == MessageBoxResult.Cancel || answer == MessageBoxResult.None) return 0;
                deleteConfig = answer == MessageBoxResult.No;
            }

            var warnings = new List<string>();

            KillOtherInstances(warnings);

            // 1) 还原系统打开方式，并移除开机启动项与旧版计划任务
            try
            {
                string message;
                if (!ShellIntegration.Uninstall(out message) && !string.IsNullOrEmpty(message))
                    warnings.Add(message);
                ShellIntegration.SetAutoStart(false);
                ShellIntegration.RemoveLegacyElevationTasks();
            }
            catch (Exception ex)
            {
                warnings.Add("还原系统默认打开方式失败：" + ex.Message);
            }

            // 2) 快捷方式
            RemoveShortcut(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), warnings);
            RemoveShortcut(Environment.GetFolderPath(Environment.SpecialFolder.Programs), warnings);

            // 3) 卸载登记
            try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKeyPath, false); }
            catch (Exception) { }

            // 4) 程序文件与安装目录里的配置 / 日志
            string settingsPath = Path.Combine(target, SettingsFileName);
            try
            {
                if (Directory.Exists(target))
                {
                    foreach (string file in Directory.GetFiles(target, "*", SearchOption.AllDirectories))
                    {
                        if (SamePath(file, selfPath)) continue;
                        if (!deleteConfig && SamePath(file, settingsPath)) continue;
                        try { File.Delete(file); }
                        catch (Exception ex) { warnings.Add("无法删除 " + Path.GetFileName(file) + "：" + ex.Message); }
                    }

                    foreach (string dir in Directory.GetDirectories(target, "*", SearchOption.AllDirectories))
                    {
                        try
                        {
                            if (Directory.GetFileSystemEntries(dir).Length == 0) Directory.Delete(dir);
                        }
                        catch (Exception) { }
                    }
                }
            }
            catch (Exception ex)
            {
                warnings.Add("清理安装目录时出错：" + ex.Message);
            }

            // 5) 自身：改名移出安装目录到临时目录，安装目录才能整个删掉；
            //    顺带请求重启后删除（普通权限下可能排不上，失败就留在 %TEMP% 由系统清理）。
            if (IsUnderDirectory(selfPath, target))
            {
                if (!MoveSelfOut(selfPath, target)) warnings.Add("程序文件未能移除：" + selfPath);
            }

            // 6) 安装目录已空（未保留配置且文件都删掉了）就一并删除
            try
            {
                if (Directory.Exists(target) && Directory.GetFileSystemEntries(target).Length == 0)
                    Directory.Delete(target);
            }
            catch (Exception) { }

            if (!silent)
            {
                string message = "NanoExplorer 已卸载。";
                if (warnings.Count > 0)
                    message += "\n\n以下步骤未完全成功：\n· " + string.Join("\n· ", warnings.ToArray());
                MessageBox.Show(message, "卸载 NanoExplorer", MessageBoxButton.OK,
                    warnings.Count == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }

            return 0;
        }

        /// <summary>
        /// 正在运行的 exe 删不掉（映像被占用），但可以在同一磁盘卷内改名。
        /// 优先移到 %TEMP%，跨盘时（程序装在 D:、临时目录在 C:）退到安装目录的同级目录；
        /// 成功后再尝试登记"重启后删除"（普通权限通常会失败，失败就留在临时位置等系统清理）。
        /// </summary>
        private static bool MoveSelfOut(string selfPath, string target)
        {
            // 不带 .exe 后缀：只是个等系统清理的占位文件，也少一个"把 exe 改名藏进临时目录"的杀软特征。
            string name = "NanoExplorer-uninstall-" + Guid.NewGuid().ToString("N") + ".tmp";
            string parent = Path.GetDirectoryName(target);
            string[] candidates =
            {
                Path.Combine(Path.GetTempPath(), name),
                string.IsNullOrEmpty(parent) ? null : Path.Combine(parent, name)
            };

            foreach (string candidate in candidates)
            {
                if (string.IsNullOrEmpty(candidate)) continue;
                try
                {
                    if (MoveFileEx(selfPath, candidate, MoveFileReplaceExisting))
                    {
                        MoveFileEx(candidate, null, MoveFileDelayUntilReboot);
                        return true;
                    }
                }
                catch (Exception) { }
            }

            try
            {
                File.Delete(selfPath);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static int Fail(bool silent, string message)
        {
            if (!silent) MessageBox.Show(message, "卸载 NanoExplorer", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }

        private static void KillOtherInstances(List<string> warnings)
        {
            int selfPid = Process.GetCurrentProcess().Id;

            for (int attempt = 0; attempt < 4; attempt++)
            {
                Process[] procs;
                try { procs = Process.GetProcessesByName("NanoExplorer"); }
                catch (Exception) { return; }

                bool anyOther = false;
                foreach (Process p in procs)
                {
                    try
                    {
                        if (p.Id == selfPid) continue;
                        anyOther = true;
                        if (!p.HasExited)
                        {
                            p.Kill();
                            p.WaitForExit(4000);
                        }
                    }
                    catch (Exception) { }
                    finally { p.Dispose(); }
                }

                if (!anyOther) return;
                Thread.Sleep(300);
            }

            warnings.Add("仍有正在运行的 NanoExplorer 无法结束，部分文件可能删不掉，请退出后重试或重启后再删");
        }

        private static void RemoveShortcut(string folder, List<string> warnings)
        {
            if (string.IsNullOrEmpty(folder)) return;
            try
            {
                string path = Path.Combine(folder, "NanoExplorer.lnk");
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception ex)
            {
                warnings.Add("无法删除快捷方式：" + ex.Message);
            }
        }

        private static bool IsUnderDirectory(string file, string directory)
        {
            try
            {
                string fullFile = Path.GetFullPath(file).TrimEnd('\\');
                string fullDir = Path.GetFullPath(directory).TrimEnd('\\');
                return fullFile.StartsWith(fullDir + "\\", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool SamePath(string a, string b)
        {
            try
            {
                return string.Equals(
                    Path.GetFullPath(a).TrimEnd('\\'),
                    Path.GetFullPath(b).TrimEnd('\\'),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
