using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using Microsoft.Win32;

namespace NanoExplorer.Services
{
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
    /// 清理旧版本（≤0.9.38）写进注册表的接管项。
    ///
    /// 0.9.39 起程序完全不写注册表：文件夹默认打开方式不再接管、开机启动改用启动文件夹快捷方式、
    /// 卸载入口改成开始菜单快捷方式。这个类只做"收尾"：
    ///   1. 按旧版留下的 shell-backup.json 还原三个 shell 根键的默认值，删掉 NanoExplorerOpen 动词；
    ///   2. 删除旧版开机启动 Run 值；
    ///   3. 删除旧版「设置 → 应用」里的卸载登记；
    ///   4. 有旧计划任务时顺手清掉（先查缓存，没有就不调 schtasks.exe）。
    /// 全是删除/还原旧值，不创建任何新键值。新装的 0.9.39 没有这些键，调用它是空操作。
    /// </summary>
    public static class LegacyRegistryCleanup
    {
        /// <summary>旧版注册的动词名，同时是旧版的默认动词取值。</summary>
        public const string VerbName = "NanoExplorerOpen";

        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "NanoExplorer";
        private const string UninstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\NanoExplorer";
        private const string BackupFileName = "shell-backup.json";

        private const string LogonTaskName = "NanoExplorer";
        private const string LegacyElevatedTaskName = "NanoExplorer.Run";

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

        public static bool HasLegacyBackup
        {
            get
            {
                try { return File.Exists(BackupPath); }
                catch (Exception) { return false; }
            }
        }

        /// <summary>清理全部旧版注册表残留。返回 false 时 message 说明哪一步出了问题。</summary>
        public static bool CleanAll(out string message)
        {
            message = null;
            bool ok = true;

            string shellMessage;
            if (!RestoreShell(out shellMessage))
            {
                ok = false;
                message = shellMessage;
            }

            RemoveRunValue();
            RemoveLegacyTasks();
            RemoveUninstallKey();

            return ok;
        }

        /// <summary>
        /// 按旧版备份还原三个 shell 根键，并删掉旧版动词与备份文件。
        /// 没有备份（用户手工删过、或本来就没接管过）时：只在默认值确实是我们的动词时删掉默认值。
        /// </summary>
        public static bool RestoreShell(out string message)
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

                            // 1) 删掉旧版动词子键
                            try { key.DeleteSubKeyTree(VerbName, false); }
                            catch (Exception) { }

                            // 2) 把默认动词改回旧版接管前的值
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

                            // 3) 这个根键原本不存在、现在也空了，就一并清掉，不留空壳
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
                    message = "还原系统默认打开方式时出现问题：" + string.Join("；", failures.ToArray());
                    return false;
                }

                try { if (File.Exists(BackupPath)) File.Delete(BackupPath); }
                catch (Exception) { }

                return true;
            }
            catch (Exception ex)
            {
                message = "还原系统默认打开方式失败：" + ex.Message;
                return false;
            }
        }

        /// <summary>删除旧版开机启动 Run 值（0.9.39 起开机启动是启动文件夹快捷方式）。</summary>
        public static void RemoveRunValue()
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

        /// <summary>删除旧版写入的「设置 → 应用」卸载登记。</summary>
        public static void RemoveUninstallKey()
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKeyPath, false); }
            catch (Exception) { }
        }

        /// <summary>清掉 ≤0.9.17 留下的两个计划任务（开机启动任务、提权任务）。</summary>
        public static void RemoveLegacyTasks()
        {
            bool a = !LegacyTaskLikelyExists(LogonTaskName) || RunSchtasks("/Delete /TN \"" + LogonTaskName + "\" /F");
            bool b = !LegacyTaskLikelyExists(LegacyElevatedTaskName) || RunSchtasks("/Delete /TN \"" + LegacyElevatedTaskName + "\" /F");

            if (a || b) App.Diag("已清理旧版计划任务: logon=" + a + " elevated=" + b);
        }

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

        private static bool RunSchtasks(string arguments)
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
            catch (Exception)
            {
                return false;
            }
        }

        private static RegistryKey OpenBaseKey()
        {
            RegistryView view = Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Default;
            return RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
        }

        /// <summary>只打开已存在的键（可写）；不存在返回 null —— 清理过程不新建任何键。</summary>
        private static RegistryKey OpenRoot(string root, bool writable)
        {
            using (RegistryKey baseKey = OpenBaseKey())
            {
                return baseKey.OpenSubKey(root, writable);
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
    }
}
