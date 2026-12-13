using System;
using System.Collections.Generic;
using System.Reflection;

namespace NanoExplorer.Services
{
    /// <summary>
    /// 从“系统的资源管理器窗口”里读出它正在显示哪个目录、选中了哪几个项。
    ///
    /// 走 Shell.Application（ShellWindows 集合）的晚绑定调用：我们只要两三个属性，
    /// 为它写一整套 IShellWindows / IShellBrowser / IShellFolderViewDual 接口声明
    /// 得不偿失，而且这些接口的槽位顺序写错一次就会静默崩溃。
    ///
    /// 调用必须在 STA 线程（WPF 界面线程就是），且只在探测窗口时用，不在热路径上。
    /// </summary>
    public static class ShellWindowProbe
    {
        // Shell.Application 每次现建现用：它绑定调用线程的套间，而钩子线程会随
        // "关掉再打开接管"重建，缓存下来的实例就跨套间了，只能重新创建。
        private static Type _shellType;
        private static bool _comUnavailable;

        public sealed class WindowInfo
        {
            /// <summary>窗口显示的目录（虚拟位置会是 ::{CLSID} 形式）。</summary>
            public string Folder;

            /// <summary>LocationURL，形如 file:///C:/Windows。</summary>
            public string Url;

            /// <summary>选中的项的名字（只到文件名一级，不含路径）。</summary>
            public readonly List<string> SelectedNames = new List<string>();
        }

        /// <summary>
        /// 读取指定资源管理器窗口的状态。窗口刚创建、文档还没建好时返回 false，
        /// 调用方应当稍后重试。
        /// </summary>
        public static bool TryRead(IntPtr hwnd, out WindowInfo info)
        {
            info = null;
            if (hwnd == IntPtr.Zero || _comUnavailable) return false;

            object shell = null;
            object windows = null;
            try
            {
                shell = GetShell();
                if (shell == null) return false;

                windows = _shellType.InvokeMember(
                    "Windows", BindingFlags.InvokeMethod, null, shell, null);
                if (windows == null) return false;

                int count = Convert.ToInt32(Get(windows, "Count"));
                for (int i = 0; i < count; i++)
                {
                    object window = windows.GetType().InvokeMember(
                        "Item", BindingFlags.InvokeMethod, null, windows, new object[] { i });
                    if (window == null) continue;

                    if (ReadHwnd(window) != hwnd.ToInt64()) continue;

                    info = new WindowInfo();
                    info.Url = Convert.ToString(Get(window, "LocationURL"));
                    ReadDocument(window, info);
                    return true;
                }
            }
            catch (Exception ex)
            {
                // COM 偶发失败（窗口正在销毁等）按“还没准备好”处理，交给调用方重试
                App.Diag("读取资源管理器窗口失败: " + ex.Message);
            }
            finally
            {
                ReleaseCom(windows);
                ReleaseCom(shell);
            }

            return false;
        }

        private static void ReadDocument(object window, WindowInfo info)
        {
            object document = null;
            try
            {
                document = Get(window, "Document");
                if (document == null) return;

                try
                {
                    object folder = Get(document, "Folder");
                    if (folder != null)
                    {
                        object self = Get(folder, "Self");
                        if (self != null) info.Folder = Convert.ToString(Get(self, "Path"));
                    }
                }
                catch (Exception) { }

                try
                {
                    object items = document.GetType().InvokeMember(
                        "SelectedItems", BindingFlags.InvokeMethod, null, document, null);
                    if (items == null) return;

                    int count = Convert.ToInt32(Get(items, "Count"));
                    for (int i = 0; i < count; i++)
                    {
                        object item = items.GetType().InvokeMember(
                            "Item", BindingFlags.InvokeMethod, null, items, new object[] { i });
                        if (item == null) continue;

                        string name = Convert.ToString(Get(item, "Name"));
                        if (!string.IsNullOrEmpty(name)) info.SelectedNames.Add(name);
                    }
                }
                catch (Exception) { }
            }
            finally
            {
                ReleaseCom(document);
            }
        }

        private static long ReadHwnd(object window)
        {
            try
            {
                object value = Get(window, "HWND");
                if (value == null) return 0;
                return Convert.ToInt64(value);
            }
            catch (Exception)
            {
                return 0;   // IE 之类的窗口没有这个属性
            }
        }

        private static object Get(object target, string name)
        {
            return target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target, null);
        }

        private static object GetShell()
        {
            if (_comUnavailable) return null;

            if (_shellType == null)
            {
                _shellType = Type.GetTypeFromProgID("Shell.Application");
                if (_shellType == null)
                {
                    _comUnavailable = true;
                    App.Diag("系统里没有 Shell.Application，无法读取资源管理器窗口");
                    return null;
                }
            }

            return Activator.CreateInstance(_shellType);
        }

        private static void ReleaseCom(object value)
        {
            if (value == null) return;

            try
            {
                if (System.Runtime.InteropServices.Marshal.IsComObject(value))
                {
                    System.Runtime.InteropServices.Marshal.ReleaseComObject(value);
                }
            }
            catch (Exception) { }
        }
    }
}
