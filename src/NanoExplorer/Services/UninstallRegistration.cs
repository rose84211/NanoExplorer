using System;
using System.IO;
using System.Reflection;
using Microsoft.Win32;

namespace NanoExplorer.Services
{
    /// <summary>
    /// 「设置 → 应用（已安装程序）」和「控制面板 → 程序和功能」里的卸载登记。
    ///
    /// 0.9.39 为了"零注册表"把这个键也删了，结果系统里完全找不到 NanoExplorer（用户反馈）。
    /// 0.9.41 起恢复这唯一一个键：HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\NanoExplorer。
    /// 开机启动仍是启动文件夹快捷方式、卸载入口仍是开始菜单快捷方式，不接管文件夹打开方式。
    /// 写入时机：安装器安装 / 升级时写一次；主程序启动后在后台核对一次，缺了或版本、目录、
    /// 体积变了才重写（值没变就不碰注册表）；`/register` 可手动重写；卸载时删除。
    /// </summary>
    public static class UninstallRegistration
    {
        public const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\NanoExplorer";
        public const string DisplayName = "NanoExplorer";
        public const string Publisher = "NanoExplorer";

        /// <summary>
        /// 按当前正在运行的 exe 写卸载登记。值已经一致时直接返回 true，不重复写注册表。
        /// 失败只返回 false，不抛异常（调用方在启动路径上，绝不能因此影响使用）。
        /// </summary>
        public static bool EnsureRegistered(out string error)
        {
            error = null;
            try
            {
                string exe = ShortcutHelper.CurrentExePath();
                if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
                {
                    error = "找不到程序文件";
                    return false;
                }

                string dir = Path.GetDirectoryName(exe);
                if (string.IsNullOrEmpty(dir))
                {
                    error = "找不到安装目录";
                    return false;
                }

                string version = "0.0.0";
                Version v = Assembly.GetExecutingAssembly().GetName().Version;
                if (v != null) version = v.ToString(3);

                string uninstall = "\"" + exe + "\" /uninstall";
                string quietUninstall = "\"" + exe + "\" /uninstall /silent";
                string icon = exe + ",0";
                int sizeKb = EstimateSizeKb(dir);

                using (RegistryKey existing = Registry.CurrentUser.OpenSubKey(KeyPath, false))
                {
                    if (existing != null && Matches(existing, version, dir, uninstall, quietUninstall, icon, sizeKb))
                        return true;
                }

                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(KeyPath))
                {
                    if (key == null)
                    {
                        error = "无法创建注册表项";
                        return false;
                    }

                    key.SetValue("DisplayName", DisplayName, RegistryValueKind.String);
                    key.SetValue("DisplayVersion", version, RegistryValueKind.String);
                    key.SetValue("Publisher", Publisher, RegistryValueKind.String);
                    key.SetValue("DisplayIcon", icon, RegistryValueKind.String);
                    key.SetValue("InstallLocation", dir, RegistryValueKind.String);
                    key.SetValue("UninstallString", uninstall, RegistryValueKind.String);
                    key.SetValue("QuietUninstallString", quietUninstall, RegistryValueKind.String);
                    key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"), RegistryValueKind.String);
                    key.SetValue("EstimatedSize", sizeKb, RegistryValueKind.DWord);
                    key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                }

                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static bool EnsureRegistered()
        {
            string error;
            return EnsureRegistered(out error);
        }

        /// <summary>删除卸载登记（卸载流程调用；普通启动绝不调用）。</summary>
        public static bool Remove()
        {
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(KeyPath, false);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool Matches(RegistryKey key, string version, string dir, string uninstall,
            string quietUninstall, string icon, int sizeKb)
        {
            return string.Equals(key.GetValue("DisplayName") as string, DisplayName, StringComparison.Ordinal)
                && string.Equals(key.GetValue("DisplayVersion") as string, version, StringComparison.Ordinal)
                && string.Equals(key.GetValue("Publisher") as string, Publisher, StringComparison.Ordinal)
                && string.Equals(key.GetValue("DisplayIcon") as string, icon, StringComparison.OrdinalIgnoreCase)
                && string.Equals(key.GetValue("InstallLocation") as string, dir, StringComparison.OrdinalIgnoreCase)
                && string.Equals(key.GetValue("UninstallString") as string, uninstall, StringComparison.OrdinalIgnoreCase)
                && string.Equals(key.GetValue("QuietUninstallString") as string, quietUninstall, StringComparison.OrdinalIgnoreCase)
                && key.GetValue("EstimatedSize") is int && (int)key.GetValue("EstimatedSize") == sizeKb
                && key.GetValue("NoModify") is int && (int)key.GetValue("NoModify") == 1
                && key.GetValue("NoRepair") is int && (int)key.GetValue("NoRepair") == 1;
        }

        /// <summary>安装目录占用体积（KB），用于「应用」列表里显示的"大小"。</summary>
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
    }
}
