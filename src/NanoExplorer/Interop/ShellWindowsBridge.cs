using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace NanoExplorer.Interop
{
    /// <summary>
    /// 把本程序登记成"一个打开的浏览器窗口"（IShellWindows 集合里的一员）。
    ///
    /// 为什么要做这件事：Listary 的 Ctrl+G（快速切换）之类的外部工具，拿到"当前那个
    /// 文件管理器窗口正在看哪个目录"的办法，都是去枚举 ShellWindows 集合 ——
    /// 系统自带的资源管理器（CabinetWClass）在打开时会把自己 Register 进去，
    /// 别人顺着 IWebBrowser2 问一句 LocationURL 就拿到了路径。
    /// 我们自己的窗口是 WPF 的，集合里根本没有这一项，所以 Listary 一问就问空，
    /// Ctrl+G 只能退回它记住的上一个目录。
    ///
    /// 这里补两件事：
    /// ① 用一个实现了 IWebBrowser2 的小对象把我们注册进去（LocationURL 现取现给，
    ///    永远是当前激活标签的目录）；
    /// ② 目录变了发 OnNavigate、窗口激活/失活发 OnActivated —— 和资源管理器做的事一模一样，
    ///    工具那边缓存的、以及"当前活动窗口是谁"的判断才会保持正确。
    /// </summary>
    internal static class ShellWindowsBridge
    {
        private const string ShellWindowsClsid = "9BA05972-F6A8-11CF-A442-00A0C90A8F39";

        private const int S_OK = 0;
        private const int E_NOTIMPL = unchecked((int)0x80004001);
        private const int DISP_E_UNKNOWNNAME = unchecked((int)0x80020006);

        /// <summary>SWC_BROWSER：注册的是"浏览器窗口"（资源管理器主窗口就是这一类）。</summary>
        private const int SWC_BROWSER = 0x00000001;

        private static readonly object Gate = new object();

        private static IShellWindows _shellWindows;
        private static ShellBrowserShim _shim;
        private static int _cookie = -1;
        private static IntPtr _hwnd;
        private static string _lastPath;

        /// <summary>
        /// 注册（或更新）本窗口。
        /// pathProvider 每次被问都重新取当前目录，这样最小化/切标签/导航都不用重新注册。
        /// </summary>
        public static void Attach(IntPtr hwnd, Func<string> pathProvider)
        {
            if (hwnd == IntPtr.Zero) return;

            lock (Gate)
            {
                try
                {
                    if (_cookie >= 0 && _hwnd == hwnd && _shim != null)
                    {
                        _shim.PathProvider = pathProvider;
                        return;
                    }

                    DetachLocked();

                    if (_shellWindows == null)
                    {
                        _shellWindows = CreateShellWindows();
                    }

                    _hwnd = hwnd;
                    _shim = new ShellBrowserShim(hwnd, pathProvider);

                    // 直接把托管对象当 IDispatch 传会被 CLR 拒掉（"指定的转换无效"），
                    // 这里显式取 CCW 的 IWebBrowser2 指针交给外壳；对象本身由 _shim 强引用保活。
                    IntPtr pid = Marshal.GetComInterfaceForObject(_shim, typeof(IWebBrowser2Shim));
                    int cookie;
                    int hr;
                    try
                    {
                        hr = _shellWindows.Register(pid, hwnd.ToInt32(), SWC_BROWSER, out cookie);
                    }
                    finally
                    {
                        if (pid != IntPtr.Zero) Marshal.Release(pid);
                    }
                    if (hr != S_OK)
                    {
                        App.Note("注册 ShellWindows 失败: 0x" + hr.ToString("X8"));
                        _shim = null;
                        return;
                    }

                    _cookie = cookie;
                    _lastPath = null;
                    App.Diag("已注册为 ShellWindows 浏览器窗口（cookie=" + cookie + "）");
                }
                catch (Exception ex)
                {
                    _shim = null;
                    _cookie = -1;
                    App.Note("注册 ShellWindows 失败: " + ex.Message);
                }
            }
        }

        /// <summary>目录变了：告诉外壳"这个窗口导航到哪儿了"。</summary>
        public static void NotifyNavigated(string path)
        {
            if (string.IsNullOrEmpty(path)) return;

            lock (Gate)
            {
                if (_cookie < 0 || _shellWindows == null) return;
                if (string.Equals(path, _lastPath, StringComparison.OrdinalIgnoreCase)) return;

                try
                {
                    object location = path;
                    _shellWindows.OnNavigate(_cookie, ref location);
                    _lastPath = path;
                }
                catch (Exception ex)
                {
                    App.Note("ShellWindows.OnNavigate 失败: " + ex.Message);
                }
            }
        }

        /// <summary>窗口激活/失活：FindWindowSW 找"当前活动浏览器"靠的就是这个状态。</summary>
        public static void NotifyActivated(bool active)
        {
            lock (Gate)
            {
                if (_cookie < 0 || _shellWindows == null) return;

                try
                {
                    _shellWindows.OnActivated(_cookie, active);
                }
                catch (Exception ex)
                {
                    App.Note("ShellWindows.OnActivated 失败: " + ex.Message);
                }
            }
        }

        /// <summary>注销（关窗口 / 退出时调）。不注销的话集合里会留一个僵尸项。</summary>
        public static void Detach()
        {
            lock (Gate)
            {
                DetachLocked();
            }
        }

        /// <summary>
        /// 拿 IShellWindows。注意不能用 `new ShellWindowsCoClass()`：
        /// .NET 4.x 里 CoClass 只是个契约，`new` 出来的是 System.__ComObject，
        /// 强转到那个类型会抛"无法将 __ComObject 强制转换为 …"。
        /// 而 CLSID_ShellWindows 在本机是 LocalServer32（由 shell32 起一个本地服务器承载），
        /// 必须让 Activator 走 CLSCTX_ALL（它自己会先试进程内、再试本地服务器）。
        /// </summary>
        private static IShellWindows CreateShellWindows()
        {
            Type type = Type.GetTypeFromCLSID(new Guid(ShellWindowsClsid), true);
            object instance = Activator.CreateInstance(type);
            var shellWindows = instance as IShellWindows;
            if (shellWindows == null)
            {
                throw new InvalidOperationException("ShellWindows 对象不支持 IShellWindows");
            }
            return shellWindows;
        }

        private static void DetachLocked()
        {
            if (_cookie < 0 || _shellWindows == null)
            {
                _cookie = -1;
                _hwnd = IntPtr.Zero;
                return;
            }

            try
            {
                _shellWindows.Revoke(_cookie);
                App.Diag("已从 ShellWindows 注销（cookie=" + _cookie + "）");
            }
            catch (Exception ex)
            {
                App.Note("ShellWindows.Revoke 失败: " + ex.Message);
            }

            _cookie = -1;
            _hwnd = IntPtr.Zero;
        }

        #region 对外的 COM 形状

        // ---- IShellWindows：{85CB6900-4D95-11CF-960C-0080C7F4EE85}，dual，这里按虚表声明 ----

        [ComImport]
        [Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellWindows
        {
            // IDispatch（前四个槽，顺序必须是这个）
            [PreserveSig] int GetTypeInfoCount(out uint pctinfo);
            [PreserveSig] int GetTypeInfo(uint iTInfo, uint lcid, out IntPtr ppTInfo);
            [PreserveSig] int GetIDsOfNames(
                ref Guid riid,
                [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr, SizeParamIndex = 2)] string[] rgszNames,
                uint cNames, uint lcid,
                [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] int[] rgDispId);
            [PreserveSig] int Invoke(
                int dispIdMember, ref Guid riid, uint lcid, ushort wFlags,
                IntPtr pDispParams, IntPtr pVarResult, IntPtr pExcepInfo, IntPtr puArgErr);

            // ---- IShellWindows 自身 ----
            [PreserveSig] int get_Count(out int count);

            [PreserveSig]
            int Item([MarshalAs(UnmanagedType.Struct)] object index,
                     [MarshalAs(UnmanagedType.IDispatch)] out object folder);

            [PreserveSig] int _NewEnum(out IntPtr ppunk);

            [PreserveSig]
            int Register(IntPtr pid, int hwnd, int swClass, out int plCookie);

            [PreserveSig]
            int RegisterPending(int lThreadId, IntPtr pvarloc, IntPtr pvarlocRoot, int swClass, out int plCookie);

            [PreserveSig] int Revoke(int lCookie);

            [PreserveSig]
            int OnNavigate(int lCookie, [MarshalAs(UnmanagedType.Struct)] ref object pvarLoc);

            [PreserveSig]
            int OnActivated(int lCookie, [MarshalAs(UnmanagedType.VariantBool)] bool fActive);

            [PreserveSig]
            int FindWindowSW(IntPtr pvarLoc, IntPtr pvarLocRoot, int swClass,
                             out int phwnd, int swfwOptions,
                             [MarshalAs(UnmanagedType.IDispatch)] out object ppdispOut);

            [PreserveSig] int OnCreated(int lCookie, IntPtr punk);

            [PreserveSig]
            int ProcessAttachDetach([MarshalAs(UnmanagedType.VariantBool)] bool fAttach);
        }

        #endregion
    }
}
