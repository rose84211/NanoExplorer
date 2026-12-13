using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace NanoExplorer.Interop
{
    public class NavigatedEventArgs : EventArgs
    {
        public string ParsingName { get; set; }
        public string DisplayName { get; set; }
        public bool IsFileSystem { get; set; }
    }

    /// <summary>
    /// 把 Windows 自带的 ExplorerBrowser（资源管理器文件列表内核）托管到 WPF 里的宿主控件。
    /// 全程同进程、无 DLL 注入、无跨进程 SetParent —— 这是与 Clover 方案的本质区别。
    /// </summary>
    public sealed class ExplorerBrowserHost : HwndHost,
        IExplorerBrowserEvents, IComServiceProvider, ICommDlgBrowser
    {
        private const string HostWindowClass = "static";

        private IntPtr _hwndHost;
        private IExplorerBrowser _browser;
        private uint _adviseCookie;
        private bool _initialized;
        private bool _disposed;

        private IntPtr _currentPidl;
        private string _currentParsingName;
        private string _currentDisplayName;

        private readonly NativeMethods.SubclassProc _viewSubclassProc;
        private readonly List<IntPtr> _hookedViews = new List<IntPtr>();

        /// <summary>导航完成（含用户点击文件夹触发的导航）。</summary>
        public event EventHandler<NavigatedEventArgs> Navigated;

        /// <summary>导航失败，参数为原始目标。</summary>
        public event EventHandler<string> NavigationFailed;

        /// <summary>视图窗口创建完成，可在此之后做视图级定制。</summary>
        public event EventHandler ViewCreated;

        public ExplorerBrowserHost()
        {
            _viewSubclassProc = ViewSubclassProc;
            Focusable = true;
        }

        /// <summary>是否启用"双击空白处返回上一级"。</summary>
        public bool DoubleClickBlankToGoUp { get; set; } = true;

        public string CurrentParsingName { get { return _currentParsingName; } }

        public string CurrentDisplayName { get { return _currentDisplayName; } }

        /// <summary>宿主窗口与 ExplorerBrowser 是否已经就绪（可以接受导航）。</summary>
        public bool IsBrowserReady
        {
            get { return _initialized && _browser != null; }
        }

        public IntPtr ViewWindowHandle { get; private set; }

        #region HwndHost

        protected override HandleRef BuildWindowCore(HandleRef hwndParent)
        {
            int width = 100, height = 100;
            if (ActualWidth > 1) width = (int)ActualWidth;
            if (ActualHeight > 1) height = (int)ActualHeight;

            _hwndHost = NativeMethods.CreateWindowEx(
                NativeMethods.WS_EX_CONTROLPARENT, HostWindowClass, string.Empty,
                NativeMethods.WS_CHILD | NativeMethods.WS_VISIBLE |
                NativeMethods.WS_CLIPCHILDREN | NativeMethods.WS_CLIPSIBLINGS,
                0, 0, width, height, hwndParent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

            if (_hwndHost == IntPtr.Zero)
                throw new InvalidOperationException("无法创建浏览器宿主窗口。");

            try
            {
                _browser = (IExplorerBrowser)new ExplorerBrowserCoClass();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "无法创建 ExplorerBrowser 实例：" + ex.Message, ex);
            }

            var rect = NativeRect.FromSize(width, height);
            int hr = _browser.Initialize(_hwndHost, ref rect, FolderViewOptions.Default);
            if (hr != 0)
                throw new InvalidOperationException("初始化 ExplorerBrowser 失败，HRESULT=0x" + hr.ToString("X8"));

            _initialized = true;

            hr = _browser.Advise(this, out _adviseCookie);
            if (hr != 0) _adviseCookie = 0;

            return new HandleRef(this, _hwndHost);
        }

        protected override void DestroyWindowCore(HandleRef hwnd)
        {
            ReleaseBrowser();
        }

        protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
        {
            base.OnRenderSizeChanged(sizeInfo);
            UpdateBrowserBounds();
        }

        protected override void OnWindowPositionChanged(Rect rcBoundingBox)
        {
            base.OnWindowPositionChanged(rcBoundingBox);
            UpdateBrowserBounds();
        }

        private void UpdateBrowserBounds()
        {
            if (!_initialized || _browser == null || _hwndHost == IntPtr.Zero) return;

            NativeRect rc;
            if (!NativeMethods.GetClientRect(_hwndHost, out rc)) return;
            if (rc.Width <= 0 || rc.Height <= 0) return;

            try
            {
                _browser.SetRect(IntPtr.Zero, ref rc);
            }
            catch (Exception)
            {
                // 尺寸同步失败不应让整个窗口崩掉，下一次布局会重试。
            }
        }

        private void ReleaseBrowser()
        {
            if (_disposed) return;
            _disposed = true;

            RemoveViewHooks();

            if (_browser != null)
            {
                try
                {
                    if (_adviseCookie != 0) _browser.Unadvise(_adviseCookie);
                }
                catch (Exception) { }
                _adviseCookie = 0;

                try
                {
                    if (_initialized) _browser.Destroy();
                }
                catch (Exception) { }

                Marshal.FinalReleaseComObject(_browser);
                _browser = null;
            }

            _initialized = false;

            if (_hwndHost != IntPtr.Zero)
            {
                NativeMethods.DestroyWindow(_hwndHost);
                _hwndHost = IntPtr.Zero;
            }
        }

        #endregion

        #region 导航

        /// <summary>导航到指定路径（文件系统路径或 "::{CLSID}" 形式）。</summary>
        public bool Navigate(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            if (_browser == null) return false;

            try
            {
                IShellItem item = ShellItemFactory.FromPath(path.Trim());
                int hr = _browser.BrowseToObject(item, 0);
                if (hr != 0)
                {
                    RaiseNavigationFailed(path);
                    return false;
                }
                return true;
            }
            catch (Exception)
            {
                RaiseNavigationFailed(path);
                return false;
            }
        }

        /// <summary>返回上一级；已在根位置时返回 false。</summary>
        public bool NavigateUp()
        {
            IShellItem parent = GetParentItem();
            if (parent == null) return false;

            string target = ShellItemFactory.GetDisplayName(parent, Sigdn.DesktopAbsoluteParsing);
            if (string.IsNullOrEmpty(target)) return false;
            return Navigate(target);
        }

        public bool CanNavigateUp
        {
            get { return GetParentItem() != null; }
        }

        /// <summary>刷新当前视图。用重新浏览实现，兼容性最好。</summary>
        public void Refresh()
        {
            if (string.IsNullOrEmpty(_currentParsingName)) return;
            Navigate(_currentParsingName);
        }

        private IShellItem GetParentItem()
        {
            if (_currentPidl == IntPtr.Zero || _browser == null) return null;
            try
            {
                IShellItem current = ShellItemFactory.FromPath(_currentParsingName);
                IShellItem parent;
                if (current.GetParent(out parent) == 0 && parent != null) return parent;
            }
            catch (Exception) { }
            return null;
        }

        #endregion

        #region IExplorerBrowserEvents

        public int OnNavigationPending(IntPtr pidlFolder)
        {
            return 0;
        }

        public int OnViewCreated(IntPtr hwndView)
        {
            ViewWindowHandle = hwndView;
            HookViewWindows(hwndView);

            var handler = ViewCreated;
            if (handler != null) Dispatch(() => handler(this, EventArgs.Empty));
            return 0;
        }

        public int OnNavigationComplete(IntPtr pidlFolder)
        {
            CaptureCurrentLocation(pidlFolder);
            return 0;
        }

        public int OnNavigationFailed(IntPtr pidlFolder)
        {
            string target = NativeMethods.GetNameFromIDList(pidlFolder, Sigdn.DesktopAbsoluteParsing);
            RaiseNavigationFailed(target);
            return 0;
        }

        private void CaptureCurrentLocation(IntPtr pidl)
        {
            string parsing = NativeMethods.GetNameFromIDList(pidl, Sigdn.DesktopAbsoluteParsing);
            string display = NativeMethods.GetNameFromIDList(pidl, Sigdn.NormalDisplay);

            if (string.IsNullOrEmpty(parsing))
            {
                string fsPath = NativeMethods.GetNameFromIDList(pidl, Sigdn.FileSysPath);
                parsing = fsPath;
            }

            _currentParsingName = parsing;
            _currentDisplayName = display;

            if (_currentPidl != IntPtr.Zero)
            {
                NativeMethods.ILFree(_currentPidl);
                _currentPidl = IntPtr.Zero;
            }
            if (pidl != IntPtr.Zero)
            {
                _currentPidl = NativeMethods.ILClone(pidl);
            }

            var args = new NavigatedEventArgs
            {
                ParsingName = parsing,
                DisplayName = display,
                IsFileSystem = !string.IsNullOrEmpty(parsing) && parsing.Length > 1 && parsing[1] == ':'
            };

            var handler = Navigated;
            if (handler != null) Dispatch(() => handler(this, args));
        }

        #endregion

        #region IComServiceProvider / ICommDlgBrowser

        public int QueryService(ref Guid guidService, ref Guid riid, out IntPtr ppvObject)
        {
            ppvObject = IntPtr.Zero;

            if (guidService == ShellGuids.IID_IExplorerBrowserEvents)
            {
                ppvObject = Marshal.GetComInterfaceForObject(this, typeof(IExplorerBrowserEvents));
                return 0;
            }

            if (guidService == ShellGuids.GUID_ICommDlgBrowser)
            {
                ppvObject = Marshal.GetComInterfaceForObject(this, typeof(ICommDlgBrowser));
                return 0;
            }

            return unchecked((int)0x80004002); // E_NOINTERFACE
        }

        // 返回 S_OK 表示"双击条目交给 Shell 自己处理"，这样双击文件夹能正常进入。
        public int OnDefaultCommand(IntPtr ppshv)
        {
            return 1; // S_FALSE：使用默认处理
        }

        public int OnStateChange(IntPtr ppshv, int uChange)
        {
            return 0;
        }

        public int IncludeObject(IntPtr ppshv, IntPtr pidl)
        {
            return 1; // S_FALSE：全部显示
        }

        #endregion

        #region 双击空白返回上级

        private void HookViewWindows(IntPtr hwndView)
        {
            RemoveViewHooks();

            if (hwndView == IntPtr.Zero) return;

            TryHook(hwndView);
            NativeMethods.EnumChildWindows(hwndView, (child, lParam) =>
            {
                TryHook(child);
                return true;
            }, IntPtr.Zero);
        }

        private void TryHook(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;

            string cls = GetWindowClass(hwnd);
            if (cls != "DirectUIHWND" && cls != "SysListView32") return;
            if (_hookedViews.Contains(hwnd)) return;

            if (NativeMethods.SetWindowSubclass(hwnd, _viewSubclassProc, UIntPtr.Zero, IntPtr.Zero))
            {
                _hookedViews.Add(hwnd);
            }
        }

        private void RemoveViewHooks()
        {
            foreach (IntPtr hwnd in _hookedViews)
            {
                if (NativeMethods.IsWindow(hwnd))
                {
                    NativeMethods.RemoveWindowSubclass(hwnd, _viewSubclassProc, UIntPtr.Zero);
                }
            }
            _hookedViews.Clear();
        }

        private IntPtr ViewSubclassProc(
            IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData)
        {
            if (uMsg == NativeMethods.WM_LBUTTONDBLCLK && DoubleClickBlankToGoUp)
            {
                try
                {
                    if (IsBlankAreaClick(hWnd, lParam) && GetSelectionCount() == 0)
                    {
                        NavigateUp();
                        return IntPtr.Zero;
                    }
                }
                catch (Exception) { }
            }

            return NativeMethods.DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        private static bool IsBlankAreaClick(IntPtr hwnd, IntPtr lParam)
        {
            int x = unchecked((short)((long)lParam & 0xFFFF));
            int y = unchecked((short)(((long)lParam >> 16) & 0xFFFF));

            var pt = new NativePoint { X = x, Y = y };
            IntPtr child = NativeMethods.ChildWindowFromPoint(hwnd, pt);
            if (child == IntPtr.Zero || child == hwnd) return true;

            // 点在列头（SysHeader32）上不算空白，避免误触返回上级。
            string cls = GetWindowClass(child);
            return cls != "SysHeader32" && cls != "ScrollBar";
        }

        private int GetSelectionCount()
        {
            if (_browser == null) return -1;

            IntPtr viewPtr = IntPtr.Zero;
            try
            {
                Guid iid = ShellGuids.IID_IFolderView;
                if (_browser.GetCurrentView(ref iid, out viewPtr) != 0 || viewPtr == IntPtr.Zero) return -1;

                var folderView = (IFolderView)Marshal.GetObjectForIUnknown(viewPtr);
                int count;
                if (folderView.ItemCount((uint)ShellViewItemFlags.Selection, out count) != 0) return -1;
                return count;
            }
            catch (Exception)
            {
                return -1;
            }
            finally
            {
                if (viewPtr != IntPtr.Zero) Marshal.Release(viewPtr);
            }
        }

        #endregion

        private void RaiseNavigationFailed(string target)
        {
            var handler = NavigationFailed;
            if (handler != null) Dispatch(() => handler(this, target));
        }

        private void Dispatch(Action action)
        {
            Dispatcher dispatcher = Dispatcher;
            if (dispatcher == null) return;

            if (dispatcher.CheckAccess()) action();
            else dispatcher.BeginInvoke(DispatcherPriority.Normal, action);
        }

        private static string GetWindowClass(IntPtr hwnd)
        {
            var sb = new StringBuilder(256);
            int len = NativeMethods.GetClassName(hwnd, sb, sb.Capacity);
            return len > 0 ? sb.ToString(0, len) : string.Empty;
        }
    }
}
