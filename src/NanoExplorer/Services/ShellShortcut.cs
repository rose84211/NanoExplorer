using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace NanoExplorer.Services
{
    /// <summary>
    /// 快捷方式：全部用系统原生 IShellLinkW + IPersistFile 写 .lnk 文件，
    /// 不经过 WScript.Shell，也不写注册表。
    /// 桌面 / 开始菜单 / 启动文件夹 / 开始菜单里的卸载入口共用这一份。
    /// </summary>
    public static class ShortcutHelper
    {
        public const string ShortcutName = "NanoExplorer.lnk";
        public const string UninstallShortcutName = "卸载 NanoExplorer.lnk";

        public static string DesktopShortcutPath
        {
            get { return Combine(Environment.SpecialFolder.DesktopDirectory, ShortcutName); }
        }

        public static string StartMenuShortcutPath
        {
            get { return Combine(Environment.SpecialFolder.Programs, ShortcutName); }
        }

        /// <summary>启动文件夹里的快捷方式 —— 开机启动就靠它（纯文件，不写 Run 注册表）。</summary>
        public static string StartupShortcutPath
        {
            get { return Combine(Environment.SpecialFolder.Startup, ShortcutName); }
        }

        /// <summary>开始菜单里的卸载入口，代替旧版写入「设置 → 应用」的卸载登记。</summary>
        public static string UninstallShortcutPath
        {
            get { return Combine(Environment.SpecialFolder.Programs, UninstallShortcutName); }
        }

        /// <summary>当前正在运行的 exe 完整路径。</summary>
        public static string CurrentExePath()
        {
            try
            {
                Assembly assembly = Assembly.GetEntryAssembly();
                string location = assembly == null ? null : assembly.Location;
                if (!string.IsNullOrEmpty(location)) return Path.GetFullPath(location);
            }
            catch (Exception) { }

            try
            {
                return Path.GetFullPath(System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string Combine(Environment.SpecialFolder folder, string fileName)
        {
            try
            {
                string dir = Environment.GetFolderPath(folder);
                return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, fileName);
            }
            catch (Exception)
            {
                return null;
            }
        }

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

                // 已有快捷方式先删再写：安全软件的快捷方式防护会拒绝未知程序原地改写
                // 已有的 .lnk（IPersistFile.Save 返回 E_ACCESSDENIED），但允许删除后新建。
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

        /// <summary>读出已有快捷方式指向的 exe（用于开机启动自愈判断路径是否过期）。</summary>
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

    /// <summary>
    /// 随 Windows 启动：在「启动」文件夹（%APPDATA%\...\Start Menu\Programs\Startup）里放/删快捷方式。
    /// 0.9.39 起不再写 HKCU\...\CurrentVersion\Run，整个功能是纯文件操作；
    /// 任务管理器「启动应用」里照样能看到和禁用这一项。
    /// </summary>
    public static class AutoStartManager
    {
        public static bool IsEnabled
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

        public static bool SetEnabled(bool enable, out string error)
        {
            error = null;
            try
            {
                string shortcut = ShortcutHelper.StartupShortcutPath;
                if (string.IsNullOrEmpty(shortcut))
                {
                    error = "找不到启动文件夹";
                    return false;
                }

                if (!enable)
                {
                    return ShortcutHelper.Remove(shortcut);
                }

                string exe = ShortcutHelper.CurrentExePath();
                if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
                {
                    error = "找不到程序文件";
                    return false;
                }

                string dir = Path.GetDirectoryName(exe);
                return ShortcutHelper.Create(shortcut, exe, null, dir, "NanoExplorer 多标签文件管理器", out error);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 程序被移动到别的目录后，启动文件夹里的快捷方式还指着旧路径：
        /// 只在快捷方式已存在且指向不对时重写一次（文件操作，不碰注册表）。
        /// </summary>
        public static void EnsureHealthy()
        {
            try
            {
                string shortcut = ShortcutHelper.StartupShortcutPath;
                if (string.IsNullOrEmpty(shortcut) || !File.Exists(shortcut)) return;

                string exe = ShortcutHelper.CurrentExePath();
                if (string.IsNullOrEmpty(exe)) return;

                string existing;
                if (ShortcutHelper.TryGetTarget(shortcut, out existing) &&
                    string.Equals(existing, exe, StringComparison.OrdinalIgnoreCase))
                    return;

                string error;
                bool ok = SetEnabled(true, out error);
                App.Diag("开机启动快捷方式自愈: ok=" + ok + (string.IsNullOrEmpty(error) ? string.Empty : " " + error));
            }
            catch (Exception) { }
        }
    }
}
