using System;
using Microsoft.Win32;

namespace NanoExplorer.Services
{
    /// <summary>
    /// 读取 Windows「文件夹选项 → 查看」里那几项全局设置：显示隐藏文件、显示受保护的操作系统文件、
    /// 显示已知文件类型的扩展名。
    ///
    /// 它们存在 HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced 下，
    /// 资源管理器、打开/保存对话框、以及本程序内嵌的 DefView 读的都是同一份。
    ///
    /// 0.9.39 起程序完全不写注册表：这里只读不写。要改这几项请用「文件夹选项」对话框
    /// （OpenSystemDialog），本程序在该窗口关闭、重新激活时会自动重新读取并刷新视图。
    ///
    /// 值含义（都是 DWORD）：
    ///   Hidden        1 = 显示隐藏文件，2 = 不显示（系统默认）
    ///   ShowSuperHidden 1 = 显示系统文件（受保护的操作系统文件），0 = 不显示
    ///   HideFileExt   1 = 隐藏扩展名（系统默认），0 = 显示扩展名
    /// </summary>
    public static class FolderOptions
    {
        private const string AdvancedKey =
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";

        private const string ValueHidden = "Hidden";
        private const string ValueSuperHidden = "ShowSuperHidden";
        private const string ValueHideFileExt = "HideFileExt";

        /// <summary>是否显示隐藏文件。</summary>
        public static bool ShowHiddenFiles
        {
            get { return ReadInt(ValueHidden, 2) == 1; }
        }

        /// <summary>是否显示受保护的操作系统文件（通常要配合显示隐藏文件才看得到效果）。</summary>
        public static bool ShowSystemFiles
        {
            get { return ReadInt(ValueSuperHidden, 0) == 1; }
        }

        /// <summary>是否显示文件扩展名。</summary>
        public static bool ShowFileExtensions
        {
            get { return ReadInt(ValueHideFileExt, 1) == 0; }
        }

        /// <summary>打开 Windows 自带的「文件夹选项」对话框（其余选项都在那里）。</summary>
        public static bool OpenSystemDialog()
        {
            // 首选 rundll32 直接调 shell32 的入口：打开的就是"文件夹选项"本体，
            // 不是控制面板外面套一层。老系统上这个入口也一直存在。
            if (TryStart("rundll32.exe", "shell32.dll,Options_RunDLL 0")) return true;

            // 退一步：控制面板里的那一项，最终也是同一个对话框。
            return TryStart("control.exe", "folders");
        }

        private static bool TryStart(string file, string arguments)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = file,
                    Arguments = arguments,
                    UseShellExecute = true
                });
                return true;
            }
            catch (Exception ex)
            {
                App.Note("打开文件夹选项失败(" + file + "): " + ex.Message);
                return false;
            }
        }

        private static int ReadInt(string name, int fallback)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(AdvancedKey))
                {
                    if (key == null) return fallback;
                    object value = key.GetValue(name);
                    if (value == null) return fallback;

                    // 正常是 DWORD；个别精简系统/第三方工具会写成字符串，这里一并容忍。
                    if (value is int) return (int)value;
                    if (value is long) return (int)(long)value;

                    int parsed;
                    if (int.TryParse(Convert.ToString(value), out parsed)) return parsed;
                }
            }
            catch (Exception) { }

            return fallback;
        }
    }
}
