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
    /// 系统接管 + 开机启动的注册/还原，直接在安装器进程内完成。
    ///
    /// 0.9.38 起安装器不再隐藏拉起 `NanoExplorer.exe /register /autostart` 子进程：
    /// 未签名的安装器 + 隐藏子进程 + 写文件夹接管键，会被 360「进程防护」按木马行为拦截。
    /// 这里的写入规则与主程序 Services/ShellIntegration.cs 完全一致（同三个根键、同一个动词名、
    /// 同一份 shell-backup.json 备份格式），主程序启动后照常识别、自愈和还原。
    /// </summary>
    internal static class SetupShellIntegration
    {
        private const string VerbName = "NanoExplorerOpen";
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "NanoExplorer";
        private const string BackupFileName = "shell-backup.json";

        private const string LogonTaskName = "NanoExplorer";
        private const string LegacyElevatedTaskName = "NanoExplorer.Run";

        private static readonly string[] TargetRoots =
        {
            @"Software\Classes\Directory\shell",
            @"Software\Classes\Drive\shell",
            @"Software\Classes\CLSID\{20D04FE0-3AEA-1069-A2D8-08002B30309D}\shell"
        };

        /// <summary>注册系统接管 + 开机启动，全部在当前进程内写注册表。</summary>
        public static bool Register(string targetDir, string exePath, bool autoStart, out string warning)
        {
            warning = null;
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            {
                warning = "找不到程序文件，系统打开方式未注册";
                return false;
            }

            bool ok = true;

            try
            {
                string backupPath = Path.Combine(targetDir, BackupFileName);
                SetupShellBackup backup = LoadBackup(backupPath);
                if (backup == null)
                {
                    // 第一次接管：把三个根键的原始默认值备份下来，还原时按备份恢复
                    backup = new SetupShellBackup
                    {
                        ExePath = exePath,
                        CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                        Entries = new List<SetupShellBackupEntry>()
                    };
                    foreach (string root in TargetRoots) backup.Entries.Add(CaptureEntry(root));
                }
                else
                {
                    // 已有备份（升级或迁移过来的）：保留原始默认值，只更新 exe 路径
                    backup.ExePath = exePath;
                }
                SaveBackup(backupPath, backup);
            }
            catch (Exception) { }

            foreach (string root in TargetRoots)
            {
                try
                {
                    using (RegistryKey baseKey = OpenBaseKey())
                    {
                        using (RegistryKey key = baseKey.CreateSubKey(root))
                        {
                            if (key == null) throw new InvalidOperationException("无法打开 " + root);
                            key.SetValue(string.Empty, VerbName, RegistryValueKind.String);
                            using (RegistryKey verb = key.CreateSubKey(VerbName))
                            {
                                if (verb == null) throw new InvalidOperationException("无法创建 " + VerbName);
                                verb.SetValue(string.Empty, "在 NanoExplorer 中打开", RegistryValueKind.String);
                                verb.SetValue("Icon", exePath + ",0", RegistryValueKind.String);
                                using (RegistryKey command = verb.CreateSubKey("command"))
                                {
                                    if (command == null) throw new InvalidOperationException("无法创建 command");
                                    command.SetValue(string.Empty, "\"" + exePath + "\" \"%1\"", RegistryValueKind.String);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    ok = false;
                    warning = "注册系统打开方式未完全成功（" + ex.Message + "），装好后可在程序右上角设置菜单里重试";
                }
            }

            try
            {
                SetAutoStart(exePath, autoStart);
            }
            catch (Exception ex)
            {
                ok = false;
                warning = "设置开机启动失败（" + ex.Message + "），可稍后在程序设置菜单里重试";
            }

            CleanupLegacyTasks();
            return ok;
        }

        /// <summary>把系统接管还原为默认值，并清掉开机启动项（用于安装器自身的卸载流程）。</summary>
        public static void Restore(string targetDir)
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

                            try { key.DeleteSubKeyTree(VerbName, false); }
                            catch (Exception) { }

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

            DeleteRunValue();
            CleanupLegacyTasks();
        }

        private static void SetAutoStart(string exePath, bool enable)
        {
            if (!enable)
            {
                DeleteRunValue();
                return;
            }

            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath))
            {
                if (key == null) throw new InvalidOperationException("无法打开 Run 键");
                key.SetValue(RunValueName, "\"" + exePath + "\"", RegistryValueKind.String);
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

        private static SetupShellBackupEntry CaptureEntry(string root)
        {
            var entry = new SetupShellBackupEntry { KeyPath = root };
            try
            {
                using (RegistryKey baseKey = OpenBaseKey())
                using (RegistryKey key = baseKey.OpenSubKey(root, false))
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

        private static void SaveBackup(string backupPath, SetupShellBackup backup)
        {
            if (backup == null) return;
            try
            {
                string temp = backupPath + ".tmp";
                using (var stream = File.Create(temp))
                {
                    var serializer = new DataContractJsonSerializer(typeof(SetupShellBackup));
                    serializer.WriteObject(stream, backup);
                }
                if (File.Exists(backupPath)) File.Delete(backupPath);
                File.Move(temp, backupPath);
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 清掉 ≤0.9.17 留下的旧计划任务。先查任务计划缓存，本机没有旧任务就不起 schtasks.exe。
        /// </summary>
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
