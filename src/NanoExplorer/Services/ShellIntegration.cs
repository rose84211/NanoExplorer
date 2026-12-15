using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using Microsoft.Win32;

namespace NanoExplorer.Services
{
    public enum TakeoverStatus
    {
        /// <summary>未接管（保持系统默认）。</summary>
        NotInstalled,

        /// <summary>已接管，且指向当前正在运行的这个 exe。</summary>
        Active,

        /// <summary>已接管，但注册表里记的还是旧路径（程序被移动/重命名过）。</summary>
        StalePath,

        /// <summary>只接管了一部分目标。</summary>
        Partial
    }

    [DataContract]
    public class ShellBackupEntry
    {
        [DataMember(Name = "key")]
        public string KeyPath { get; set; }

        [DataMember(Name = "existed")]
        public bool KeyExisted { get; set; }

        [DataMember(Name = "valueSet")]
        public bool DefaultValueSet { get; set; }

        [DataMember(Name = "value")]
        public string DefaultValue { get; set; }
    }

    [DataContract]
    public class ShellBackup
    {
        [DataMember(Name = "exe")]
        public string ExePath { get; set; }

        [DataMember(Name = "time")]
        public string CreatedAt { get; set; }

        [DataMember(Name = "entries")]
        public List<ShellBackupEntry> Entries { get; set; }
    }

    /// <summary>
    /// 系统接管：把"双击文件夹 / 双击驱动器 / 双击此电脑"的默认动作换成 NanoExplorer。
    ///
    /// 设计约束（对应需求书 R-04：接管必须可逆）：
    /// 1. 只写 HKCU，不需要管理员权限，也不影响其他用户；
    /// 2. 写入前先把每个键的原始默认值备份成 JSON，还原时按备份逐条恢复；
    /// 3. 只接管文件系统目录、驱动器、此电脑三类目标，不动 Folder 根键，
    ///    避免连带影响回收站、控制面板等虚拟文件夹；
    /// 4. 程序换位置后启动自愈，不会留下"指向不存在 exe"的死键。
    /// </summary>
    public static class ShellIntegration
    {
        /// <summary>我们注册的动词名，同时作为默认动词的取值。</summary>
        public const string VerbName = "NanoExplorerOpen";

        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "NanoExplorer";

        /// <summary>
        /// 老旧版本留下的开机启动计划任务名（≤0.9.17 用 /RL HIGHEST 的 ONLOGON 任务）。
        /// 0.9.18 起开机启动回到 HKCU Run 键，这个名字只剩"检测并清理"的用途。
        /// </summary>
        private const string LogonTaskName = "NanoExplorer";

        /// <summary>0.9.13–0.9.17 的"免 UAC 启动"按需任务名。</summary>
        private const string LegacyElevatedTaskName = "NanoExplorer.Run";

        private const string BackupFileName = "shell-backup.json";
        /// <summary>
        /// 接管的三个落点。刻意不含 Folder 根键：
        /// Directory 覆盖普通文件夹，Drive 覆盖盘符，CLSID 覆盖"此电脑"图标。
        /// </summary>
        private static readonly string[] TargetRoots =
        {
            @"Software\Classes\Directory\shell",
            @"Software\Classes\Drive\shell",
            @"Software\Classes\CLSID\{20D04FE0-3AEA-1069-A2D8-08002B30309D}\shell"
        };

        public static string BackupPath
        {
            get { return Path.Combine(SettingsStore.ConfigDirectory, BackupFileName); }
        }

        public static bool HasBackup
        {
            get
            {
                try { return File.Exists(BackupPath); }
                catch (Exception) { return false; }
            }
        }

        /// <summary>当前正在运行的 exe 完整路径。</summary>
        public static string ExePath
        {
            get
            {
                try
                {
                    var assembly = System.Reflection.Assembly.GetEntryAssembly();
                    string location = assembly == null ? null : assembly.Location;
                    if (!string.IsNullOrEmpty(location)) return Path.GetFullPath(location);
                }
                catch (Exception) { }

                try
                {
                    return Path.GetFullPath(Process.GetCurrentProcess().MainModule.FileName);
                }
                catch (Exception)
                {
                    return null;
                }
            }
        }

        #region 安装 / 还原

