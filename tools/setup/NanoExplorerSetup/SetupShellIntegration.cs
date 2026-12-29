using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using Microsoft.Win32;

namespace NanoExplorerSetup
{
    [DataContract]
    public class SetupShellBackupEntry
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
    public class SetupShellBackup
    {
        [DataMember(Name = "exe")]
        public string ExePath { get; set; }

        [DataMember(Name = "time")]
        public string CreatedAt { get; set; }

        [DataMember(Name = "entries")]
        public List<SetupShellBackupEntry> Entries { get; set; }
    }

    /// <summary>
    /// 清理旧版本（≤0.9.38）留下的注册表项。
    ///
    /// 0.9.39 起安装器不再写文件夹接管项：默认打开方式不接管（双击文件夹仍用系统资源管理器）、
    /// 开机启动改用启动文件夹快捷方式、卸载入口改成开始菜单快捷方式。
    /// 这里只做"收尾"，且只在旧版真有残留时才动注册表：
    ///   1. 按旧版留下的 shell-backup.json 还原三个 shell 根键的默认值，删掉 NanoExplorerOpen 动词；
    ///   2. 删除旧版开机启动 Run 值；
    ///   3. 删掉卸载登记键（安装流程随后会写入本版的新值，见 SetupCore.WriteUninstallEntry）；
    ///   4. 有旧计划任务时顺手清掉（先查缓存，没有就不调 schtasks.exe）。
    /// 全是删除/还原旧值，不创建任何新键值。
    /// </summary>
    internal static class SetupShellIntegration
    {
        private const string VerbName = "NanoExplorerOpen";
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

        /// <summary>清掉旧版写过的所有注册表项（接管键 / Run / 卸载登记 / 旧计划任务）。</summary>
        public static void CleanupLegacy(string targetDir)
        {
            try { RestoreShell(targetDir); }
            catch (Exception) { }

            DeleteRunValue();
            DeleteUninstallKey();
            CleanupLegacyTasks();
        }

        /// <summary>按旧版备份还原三个 shell 根键，并删掉旧版动词子键与备份文件。</summary>
        private static void RestoreShell(string targetDir)
        {
            string backupPath = Path.Combine(targetDir, BackupFileName);
            SetupShellBackup backup = LoadBackup(backupPath);

            foreach (string root in TargetRoots)
            {
                try
                {
                    SetupShellBackupEntry entry = backup == null || backup.Entries == null
                        ? null
                        : backup.Entries.Find(e => e != null &&
                            string.Equals(e.KeyPath, root, StringComparison.OrdinalIgnoreCase));

                    using (RegistryKey baseKey = OpenBaseKey())
                    {
                        using (RegistryKey key = baseKey.OpenSubKey(root, true))
                        {
                            if (key == null) continue;

                            // 1) 删掉旧版动词子键
                            try { key.DeleteSubKeyTree(VerbName, false); }
                            catch (Exception) { }

                            // 2) 把默认动词改回旧版接管前的值
                            if (entry != null)
                            {
                                if (entry.DefaultValueSet)
                                    key.SetValue(string.Empty, entry.DefaultValue ?? string.Empty, RegistryValueKind.String);
                                else
                                    key.DeleteValue(string.Empty, false);
                            }
                            else if (string.Equals(
                                Convert.ToString(key.GetValue(string.Empty)), VerbName, StringComparison.OrdinalIgnoreCase))
                            {
                                key.DeleteValue(string.Empty, false);
                            }

                            // 3) 这个根键原本不存在、现在也空了，就一并清掉，不留空壳
                            bool empty = key.SubKeyCount == 0 && key.ValueCount == 0;
                            key.Close();
                            if (entry != null && !entry.KeyExisted && empty) DeleteRootIfEmpty(baseKey, root);
                        }
                    }
                }
                catch (Exception) { }
            }

            try { if (File.Exists(backupPath)) File.Delete(backupPath); }
            catch (Exception) { }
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

        /// <summary>删除卸载登记（安装时随后会重写新值；卸载时就是彻底移除）。</summary>
        private static void DeleteUninstallKey()
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKeyPath, false); }
            catch (Exception) { }
        }

        private static RegistryKey OpenBaseKey()
        {
            RegistryView view = Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Default;
            return RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
        }

        private static void DeleteRootIfEmpty(RegistryKey baseKey, string root)
        {
            try
            {
                using (RegistryKey key = baseKey.OpenSubKey(root, false))
                {
                    if (key == null) return;
                    if (key.SubKeyCount == 0 && key.ValueCount == 0)
                    {
                        key.Close();
                        baseKey.DeleteSubKey(root, false);
                    }
                }
            }
            catch (Exception) { }
        }

        private static SetupShellBackup LoadBackup(string backupPath)
        {
            try
            {
                if (!File.Exists(backupPath)) return null;
                using (var stream = File.OpenRead(backupPath))
                {
                    var serializer = new DataContractJsonSerializer(typeof(SetupShellBackup));
                    return serializer.ReadObject(stream) as SetupShellBackup;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>清掉 ≤0.9.17 留下的旧计划任务。先查任务计划缓存，本机没有旧任务就不起 schtasks.exe。</summary>
        private static void CleanupLegacyTasks()
        {
            foreach (string name in new[] { LogonTaskName, LegacyElevatedTaskName })
            {
                if (!LegacyTaskLikelyExists(name)) continue;
                try
                {
                    string schtasks = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe");
                    var psi = new ProcessStartInfo
                    {
                        FileName = schtasks,
                        Arguments = "/Delete /TN \"" + name + "\" /F",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    using (Process p = Process.Start(psi))
                    {
                        if (p == null) continue;
                        p.StandardOutput.ReadToEnd();
                        p.StandardError.ReadToEnd();
                        if (!p.WaitForExit(8000))
                        {
                            try { p.Kill(); } catch (Exception) { }
                        }
                    }
                }
                catch (Exception) { }
            }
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
                return false;
            }
        }
    }
}
