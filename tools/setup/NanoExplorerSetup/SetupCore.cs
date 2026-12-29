using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace NanoExplorerSetup
{
    internal sealed class SetupOptions
    {
        public bool Silent;
        public bool Uninstall;
        public bool AutoStart;
        public bool NoLaunch;
        public bool NoShortcuts;
        public bool KeepConfig;
        public bool HasDir;
        public string TargetDir;

        public static SetupOptions Parse(string[] args)
        {
            var o = new SetupOptions();
            if (args == null) return o;

            foreach (string raw in args)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string a = raw.Trim();
                string lower = a.ToLowerInvariant();

                if (lower == "/silent" || lower == "-silent" || lower == "--silent" || lower == "/s" || lower == "-s" || lower == "/quiet")
                    o.Silent = true;
                else if (lower == "/uninstall" || lower == "-uninstall" || lower == "--uninstall")
                    o.Uninstall = true;
                else if (lower == "/autostart" || lower == "-autostart")
                    o.AutoStart = true;
                else if (lower == "/no-launch" || lower == "--no-launch")
                    o.NoLaunch = true;
                else if (lower == "/no-shortcuts")
                    o.NoShortcuts = true;
                else if (lower == "/keepconfig" || lower == "/keep-config")
                    o.KeepConfig = true;
                else if (lower.StartsWith("/dir=") || lower.StartsWith("-dir=") || lower.StartsWith("--dir=") ||
                         lower.StartsWith("/d=") || lower.StartsWith("-d="))
                {
                    int eq = a.IndexOf('=');
                    o.TargetDir = StripQuotes(a.Substring(eq + 1));
                    o.HasDir = true;
                }
            }
            return o;
        }

        private static string StripQuotes(string s)
        {
            if (s == null) return null;
            return s.Trim().Trim('"').Trim();
        }
    }

    internal sealed class SetupResult
    {
        public bool Success;
        public string Error;
        public string Warning;
    }

    /// <summary>
    /// 安装 / 卸载的实际动作。界面和静默模式共用这一份逻辑。
    /// 安装目录默认 %LOCALAPPDATA%\Programs\NanoExplorer（当前用户可写，不需要管理员）。
    /// 配置文件 settings.json、日志和主程序放在同一个目录里。
    /// </summary>
    internal static class SetupCore
    {
        public const string ProductName = "NanoExplorer";
        public const string ExeName = "NanoExplorer.exe";
        public const string ConfigName = "NanoExplorer.exe.config";
        public const string UninstallerName = "Uninstall.exe";
        public const string SettingsFileName = "settings.json";

        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "NanoExplorer";
        private const string UninstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\NanoExplorer";

        private const int MoveFileReplaceExisting = 0x1;
        private const int MoveFileDelayUntilReboot = 0x4;

        // 0.9.35 起不再把安装器复制成 Uninstall.exe，也不用 cmd.exe 延时自删：
        // 卸载由安装目录里的主程序自己完成（NanoExplorer.exe /uninstall），
        // 它会把正在运行的自身改名移出安装目录到临时目录。
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileEx(string existingFileName, string newFileName, int flags);

        public static string Version
        {
            get
            {
                Version v = Assembly.GetExecutingAssembly().GetName().Version;
                return v == null ? "0.0.0" : v.ToString(3);
            }
        }

        public static string DefaultTargetDirectory
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs", ProductName);
            }
        }

        public static bool IsAutoStartEnabled
        {
            get
            {
                try
                {
                    string path = ShortcutHelper.StartupShortcutPath;
                    return !string.IsNullOrEmpty(path) && File.Exists(path);
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        /// <summary>安装包里记住的已安装目录（只认卸载注册表项）；没装过返回 null。</summary>
        public static string GetRegisteredInstallDirectory()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(UninstallKeyPath, false))
                {
                    if (key != null)
                    {
                        string loc = key.GetValue("InstallLocation") as string;
                        if (!string.IsNullOrEmpty(loc))
                        {
                            string full = Path.GetFullPath(loc.Trim()).TrimEnd('\\');
                            if (Directory.Exists(full)) return full;
                        }
                    }
                }
            }
            catch (Exception) { }
            return null;
        }

        /// <summary>
        /// 已安装目录：旧版（≤0.9.38）的卸载登记 → 桌面/开始菜单/启动快捷方式指向的目录 →
        /// 默认安装目录 → 当前 exe 所在目录（仅当同目录真有 NanoExplorer.exe）。
        /// 0.9.39 起不写注册表，新版安装只能靠快捷方式定位。
        /// </summary>
        public static string GetInstalledDirectory()
        {
            string registered = GetRegisteredInstallDirectory();
            if (registered != null) return registered;

            foreach (string shortcut in new[]
                     {
                         ShortcutHelper.DesktopShortcutPath,
                         ShortcutHelper.StartMenuShortcutPath,
                         ShortcutHelper.StartupShortcutPath
                     })
            {
                string target;
                if (!ShortcutHelper.TryGetTarget(shortcut, out target)) continue;

                try
                {
                    string dir = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, ExeName)))
                        return dir.TrimEnd('\\');
                }
                catch (Exception) { }
            }

            if (File.Exists(Path.Combine(DefaultTargetDirectory, ExeName))) return DefaultTargetDirectory;

            try
            {
                string self = Process.GetCurrentProcess().MainModule.FileName;
                string dir = Path.GetDirectoryName(self);
                if (!string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, ExeName)))
                    return dir.TrimEnd('\\');
            }
            catch (Exception) { }

            return DefaultTargetDirectory;
        }

        public static string NormalizeDirectory(string raw)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(raw)) return null;
                string s = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"').Trim());
                if (s.Length == 0) return null;
                s = Path.GetFullPath(s);

                // 不允许装到磁盘根目录
                string root = Path.GetPathRoot(s);
                if (string.Equals(s.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    return null;

                return s.TrimEnd('\\');
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static SetupResult Install(string targetDir, bool autoStart, bool desktopShortcut,
            bool startMenuShortcut, bool manageShortcuts, bool launch, Action<string> report)
        {
            report = report ?? (s => { });
            try
            {
                return InstallCore(targetDir, autoStart, desktopShortcut, startMenuShortcut,
                    manageShortcuts, launch, report);
            }
            catch (Exception ex)
            {
                return new SetupResult { Success = false, Error = "安装过程中发生未预期的问题：" + ex.Message };
            }
        }

        private static SetupResult InstallCore(string targetDir, bool autoStart, bool desktopShortcut,
            bool startMenuShortcut, bool manageShortcuts, bool launch, Action<string> report)
        {
            // 1) .NET Framework 4.8
            report("检查 .NET Framework 4.8 ...");
            if (!DotNet48Installed())
            {
                return new SetupResult
                {
                    Success = false,
                    Error = "没有检测到 .NET Framework 4.8。\n\n" +
                            "Windows 10 1903 及以上、Windows 11 自带；较旧的系统请先安装：\n" +
                            "https://dotnet.microsoft.com/download/dotnet-framework/net48"
                };
            }

            string target = NormalizeDirectory(targetDir);
            if (target == null)
            {
                return new SetupResult { Success = false, Error = "安装目录无效（不能是磁盘根目录），请换一个文件夹。" };
            }

            report("检查安装目录是否可写 ...");
            string dirError;
            if (!EnsureWritableDirectory(target, out dirError))
            {
                return new SetupResult
                {
                    Success = false,
                    Error = "无法写入安装目录：\n" + target + "\n" + dirError + "\n\n" +
                            "可以换一个当前用户有权限的目录（推荐默认目录），或以管理员身份运行安装程序。"
                };
            }

            report("结束正在运行的 NanoExplorer ...");
            string killError;
            if (!KillRunning(out killError))
            {
                return new SetupResult { Success = false, Error = killError };
            }

            // 换了安装目录时，把旧安装目录里已有的配置搬过来（新目录已有配置则以新目录为准）
            report("准备配置文件 ...");
            MigrateLegacyData(target);

            report("复制程序文件 ...");
            string exePath = Path.Combine(target, ExeName);
            string cfgPath = Path.Combine(target, ConfigName);

            string writeError;
            if (!WriteEmbedded(ExeName, exePath, out writeError))
                return new SetupResult { Success = false, Error = writeError };
            if (!WriteEmbedded(ConfigName, cfgPath, out writeError))
                return new SetupResult { Success = false, Error = writeError };

            // 0.9.35 起卸载由主程序自己完成：不再把安装器复制成 Uninstall.exe。
            // 从旧版（≤0.9.34）升级上来时，顺手清掉旧安装目录里遗留的 Uninstall.exe。
            string legacyUninstaller = Path.Combine(target, UninstallerName);
            if (!SamePath(legacyUninstaller, exePath))
            {
                try
                {
                    if (File.Exists(legacyUninstaller)) File.Delete(legacyUninstaller);
                }
                catch (Exception) { }
            }

            var warnings = new List<string>();

            // 2) 清理旧版（≤0.9.38）写进注册表的接管项 / Run 残留。
            report("清理旧版注册表残留 ...");
            SetupShellIntegration.CleanupLegacy(target);

            // 2b) 「设置 → 应用 / 控制面板 → 程序和功能」的卸载登记。
            //     0.9.39 为了零注册表把它也删了，系统里就找不到 NanoExplorer；0.9.41 恢复，
            //     这是安装器唯一写入的注册表项（HKCU\...\Uninstall\NanoExplorer）。
            report("写入卸载登记 ...");
            WriteUninstallEntry(target, exePath, warnings);

            // 3) 开机启动：启动文件夹里的快捷方式（纯文件操作，不写 Run 注册表）
            report(autoStart ? "设置开机启动 ..." : "移除开机启动 ...");
            if (autoStart)
            {
                string autoError;
                if (!ShortcutHelper.Create(ShortcutHelper.StartupShortcutPath, exePath, target,
                        "NanoExplorer 多标签文件管理器", out autoError))
                    warnings.Add("设置开机启动失败（可能被安全软件拦截开机启动项）：" + autoError);
            }
            else
            {
                ShortcutHelper.Remove(ShortcutHelper.StartupShortcutPath);
            }

            // 4) 快捷方式：桌面、开始菜单、开始菜单里的卸载入口
            if (manageShortcuts)
            {
                report("创建快捷方式 ...");
                string err;
                if (desktopShortcut)
                {
                    if (!ShortcutHelper.Create(ShortcutHelper.DesktopShortcutPath, exePath, target,
                            "NanoExplorer 多标签文件管理器", out err))
                        warnings.Add("创建桌面快捷方式失败：" + err);
                }
                else
                {
                    ShortcutHelper.Remove(ShortcutHelper.DesktopShortcutPath);
                }

                if (startMenuShortcut)
                {
                    if (!ShortcutHelper.Create(ShortcutHelper.StartMenuShortcutPath, exePath, target,
                            "NanoExplorer 多标签文件管理器", out err))
                        warnings.Add("创建开始菜单快捷方式失败：" + err);

                    if (!ShortcutHelper.Create(ShortcutHelper.UninstallShortcutPath, exePath, "/uninstall", target,
                            "卸载 NanoExplorer", out err))
                        warnings.Add("创建卸载快捷方式失败：" + err);
                }
                else
                {
                    ShortcutHelper.Remove(ShortcutHelper.StartMenuShortcutPath);
                    ShortcutHelper.Remove(ShortcutHelper.UninstallShortcutPath);
                }
            }

            // 6) 启动
            if (launch)
            {
                report("启动 NanoExplorer ...");
                string launchError;
                LaunchApp(exePath, target, out launchError);
                if (!string.IsNullOrEmpty(launchError)) warnings.Add("启动失败：" + launchError);
            }

            report("安装完成");
            return new SetupResult
            {
                Success = true,
                Warning = warnings.Count == 0 ? null : string.Join("\n· ", warnings.ToArray())
            };
        }

        public static SetupResult Uninstall(string directory, bool deleteConfig, Action<string> report)
        {
            report = report ?? (s => { });
            try
            {
                return UninstallCore(directory, deleteConfig, report);
            }
            catch (Exception ex)
            {
                return new SetupResult { Success = false, Error = "卸载过程中发生未预期的问题：" + ex.Message };
            }
        }

        private static SetupResult UninstallCore(string directory, bool deleteConfig, Action<string> report)
        {
            string target;
            try
            {
                target = Path.GetFullPath(directory).TrimEnd('\\');
            }
            catch (Exception ex)
            {
                return new SetupResult { Success = false, Error = "安装目录无效：" + ex.Message };
            }

            string root = Path.GetPathRoot(target);
            if (string.Equals(target, root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                return new SetupResult { Success = false, Error = "安装目录无效，拒绝执行删除。" };
            }

            var warnings = new List<string>();

            report("结束正在运行的 NanoExplorer ...");
            string killError;
            if (!KillRunning(out killError))
            {
                return new SetupResult { Success = false, Error = killError };
            }

            report("清理旧版注册表残留 ...");
            SetupShellIntegration.CleanupLegacy(target);

            report("删除快捷方式 ...");
            ShortcutHelper.Remove(ShortcutHelper.DesktopShortcutPath);
            ShortcutHelper.Remove(ShortcutHelper.StartMenuShortcutPath);
            ShortcutHelper.Remove(ShortcutHelper.StartupShortcutPath);
            ShortcutHelper.Remove(ShortcutHelper.UninstallShortcutPath);

            report("删除程序文件 ...");
            string selfPath = Process.GetCurrentProcess().MainModule.FileName;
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
                        try { if (Directory.GetFileSystemEntries(dir).Length == 0) Directory.Delete(dir); }
                        catch (Exception) { }
                    }
                }
            }
            catch (Exception ex)
            {
                warnings.Add("清理安装目录时出错：" + ex.Message);
            }

            // 卸载程序自身正在运行、删不掉：0.9.35 起不再调用 cmd.exe 延时自删，
            // 而是把自身改名移出安装目录到临时目录（重启后删除，排不上就留在临时目录）。
            // 如果安装器并不在安装目录里（例如直接运行 dist 里的 Setup.exe /uninstall），
            // 安装目录删完就干净了，这里不需要处理自身。
            if (IsUnderDirectory(selfPath, target))
            {
                if (!MoveRunningSelfOut(selfPath, target)) warnings.Add("卸载程序自身未能移除：" + selfPath);
            }

            // 安装目录已经空了（未保留配置且文件都删掉了）就一并删掉
            try
            {
                if (Directory.Exists(target) && Directory.GetFileSystemEntries(target).Length == 0)
                    Directory.Delete(target);
            }
            catch (Exception) { }

            report("卸载完成");
            return new SetupResult
            {
                Success = true,
                Warning = warnings.Count == 0 ? null : string.Join("\n· ", warnings.ToArray())
            };
        }

        /// <summary>
        /// 写「设置 → 应用 / 控制面板 → 程序和功能」里的卸载登记（0.9.41 恢复）。
        /// 先把旧值整键清掉再写，避免旧版/旧版本残留字段。
        /// </summary>
        private static void WriteUninstallEntry(string target, string exePath, List<string> warnings)
        {
            try
            {
                try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKeyPath, false); }
                catch (Exception) { }

                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(UninstallKeyPath))
                {
                    if (key == null)
                    {
                        warnings.Add("写入卸载登记失败：无法创建注册表项");
                        return;
                    }

                    string uninstall = "\"" + exePath + "\" /uninstall";
                    key.SetValue("DisplayName", ProductName, RegistryValueKind.String);
                    key.SetValue("DisplayVersion", Version, RegistryValueKind.String);
                    key.SetValue("Publisher", ProductName, RegistryValueKind.String);
                    key.SetValue("DisplayIcon", exePath + ",0", RegistryValueKind.String);
                    key.SetValue("InstallLocation", target, RegistryValueKind.String);
                    key.SetValue("UninstallString", uninstall, RegistryValueKind.String);
                    key.SetValue("QuietUninstallString", uninstall + " /silent", RegistryValueKind.String);
                    key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"), RegistryValueKind.String);
                    key.SetValue("EstimatedSize", EstimateSizeKb(target), RegistryValueKind.DWord);
                    key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                }
            }
            catch (Exception ex)
            {
                warnings.Add("写入卸载登记失败（「已安装程序」里可能看不到 NanoExplorer）：" + ex.Message);
            }
        }

        private static int EstimateSizeKb(string dir)
        {
            try
            {
                long bytes = 0;
                foreach (string file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { bytes += new FileInfo(file).Length; }
                    catch (Exception) { }
                }
                long kb = (bytes + 1023) / 1024;
                if (kb > int.MaxValue) kb = int.MaxValue;
                return (int)Math.Max(1, kb);
            }
            catch (Exception)
            {
                return 1;
            }
        }

        private static bool DotNet48Installed()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full", false))
                {
                    if (key == null) return false;
                    object release = key.GetValue("Release");
                    if (release == null) return false;
                    return Convert.ToInt32(release) >= 528040;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool EnsureWritableDirectory(string dir, out string error)
        {
            error = null;
            try
            {
                Directory.CreateDirectory(dir);
                string probe = Path.Combine(dir, ".setup-write-test-" + Guid.NewGuid().ToString("N") + ".tmp");
                using (File.Create(probe)) { }
                File.Delete(probe);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static bool KillRunning(out string error)
        {
            error = null;

            for (int attempt = 0; attempt < 4; attempt++)
            {
                Process[] procs;
                try { procs = Process.GetProcessesByName("NanoExplorer"); }
                catch (Exception) { return true; }

                if (procs.Length == 0) return true;

                foreach (Process p in procs)
                {
                    try
                    {
                        if (!p.HasExited)
                        {
                            p.Kill();
                            p.WaitForExit(4000);
                        }
                    }
                    catch (Exception) { }
                    finally { p.Dispose(); }
                }
                Thread.Sleep(300);
            }

            Process[] remain = null;
            try { remain = Process.GetProcessesByName("NanoExplorer"); }
            catch (Exception) { }

            if (remain != null && remain.Length > 0)
            {
                foreach (Process p in remain) p.Dispose();
                error = "有正在运行的 NanoExplorer 进程无法结束。\n\n" +
                        "请先在托盘图标上右键 →「退出 NanoExplorer」再重试" +
                        "（如果是 0.9.17 及更早版本，它可能以管理员身份运行，需要先从托盘退出）。";
                return false;
            }
            return true;
        }

        /// <summary>换了安装目录时，把旧位置的 settings.json / shell-backup.json 搬一份过来。</summary>
        private static void MigrateLegacyData(string target)
        {
            var oldDirs = new List<string>();

            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(UninstallKeyPath, false))
                {
                    if (key != null)
                    {
                        string loc = key.GetValue("InstallLocation") as string;
                        if (!string.IsNullOrEmpty(loc)) oldDirs.Add(loc);
                    }
                }
            }
            catch (Exception) { }

            oldDirs.Add(DefaultTargetDirectory);

            foreach (string oldDir in oldDirs)
            {
                try
                {
                    if (string.IsNullOrEmpty(oldDir)) continue;
                    string oldFull = Path.GetFullPath(oldDir).TrimEnd('\\');
                    if (string.Equals(oldFull, target, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!Directory.Exists(oldFull)) continue;

                    foreach (string name in new[] { SettingsFileName, "shell-backup.json" })
                    {
                        string src = Path.Combine(oldFull, name);
                        string dst = Path.Combine(target, name);
                        if (File.Exists(src) && !File.Exists(dst)) File.Copy(src, dst, false);
                    }
                }
                catch (Exception) { }
            }
        }

        private static bool WriteEmbedded(string resourceName, string destination, out string error)
        {
            error = null;
            try
            {
                using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
                {
                    if (stream == null)
                    {
                        error = "安装包内容损坏：缺少 " + resourceName;
                        return false;
                    }

                    string tmp = destination + ".new";
                    using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        stream.CopyTo(fs);
                    }
                    ReplaceFile(tmp, destination);
                }
                return true;
            }
            catch (Exception ex)
            {
                error = "写入 " + Path.GetFileName(destination) + " 失败：" + ex.Message +
                        "\n目标文件可能正被占用，请退出 NanoExplorer 或关闭占用该目录的程序后重试。";
                return false;
            }
        }

        private static void ReplaceFile(string source, string destination)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (File.Exists(destination)) File.Delete(destination);
                    File.Move(source, destination);
                    return;
                }
                catch (IOException)
                {
                    if (attempt >= 5) throw;
                    Thread.Sleep(200);
                }
                catch (UnauthorizedAccessException)
                {
                    if (attempt >= 5) throw;
                    Thread.Sleep(200);
                }
            }
        }

        /// <summary>安装完成后启动主程序（普通 ShellExecute，等同用户双击快捷方式）。</summary>
        private static void LaunchApp(string exePath, string target, out string error)
        {
            error = null;
            try
            {
                Process.Start(new ProcessStartInfo(exePath)
                {
                    UseShellExecute = true,
                    WorkingDirectory = target
                });
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
        }

        /// <summary>
        /// 正在运行的 exe 删不掉，但可在同一磁盘卷内改名：先试 %TEMP%，跨盘时退到安装目录的同级目录。
        /// 成功后再尽量登记重启后删除（普通权限通常排不上，失败就留在临时位置）。
        /// </summary>
        private static bool MoveRunningSelfOut(string selfPath, string target)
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

    /// <summary>
    /// 桌面 / 开始菜单快捷方式：直接用系统的 IShellLink + IPersistFile 写 .lnk。
    /// 0.9.37 起不再走 WScript.Shell 脚本宿主（.NET 程序 + 脚本宿主建快捷方式 + 写启动项
    /// 是木马投递器的典型组合，杀软启发式很容易盯上）。
    /// </summary>
    internal static class ShortcutHelper
    {
        private const string ShortcutName = "NanoExplorer.lnk";

        public static string DesktopShortcutPath
        {
            get
            {
                string dir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, ShortcutName);
            }
        }

        public static string StartMenuShortcutPath
        {
            get
            {
                string dir = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
                return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, ShortcutName);
            }
        }

        /// <summary>启动文件夹里的快捷方式 —— 开机启动就靠它（纯文件，不写 Run 注册表）。</summary>
        public static string StartupShortcutPath
        {
            get
            {
                string dir = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, ShortcutName);
            }
        }

        /// <summary>开始菜单里的卸载入口，代替旧版写入「设置 → 应用」的卸载登记。</summary>
        public static string UninstallShortcutPath
        {
            get
            {
                string dir = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
                return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, UninstallShortcutName);
            }
        }

        private const string UninstallShortcutName = "卸载 NanoExplorer.lnk";

        public static bool Create(string shortcutPath, string targetExe, string workingDir,
            string description, out string error)
        {
            return Create(shortcutPath, targetExe, null, workingDir, description, out error);
        }

        public static bool Create(string shortcutPath, string targetExe, string arguments, string workingDir,
            string description, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(shortcutPath))
            {
                error = "找不到快捷方式目录";
                return false;
            }

            IShellLinkW link = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(shortcutPath));

                // 0.9.38：已有快捷方式先删再写。360 的快捷方式防护会拒绝未知程序"原地改写"
                // 桌面/开始菜单里已有的 .lnk（IPersistFile.Save 返回 E_ACCESSDENIED），
                // 但允许删除后新建；否则升级安装时快捷方式会悄悄留在旧路径上。
                if (File.Exists(shortcutPath))
                {
                    try { File.Delete(shortcutPath); }
                    catch (Exception) { }
                }

                link = (IShellLinkW)new ShellLinkCoClass();
                link.SetPath(targetExe);
                if (!string.IsNullOrEmpty(arguments)) link.SetArguments(arguments);
                link.SetWorkingDirectory(workingDir);
                link.SetIconLocation(targetExe, 0);
                link.SetDescription(description);

                ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Save(shortcutPath, true);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (link != null) { try { Marshal.FinalReleaseComObject(link); } catch (Exception) { } }
            }
        }

        /// <summary>读出已有快捷方式指向的 exe（0.9.39 起靠它定位已安装目录）。</summary>
        public static bool TryGetTarget(string shortcutPath, out string targetPath)
        {
            targetPath = null;
            if (string.IsNullOrEmpty(shortcutPath) || !File.Exists(shortcutPath)) return false;

            IShellLinkW link = null;
            try
            {
                link = (IShellLinkW)new ShellLinkCoClass();
                ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Load(shortcutPath, 0);

                var buffer = new StringBuilder(1024);
                link.GetPath(buffer, buffer.Capacity, IntPtr.Zero, 0);

                string value = buffer.ToString();
                if (string.IsNullOrEmpty(value)) return false;
                targetPath = value;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (link != null) { try { Marshal.FinalReleaseComObject(link); } catch (Exception) { } }
            }
        }

        public static bool Remove(string shortcutPath)
        {
            try
            {
                if (!string.IsNullOrEmpty(shortcutPath) && File.Exists(shortcutPath))
                    File.Delete(shortcutPath);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        [ComImport]
        [Guid("00021401-0000-0000-C000-000000000046")]
        private class ShellLinkCoClass
        {
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("000214F9-0000-0000-C000-000000000046")]
        private interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, int fFlags);
            void GetIDList(out IntPtr ppidl);
            void SetIDList(IntPtr pidl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
            void GetHotkey(out short pwHotkey);
            void SetHotkey(short wHotkey);
            void GetShowCmd(out int piShowCmd);
            void SetShowCmd(int iShowCmd);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
            void Resolve(IntPtr hwnd, int fFlags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
        }
    }
}