        public static bool Install(out string message)
        {
            message = null;

            try
            {
                string exe = ExePath;
                if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
                {
                    message = "找不到程序自身路径，接管已取消。";
                    return false;
                }

                // 备份只在"第一次接管"时生成。已经接管过就复用原备份，
                // 否则会把我们自己的动词当成原始值存下来，还原就还原不回去了。
                ShellBackup backup = LoadBackup();
                if (backup == null)
                {
                    backup = new ShellBackup
                    {
                        ExePath = exe,
                        CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                        Entries = new List<ShellBackupEntry>()
                    };

                    foreach (string root in TargetRoots)
                    {
                        backup.Entries.Add(CaptureEntry(root));
                    }

                    SaveBackup(backup);
                }
                else
                {
                    backup.ExePath = exe;
                    SaveBackup(backup);
                }

                var failures = new List<string>();
                foreach (string root in TargetRoots)
                {
                    try
                    {
                        using (RegistryKey key = OpenRoot(root, true))
                        {
                            if (key == null)
                            {
                                failures.Add(root);
                                continue;
                            }

                            // 默认动词指向我们的动词名
                            key.SetValue(string.Empty, VerbName, RegistryValueKind.String);

                            using (RegistryKey verb = key.CreateSubKey(VerbName))
                            {
                                if (verb == null)
                                {
                                    failures.Add(root);
                                    continue;
                                }

                                verb.SetValue(string.Empty, "在 NanoExplorer 中打开", RegistryValueKind.String);
                                verb.SetValue("Icon", exe + ",0", RegistryValueKind.String);

                                using (RegistryKey command = verb.CreateSubKey("command"))
                                {
                                    if (command == null)
                                    {
                                        failures.Add(root);
                                        continue;
                                    }

                                    // %1 由 Shell 替换成被双击的路径，必须加引号（路径含空格）
                                    command.SetValue(string.Empty, "\"" + exe + "\" \"%1\"", RegistryValueKind.String);
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        failures.Add(root + "（" + ex.Message + "）");
                    }
                }

                if (failures.Count == TargetRoots.Length)
                {
                    message = "接管失败：无法写入注册表。可尝试以当前用户身份重新运行。" +
                              string.Join("；", failures.ToArray());
                    return false;
                }

                if (failures.Count > 0)
                {
                    message = "部分接管失败：" + string.Join("；", failures.ToArray());
                    return false;
                }

                message = "已接管系统文件夹。";
                return true;
            }
            catch (Exception ex)
            {
                message = "接管失败：" + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 还原为系统默认。有备份就按备份恢复原值；没有备份（用户手工删过配置）
        /// 就按"原始默认值通常为空"处理，删掉默认动词即可。
        /// </summary>
        public static bool Uninstall(out string message)
        {
            message = null;

            try
            {
                ShellBackup backup = LoadBackup();
                var failures = new List<string>();

                foreach (string root in TargetRoots)
                {
                    try
                    {
                        ShellBackupEntry entry = backup == null || backup.Entries == null
                            ? null
                            : backup.Entries.Find(e => e != null &&
                                string.Equals(e.KeyPath, root, StringComparison.OrdinalIgnoreCase));

                        using (RegistryKey key = OpenRoot(root, true))
                        {
                            if (key == null) continue;

                            // 1) 删掉我们创建的动词子键
                            try { key.DeleteSubKeyTree(VerbName, false); }
                            catch (Exception) { }

                            // 2) 把默认动词改回去
                            if (entry != null)
                            {
                                if (entry.DefaultValueSet)
                                {
                                    key.SetValue(string.Empty, entry.DefaultValue ?? string.Empty, RegistryValueKind.String);
                                }
                                else
                                {
                                    key.DeleteValue(string.Empty, false);
                                }
                            }
                            else if (string.Equals(
                                Convert.ToString(key.GetValue(string.Empty)), VerbName, StringComparison.OrdinalIgnoreCase))
                            {
                                key.DeleteValue(string.Empty, false);
                            }

                            // 3) 这个键原本不存在、现在也空了，就一并清掉，不留空壳
                            bool empty = key.SubKeyCount == 0 && key.ValueCount == 0;
                            key.Close();

                            if (entry != null && !entry.KeyExisted && empty) DeleteRootIfEmpty(root);
                        }
                    }
                    catch (Exception ex)
                    {
                        failures.Add(root + "（" + ex.Message + "）");
                    }
                }

                if (failures.Count > 0)
                {
                    message = "还原时出现问题：" + string.Join("；", failures.ToArray());
                    return false;
                }

                try { if (File.Exists(BackupPath)) File.Delete(BackupPath); }
                catch (Exception) { }

                message = "已还原系统默认的文件夹打开方式。";
                return true;
            }
            catch (Exception ex)
            {
                message = "还原失败：" + ex.Message;
                return false;
            }
        }

        #endregion

        #region 状态

        public static TakeoverStatus GetStatus()
        {
            string exe = ExePath;
            int active = 0;
            int stale = 0;
            int missing = 0;

            foreach (string root in TargetRoots)
            {
                try
                {
                    using (RegistryKey key = OpenRoot(root, false))
                    {
                        if (key == null)
                        {
                            missing++;
                            continue;
                        }

                        string current = Convert.ToString(key.GetValue(string.Empty));
                        if (!string.Equals(current, VerbName, StringComparison.OrdinalIgnoreCase))
                        {
                            missing++;
                            continue;
                        }

                        string commandExe = ReadCommandExecutable(key);
                        if (!string.IsNullOrEmpty(exe) &&
                            string.Equals(commandExe, exe, StringComparison.OrdinalIgnoreCase))
                        {
                            active++;
                        }
                        else
                        {
                            stale++;
                        }
                    }
                }
                catch (Exception)
                {
                    missing++;
                }
            }

            if (active == 0 && stale == 0) return TakeoverStatus.NotInstalled;
            if (stale > 0) return TakeoverStatus.StalePath;
            if (missing > 0) return TakeoverStatus.Partial;
            return TakeoverStatus.Active;
        }

        public static bool IsInstalled
        {
            get { return GetStatus() != TakeoverStatus.NotInstalled; }
        }

        /// <summary>
        /// 启动自愈：程序被移动到别的目录后，注册表里的路径会失效（双击文件夹报错）。
        /// 只在"确实接管过"的前提下修复，用户手工还原过的不会被擅自恢复。
        /// </summary>
        public static bool EnsureHealthy()
        {
            TakeoverStatus status = GetStatus();

            if (status == TakeoverStatus.Active) return true;

            // 只有存在备份才认为是我们接管过的，避免把用户手工还原的动作覆盖掉。
            if (!HasBackup) return false;

            string message;
            bool ok = Install(out message);
            App.Diag("接管自愈: status=" + status + " ok=" + ok + " " + message);
            return ok;
        }

        #endregion

        #region 开机启动

        public static bool IsAutoStartEnabled
        {
            get
            {
                // 只看 Run 键。0.9.18 起不再用计划任务做开机启动，这里就不必为了
                // 查一个可能根本不存在的任务去起 schtasks 进程（每次开设置菜单都要等）。
                try
                {
                    using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                    {
                        if (key == null) return false;
                        string value = Convert.ToString(key.GetValue(RunValueName));
                        return !string.IsNullOrEmpty(value);
                    }
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        public static bool SetAutoStart(bool enable)
        {
            try
            {
                if (!enable)
                {
                    DeleteRunValue();
                    return true;
                }

                string exe = ExePath;
                if (string.IsNullOrEmpty(exe)) return false;

                // 0.9.18 起程序以普通权限运行，开机启动回到最简单的 HKCU Run 键：
                // 登录时按常规权限起一个进程，不弹 UAC，也不需要计划任务。
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath))
                {
                    if (key == null) return false;
                    key.SetValue(RunValueName, "\"" + exe + "\"", RegistryValueKind.String);
                }
                return true;
            }
            catch (Exception ex)
            {
                App.Diag("设置开机启动失败: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 清掉 ≤0.9.17 留下的两个计划任务：管理员开机启动任务（NanoExplorer）、
        /// 免 UAC 按需启动任务（NanoExplorer.Run）。
        ///
        /// 只在安装 / 卸载 / "还原为系统默认"这些一次性路径上调用：它要起 schtasks 进程，
        /// 放进开机路径反而拖慢启动。普通权限删不掉时静默失败——两个任务都指向本程序的
        /// exe，最坏情况是多起一次进程，第二个实例转发一下就退出。
        /// </summary>
        internal static void RemoveLegacyElevationTasks()
        {
            // 0.9.37 起先看计划任务缓存里有没有这两个任务，没有就不起 schtasks.exe：
            // 全新安装时本来就没有旧任务，白白起两个进程只会让安装行为更像可疑程序。
            bool a = !LegacyTaskLikelyExists(LogonTaskName) || RunSchtasks("/Delete /TN \"" + LogonTaskName + "\" /F");
            bool b = !LegacyTaskLikelyExists(LegacyElevatedTaskName) || RunSchtasks("/Delete /TN \"" + LegacyElevatedTaskName + "\" /F");

            if (a || b) App.Diag("已清理旧版计划任务: logon=" + a + " elevated=" + b);
        }

        /// <summary>
        /// 旧计划任务是否可能存在：查任务计划缓存的注册表项，查不到就不用起 schtasks.exe。
        /// 读不了注册表（无权限/异常）时按"可能存在"处理，保持原来的清理行为。
        /// </summary>
        private static bool LegacyTaskLikelyExists(string taskName)
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tree\" + taskName, false))
                {
                    return key != null;
                }
            }
            catch (Exception)
            {
                return true;
            }
        }

        private static void DeleteRunValue()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (key != null) key.DeleteValue(RunValueName, false);
                }
            }
            catch (Exception) { }
        }

        /// <summary>执行 schtasks 并返回是否成功（隐藏窗口、读空输出管道）。</summary>
        internal static bool RunSchtasks(string arguments)
        {
            try
            {
                string schtasks = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe");

                var info = new ProcessStartInfo
                {
                    FileName = schtasks,
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using (Process process = Process.Start(info))
                {
                    if (process == null) return false;

                    // 必须把输出读掉，否则管道缓冲写满后子进程会卡住。
                    process.StandardOutput.ReadToEnd();
                    process.StandardError.ReadToEnd();

                    if (!process.WaitForExit(8000))
                    {
                        try { process.Kill(); } catch (Exception) { }
                        return false;
                    }

                    return process.ExitCode == 0;
                }
            }
            catch (Exception ex)
            {
                App.Diag("schtasks 调用失败: " + arguments + " → " + ex.Message);
                return false;
            }
        }

        #endregion

        #region 注册表底层

        private static RegistryKey OpenBaseKey()
        {
            // 64 位系统上 explorer 是 64 位进程，必须写 64 位视图；
            // 32 位系统没有重定向，用默认视图。
            RegistryView view = Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Default;
            return RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
        }

        private static RegistryKey OpenRoot(string root, bool writable)
        {
            using (RegistryKey baseKey = OpenBaseKey())
            {
                return writable ? baseKey.CreateSubKey(root) : baseKey.OpenSubKey(root, false);
            }
        }

        private static void DeleteRootIfEmpty(string root)
        {
            try
            {
                using (RegistryKey baseKey = OpenBaseKey())
                {
                    using (RegistryKey key = baseKey.OpenSubKey(root, true))
                    {
                        if (key == null) return;

                        bool empty = key.SubKeyCount == 0 && key.ValueCount == 0;
                        key.Close();

                        if (empty) baseKey.DeleteSubKey(root, false);
                    }
                }
            }
            catch (Exception) { }
        }

        private static ShellBackupEntry CaptureEntry(string root)
        {
            var entry = new ShellBackupEntry { KeyPath = root };

            try
            {
                using (RegistryKey key = OpenRoot(root, false))
                {
                    entry.KeyExisted = key != null;
                    if (key == null) return entry;

                    object value = key.GetValue(string.Empty);
                    entry.DefaultValueSet = value != null;
                    entry.DefaultValue = value == null ? null : Convert.ToString(value);
                }
            }
            catch (Exception) { }

            return entry;
        }

        private static string ReadCommandExecutable(RegistryKey rootKey)
        {
            try
            {
                using (RegistryKey verb = rootKey.OpenSubKey(VerbName, false))
                {
                    if (verb == null) return null;

                    using (RegistryKey command = verb.OpenSubKey("command", false))
                    {
                        if (command == null) return null;
                        return ExtractExecutable(Convert.ToString(command.GetValue(string.Empty)));
                    }
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>从 "\"C:\app.exe\" \"%1\"" 里取出 exe 路径。</summary>
        private static string ExtractExecutable(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) return null;

            command = command.Trim();
            if (command[0] == '"')
            {
                int end = command.IndexOf('"', 1);
                if (end > 1) return command.Substring(1, end - 1);
            }

            int space = command.IndexOf(' ');
            return space > 0 ? command.Substring(0, space) : command;
        }

        private static ShellBackup LoadBackup()
        {
            try
            {
                if (!File.Exists(BackupPath)) return null;

                using (var stream = File.OpenRead(BackupPath))
                {
                    var serializer = new DataContractJsonSerializer(typeof(ShellBackup));
                    return serializer.ReadObject(stream) as ShellBackup;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void SaveBackup(ShellBackup backup)
        {
            if (backup == null) return;

            try
            {
                string temp = BackupPath + ".tmp";
                using (var stream = File.Create(temp))
                {
                    var serializer = new DataContractJsonSerializer(typeof(ShellBackup));
                    serializer.WriteObject(stream, backup);
                }

                if (File.Exists(BackupPath)) File.Delete(BackupPath);
                File.Move(temp, BackupPath);
            }
            catch (Exception ex)
            {
                App.Diag("写接管备份失败: " + ex.Message);
            }
        }

        #endregion
    }
}
