using System;
using Microsoft.Win32;
using NanoExplorer.Interop;

namespace NanoExplorer.Services
{
    /// <summary>
    /// Windows「文件夹选项 → 查看」里那几个开关：显示隐藏文件、显示受保护的操作系统文件、
    /// 显示已知文件类型的扩展名。
    ///
    /// 它们本来就是**全局**设置，存在
    /// HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced 下，
    /// 资源管理器、打开/保存对话框、以及本程序内嵌的 DefView 读的都是同一份。
    /// 所以这里不另存一份自己的配置，而是直接读写信这一份 ——
    /// 本程序里改了，资源管理器也跟着变，反之亦然，不会出现"两处不一致"。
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
            set { WriteInt(ValueHidden, value ? 1 : 2); }
        }

        /// <summary>
        /// 是否显示受保护的操作系统文件。
        ///
        /// 注意：这一项只有在"显示隐藏文件"打开时才看得见效果 —— 系统文件本身就是隐藏文件，
        /// 隐藏文件不显示，它自然也不会出现。所以打开它时顺手把 Hidden 也置成 1，
        /// 否则用户点完没有任何反应。
        /// </summary>
        public static bool ShowSystemFiles
        {
            get { return ReadInt(ValueSuperHidden, 0) == 1; }
            set
            {
                WriteInt(ValueSuperHidden, value ? 1 : 0);
                if (value && ReadInt(ValueHidden, 2) != 1) WriteInt(ValueHidden, 1);
            }
        }

        /// <summary>是否显示文件扩展名。</summary>
        public static bool ShowFileExtensions
        {
            get { return ReadInt(ValueHideFileExt, 1) == 0; }
            set { WriteInt(ValueHideFileExt, value ? 0 : 1); }
        }

        /// <summary>
        /// 改完之后让外壳重新读设置。
        ///
        /// 注册表写入本身不会通知任何人：资源管理器的窗口和内嵌的 DefView 都还在用
        /// 缓存里的旧设置。广播一次 SHCNE_ASSOCCHANGED（"全局设置变了"）两边才会重新读。
        /// 本程序自己的视图另外还要 Refresh() 一次才会重新枚举目录。
        /// </summary>
        public static void NotifyShell()
        {
            try
            {
                NativeMethods.SHChangeNotify(NativeMethods.SHCNE_ASSOCCHANGED,
                                             NativeMethods.SHCNF_IDLIST,
                                             IntPtr.Zero, IntPtr.Zero);
            }
            catch (Exception) { }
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

        private static void WriteInt(string name, int value)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(AdvancedKey))
            {
                if (key == null)
                    throw new InvalidOperationException("无法写入 Explorer\\Advanced 注册表项");

                key.SetValue(name, value, RegistryValueKind.DWord);
            }
        }
    }
}
