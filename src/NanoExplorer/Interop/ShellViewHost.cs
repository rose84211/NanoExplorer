using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using NanoExplorer.Models;
using NanoExplorer.Services;

namespace NanoExplorer.Interop
{
    /// <summary>
    /// 用 IShellFolder + IShellView 手工托管系统文件视图。
    ///
    /// 与 ExplorerBrowser 的区别：ExplorerBrowser 是封装好的"视图+容器"整体组件，
    /// 本类只创建视图本体，容器部分（导航、激活、尺寸）由我们自己实现。
    /// 优点是不依赖 CLSID_ExplorerBrowser 的 COM 注册，在精简系统上同样可用，
    /// 且自始至终都是系统原生视图（右键菜单、拖放、扩展全部原生）。
    /// </summary>
    /// <summary>后台粘贴（复制 / 移动）完成后的结果。</summary>
    public sealed class PasteCompletedEventArgs : EventArgs
    {
        public bool Success { get; set; }
        public bool Move { get; set; }
        public bool Canceled { get; set; }
        public string Error { get; set; }
    }

    public sealed class ShellViewHost : HwndHost, IShellBrowser
    {
        private const int S_OK = 0;
        private const int S_FALSE = 1;
        private const int E_NOTIMPL = unchecked((int)0x80004001);
        private const int E_FAIL = unchecked((int)0x80004005);

        private IntPtr _hwndHost;
        private IShellView _currentView;
        private IShellFolder _currentFolder;
        private IntPtr _viewHwnd;
        private IntPtr _currentPidl;
        private IntPtr _currentChildPidl;

        private string _parsingName;
        private string _displayName;
        private bool _disposed;

        private readonly NativeMethods.SubclassProc _viewSubclassProc;
        private readonly List<IntPtr> _hookedViews = new List<IntPtr>();

        /// <summary>宿主 Static 的子类化是永久的（跨视图复用），单独记一个标记。</summary>
        private bool _hostSubclassed;



        public ShellViewHost()
        {
            _viewSubclassProc = ViewSubclassProc;
            Focusable = true;
            VerticalAlignment = VerticalAlignment.Stretch;
            HorizontalAlignment = HorizontalAlignment.Stretch;
        }

        public event EventHandler<NavigatedEventArgs> Navigated;

        public event EventHandler<string> NavigationFailed;

        /// <summary>
        /// 用户要求“回上一级”（双击空白、Backspace、视图发来的 SBSP_PARENT）。
        /// 交给标签页处理：盘根的上一级是自绘的“此电脑”，不能直接在这里导航。
        /// </summary>
        public event EventHandler UpRequested;

        /// <summary>鼠标侧键 / 原生视图请求的后退、前进。交给标签页走统一历史栈。</summary>
        public event EventHandler BackRequested;
        public event EventHandler ForwardRequested;

        public bool DoubleClickBlankToGoUp { get; set; } = true;

        private bool _darkMode;

        /// <summary>当前主题（亮色 / 深色 / 护眼绿）。_darkMode 只是它派生的"是否深色"。</summary>
        private ThemeKind _themeKind = ThemeKind.Light;

        /// <summary>文件区查看方式（超大图标 / 大图标 / … / 详细信息），全目录统一。</summary>
        private FileViewMode _viewMode = FileViewMode.MediumIcons;

        /// <summary>文件列表字号（DIP，与 WPF 的 FontSize 同一口径）。</summary>
        private double _listFontSize = 12.0;

        /// <summary>交给系统列表控件的字体句柄（换字体时旧的要自己删）。</summary>
        private IntPtr _listFont;

        /// <summary>上一次真正下发过字体的列表窗口与字号，用来跳过重复下发。</summary>
        private IntPtr _fontTarget;
        private int _fontPixels;

        /// <summary>
        /// 主题补刷 / 查看方式补校的定时器。必须是"一个字段、重新计时"，不能每次新建：
        /// 建视图时 <see cref="ApplyViewMode"/> 和 <see cref="CreateViewCore"/> 各会调一次
        /// <see cref="ApplyDarkModeLater"/>，每次新建定时器就叠成两三组同时跑，
        /// 每组末尾还各强制整块重绘一次 —— 用户看到的就是"打开后过一两秒列表闪一下"。
        /// </summary>
        private DispatcherTimer _themeTimer;
        private DispatcherTimer _viewModeTimer;

        /// <summary>上一次真正发给视图窗口的客户区尺寸，用来跳过同尺寸的重复 SetWindowPos。</summary>
        private int _lastViewWidth = -1;
        private int _lastViewHeight = -1;

        /// <summary>最近一次切换查看方式失败的原因（自检日志用）。</summary>
        public string LastViewModeError { get; private set; }

        /// <summary>
        /// 文件区查看方式。切换会立刻作用到当前视图，之后新建的目录也沿用，
        /// 因此不需要每个目录单独记一份。
        /// </summary>
        public FileViewMode ViewMode
        {
            get { return _viewMode; }
            set
            {
                if (_viewMode == value) return;
                _viewMode = value;
                ApplyViewMode();
            }
        }

        /// <summary>
        /// 文件列表（含列标题）的字号，跟随软件设置里的字号一起变。
        /// 系统文件视图不是 WPF 控件，DynamicResource 管不到它，
        /// 只能给它换一个按比例算好的 HFONT。
        /// </summary>
        public double ListFontSize
        {
            get { return _listFontSize; }
            set
            {
                if (value < 6.0) value = 6.0;
                if (Math.Abs(_listFontSize - value) < 0.01) return;
                _listFontSize = value;
                ApplyListFont();
            }
        }

        /// <summary>
        /// 把当前查看方式下发给系统视图。
        /// 返回 false 表示该视图不支持（例如虚拟目录），此时保持原样即可。
        /// </summary>
        public bool ApplyViewMode()
        {
            LastViewModeError = null;
            if (_currentView == null) return false;

            try
            {
                var folderView = _currentView as IFolderView;
                if (folderView == null)
                {
                    LastViewModeError = "视图不支持 IFolderView";
                    return false;
                }

                bool ok;
                if (!FileViewModes.IsIconMode(_viewMode))
                {
                    uint mode = FileViewModes.ToFolderViewMode(_viewMode);
                    int hr = folderView.SetCurrentViewMode(mode);
                    ok = hr == 0;
                    if (!ok) LastViewModeError = "SetCurrentViewMode(0x" + mode.ToString("X") + ") 0x" + hr.ToString("X8");
                }
                else
                {
                    // FOLDERVIEWMODE 里三种图标视图是同一个值，边长另外传
                    folderView.SetCurrentViewMode(ShellViewConstants.FVM_ICON);

                    int size = ScaledIconSize();
                    var folderView2 = _currentView as IFolderView2;
                    if (folderView2 == null)
                    {
                        // 老式视图没有这个接口：至少是图标视图，只是尺寸由系统定
                        LastViewModeError = "视图不支持 IFolderView2，图标尺寸沿用系统默认";
                        ok = true;
                    }
                    else
                    {
                        int hr = folderView2.SetViewModeAndIconSize(FolderLogicalViewMode.Icons, size);
                        ok = hr == 0;
                        if (!ok) LastViewModeError = "SetViewModeAndIconSize(" + size + ") 0x" + hr.ToString("X8");
                    }
                }

                UpdateHeaderVisibility();

                // 切视图模式后列表控件可能被重建，主题 / 字体 / 颜色都要补一遍
                ApplyTheme(_themeKind);
                ApplyListFont();
                ApplyDarkModeLater();

                if (App.DiagnosticsEnabled)
                {
                    uint current = 0;
                    folderView.GetCurrentViewMode(out current);
                    App.Diag("视图模式: 目标=" + FileViewModes.ToKey(_viewMode) +
                             " 实际=0x" + current.ToString("X") +
                             " 表头可见=" + IsHeaderVisible() +
                             " ok=" + ok + " 说明=" + (LastViewModeError ?? "-"));
                }


                return ok;
            }
            catch (Exception ex)
            {
                LastViewModeError = ex.Message;
                return false;
            }
        }

        /// <summary>图标边长（像素）。IFolderView2 只接受 16~256，超过上限会被拒。</summary>
        private int ScaledIconSize()
        {
            int size = ScaleByDpi(FileViewModes.IconSize(_viewMode));
            if (size < 16) size = 16;
            if (size > 256) size = 256;
            return size;
        }

        /// <summary>
        /// 图标 / 列表 / 平铺视图里那行列标题（名称、修改日期…）应该收起来。
        ///
        /// 这列标题是 ListView 自己的子窗口（SysHeader32），切视图模式时
        /// DefView 只改了 ListView 的样式，没把它收掉，于是图标模式顶上白挂一行表头。
        /// ListView 铺满整个视图区，所以直接隐藏它不会留下空白带，条目会自动上移。
        ///
        /// 注意别在这里顺手去重排 DefView：一重排 DefView 就会把表头重新显示出来。
        /// </summary>
        private bool UpdateHeaderVisibility()
        {
            if (_viewHwnd == IntPtr.Zero) return false;

            IntPtr header = FindChildByClass(_viewHwnd, "SysHeader32");
            if (header == IntPtr.Zero) return false;

            bool show = _viewMode == FileViewMode.Details;
            if (show == NativeMethods.IsWindowVisible(header)) return false;

            NativeMethods.ShowWindow(header, show ? NativeMethods.SW_SHOW : NativeMethods.SW_HIDE);

            // 这里不能带擦背景：ShowWindow 已经让表头那一带失效了，再整块擦一遍
            // 会让下面的列表条目一起消失再出现（切视图模式时的一下白闪）。
            IntPtr list = NativeMethods.GetParent(header);
            if (list != IntPtr.Zero) NativeMethods.InvalidateRect(list, IntPtr.Zero, false);

            // 从图标视图切回详细信息时补一次重排，让列表把表头让出来
            if (show) RelayoutView();

            return true;
        }

        /// <summary>
        /// 让 DefView 重新摆一遍子窗口（列表、表头、滚动条）。
        /// 尺寸不变时系统不会发 WM_SIZE，所以先矮 1 像素再还原。
        /// 目前只在"切回详细信息"后补一次，让表头拿回自己的高度。
        /// </summary>
        private void RelayoutView()
        {
            if (_viewHwnd == IntPtr.Zero || _hwndHost == IntPtr.Zero) return;

            NativeRect rc;
            if (!NativeMethods.GetClientRect(_hwndHost, out rc)) return;
            if (rc.Width <= 2 || rc.Height <= 2) return;

            const uint flags = NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE;

            NativeMethods.SetWindowPos(_viewHwnd, IntPtr.Zero, 0, 0,
                rc.Width, rc.Height - 1, flags);
            NativeMethods.SetWindowPos(_viewHwnd, IntPtr.Zero, 0, 0,
                rc.Width, rc.Height, flags);
        }
        private bool IsHeaderVisible()
        {
            if (_viewHwnd == IntPtr.Zero) return false;
            IntPtr header = FindChildByClass(_viewHwnd, "SysHeader32");
            return header != IntPtr.Zero && NativeMethods.IsWindowVisible(header);
        }

        /// <summary>
        /// 视图刚建好时系统还会把"上次浏览这个目录时的视图设置"读回来盖掉我们的选择，
        /// 所以隔几个时间点补校一次，读回来一致就停（最多四次，避免和系统拉锯）。
        ///
        /// 同样只有一个定时器：连续快速切目录时，上一轮的补校绝不能落到新视图上——
        /// 那会再下发一次 SetCurrentViewMode，整个列表重排一遍，看起来就是闪。
        /// </summary>
        private void EnsureViewModeLater()
        {
            StopTimer(ref _viewModeTimer);

            var delays = new[] { 90, 280, 700, 1500 };
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delays[0]) };
            _viewModeTimer = timer;

            int step = 0;
            timer.Tick += (s, e) =>
            {
                step++;

                if (!IsViewModeApplied()) ApplyViewMode();

                if (IsViewModeApplied() || step >= delays.Length)
                {
                    timer.Stop();
                    if (ReferenceEquals(_viewModeTimer, timer)) _viewModeTimer = null;
                    return;
                }

                timer.Interval = TimeSpan.FromMilliseconds(delays[step]);
            };

            timer.Start();
        }

        /// <summary>读回当前视图状态，判断查看方式是否真的落地了。</summary>
        private bool IsViewModeApplied()
        {
            if (_currentView == null) return false;

            try
            {
                var folderView = _currentView as IFolderView;
                if (folderView == null) return false;

                uint mode;
                if (folderView.GetCurrentViewMode(out mode) != 0) return false;

                if (mode != FileViewModes.ToFolderViewMode(_viewMode)) return false;
                if (!FileViewModes.IsIconMode(_viewMode)) return true;

                var folderView2 = _currentView as IFolderView2;
                if (folderView2 == null) return true;

                FolderLogicalViewMode logical;
                int size;
                if (folderView2.GetViewModeAndIconSize(out logical, out size) != 0) return true;

                return logical != FolderLogicalViewMode.Icons ||
                       Math.Abs(size - ScaledIconSize()) <= 2;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>DIP → 物理像素（进程是 Per-Monitor DPI 感知，GDI 也吃物理像素）。</summary>
        private int ScaleByDpi(int dip)
        {
            int dpi = 96;

            try
            {
                IntPtr hwnd = _hwndHost != IntPtr.Zero ? _hwndHost : _viewHwnd;
                if (hwnd != IntPtr.Zero)
                {
                    uint current = NativeMethods.GetDpiForWindow(hwnd);
                    if (current >= 72 && current <= 480) dpi = (int)current;
                }
            }
            catch (Exception) { }

            return (int)Math.Round(dip * dpi / 96.0);
        }

        /// <summary>
        /// 给系统文件列表换字号。
        ///
        /// 列表和列标题是两个不同的窗口（SysListView32 / SysHeader32），
        /// 两边都要设，否则会出现"文件名变大了、表头还是小字"的错位。
        /// </summary>
        public bool ApplyListFont()
        {
            if (_viewHwnd == IntPtr.Zero) return false;

            IntPtr list = FindChildByClass(_viewHwnd, "SysListView32");
            if (list == IntPtr.Zero) return false;

            int pixels = ScaleByDpi((int)Math.Round(_listFontSize));
            if (pixels < 8) pixels = 8;

            // 同一个列表 + 同一个字号就不再下发：WM_SETFONT 会触发整块重排重绘，
            // "补刷"每轮都来一次的话界面上看到的就是抖。
            if (list == _fontTarget && pixels == _fontPixels) return false;

            var logFont = new LogFont
            {
                Height = -pixels,
                Weight = NativeMethods.FW_NORMAL,
                CharSet = NativeMethods.DEFAULT_CHARSET,
                OutPrecision = NativeMethods.OUT_DEFAULT_PRECIS,
                ClipPrecision = NativeMethods.CLIP_DEFAULT_PRECIS,
                Quality = NativeMethods.CLEARTYPE_QUALITY,
                PitchAndFamily = (byte)(NativeMethods.DEFAULT_PITCH | NativeMethods.FF_DONTCARE),
                FaceName = "Microsoft YaHei UI"
            };

            IntPtr font = NativeMethods.CreateFontIndirect(ref logFont);
            if (font == IntPtr.Zero) return false;

            try
            {
                NativeMethods.SendMessage(list, NativeMethods.WM_SETFONT, font, (IntPtr)1);

                IntPtr header = FindChildByClass(_viewHwnd, "SysHeader32");
                if (header != IntPtr.Zero)
                {
                    NativeMethods.SendMessage(header, NativeMethods.WM_SETFONT, font, (IntPtr)1);
                }

                _fontTarget = list;
                _fontPixels = pixels;

                NativeMethods.InvalidateRect(list, IntPtr.Zero, true);
            }
            finally
            {
                // 控件已经切到新字体，旧句柄可以回收了
                if (_listFont != IntPtr.Zero) NativeMethods.DeleteObject(_listFont);
                _listFont = font;
            }

            return true;
        }


        /// <summary>
        /// 让系统文件视图跟随明暗主题。走 uxtheme 的未文档化接口：
        /// SetPreferredAppMode(ForceDark) 决定整个进程的默认主题取向，
        /// AllowDarkModeForWindow + DarkMode_Explorer 把取向落到具体窗口上。
        /// 任何一个接口不存在都只是"保持系统默认外观"，绝不抛异常。
        /// </summary>
        public void ApplyTheme(ThemeKind kind)
        {
            bool dark = kind == ThemeKind.Dark;
            bool changed = _themeKind != kind;
            _themeKind = kind;
            _darkMode = dark;

            try
            {
                // #135 = SetPreferredAppMode：0 默认 / 1 允许暗色 / 2 强制暗色
                NativeMethods.SetPreferredAppMode(dark ? 2 : 0);
                NativeMethods.FlushMenuThemes();
            }
            catch (Exception) { }

            ApplyThemeRecursive(_hwndHost, dark);
            ApplyThemeRecursive(_viewHwnd, dark);
            ApplyListTheme();

            if (changed) RepaintViews();
        }

        /// <summary>
        /// 视图的子窗口（列标题、滚动条）不是一次建齐的：CreateViewWindow 返回后
        /// defview 还会陆续创建控件，晚创建的控件拿不到我们设置的主题。
        /// 这里在几个时间点补刷一遍，比一直轮询便宜。
        ///
        /// 全程去重 + 只在真改过东西时补一次"不擦背景"的重绘：补刷本身不该让人看见。
        /// </summary>
        private void ApplyDarkModeLater()
        {
            StopTimer(ref _themeTimer);

            var delays = new[] { 60, 200, 600, 1200 };
            var timer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(delays[0])
            };
            _themeTimer = timer;

            int step = 0;
            timer.Tick += (s, e) =>
            {
                bool changed = ApplyThemeRecursive(_hwndHost, _darkMode);
                changed |= ApplyThemeRecursive(_viewHwnd, _darkMode);
                changed |= ApplyListTheme();
                changed |= ApplyListFont();
                changed |= UpdateHeaderVisibility();

                step++;
                if (step >= delays.Length)
                {
                    timer.Stop();
                    if (ReferenceEquals(_themeTimer, timer)) _themeTimer = null;

                    // 这一轮什么都没变 -> 完全不碰绘制，避免"打开后闪一下"。
                    // 真变了（新控件刚建出来、刚套上主题）也只需要重画，不需要先擦背景：
                    // 擦一下再画就是白闪的来源。
                    if (changed) InvalidateViews();
                    return;
                }
                timer.Interval = TimeSpan.FromMilliseconds(delays[step]);
            };

            timer.Start();
        }

        /// <summary>停掉并丢掉一个补刷定时器（导航、重建视图、释放时必须调用）。</summary>
        private static void StopTimer(ref DispatcherTimer timer)
        {
            if (timer == null) return;
            try { timer.Stop(); } catch (Exception) { }
            timer = null;
        }

        /// <summary>
        /// 让宿主 / 视图整块重画一次，但**不擦背景**。
        ///
        /// 带 RDW_ERASE 的话每个窗口先填一遍底再画内容，列表条目会整片消失再出现，
        /// 就是用户看到的那种闪。不擦背景时列表用双缓冲离屏重画，画完一次贴出。
        /// </summary>
        private void InvalidateViews()
        {
            InvalidateNoErase(_hwndHost);
            InvalidateNoErase(_viewHwnd);
        }

        private static void InvalidateNoErase(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;

            try
            {
                NativeMethods.RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero,
                    NativeMethods.RedrawInvalidate | NativeMethods.RedrawAllChildren);
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 文件区底色 / 字色（COLORREF = 0x00BBGGRR）。
        ///
        /// 取值必须和"名称列"一致，原因见 ListBackground 的注释：
        /// 暗色 #232427、亮色纯白 #FFFFFF。
        /// </summary>
        private const int DarkListBackground = 0x00272423;   // #232427
        private const int LightListBackground = 0x00FFFFFF;  // #FFFFFF
        private const int GreenListBackground = 0x00CCEDC7;  // #C7EDCC 豆沙绿
        private const int DarkListForeground = 0x00EDEAE8;   // #E8EAED
        private const int LightListForeground = 0x00000000;
        private const int GreenListForeground = 0x0024331E;  // #1E3324
        private const int GreenHeaderBackground = 0x00B9DDB4; // #B4DDB9

        private int ListBackground
        {
            get
            {
                return _themeKind == ThemeKind.Dark ? DarkListBackground
                    : _themeKind == ThemeKind.Green ? GreenListBackground
                    : LightListBackground;
            }
        }

        private int ListForeground
        {
            get
            {
                return _themeKind == ThemeKind.Dark ? DarkListForeground
                    : _themeKind == ThemeKind.Green ? GreenListForeground
                    : LightListForeground;
            }
        }

        // WM_ERASEBKGND 在 hover / 滚动重绘时高频触发。底色只有明暗两种固定色，
        // 每次都 CreateSolidBrush + DeleteObject 会白白制造大量 GDI 对象、拖慢重绘。
        // 缓存成静态画刷，进程生命周期内复用（句柄由系统随进程回收）。
        private static readonly IntPtr[] _bgBrushes = new IntPtr[3];

        private IntPtr BackgroundBrush
        {
            get
            {
                int slot = (int)_themeKind;
                if (slot < 0 || slot >= _bgBrushes.Length) slot = 0;
                IntPtr brush = _bgBrushes[slot];
                if (brush == IntPtr.Zero)
                {
                    brush = NativeMethods.CreateSolidBrush(ListBackground);
                    _bgBrushes[slot] = brush;
                }
                return brush;
            }
        }

        /// <summary>已经上过色的列表窗口 + 当时用的颜色，用来避免重复下发、重复重绘。</summary>
        private IntPtr _themedList = IntPtr.Zero;
        private ThemeKind _themedListKind;

        /// <summary>
        /// 当前的系统列表窗口（SysListView32）和它所在的 DefView。
        /// 擦背景 / 打印客户区这两条消息要按"是谁"分开处理，见 ViewSubclassProc。
        /// </summary>
        private IntPtr _listHwnd;
        private IntPtr _defViewHwnd;

        /// <summary>
        /// 列表下一次擦背景要真填一次（新建视图、切主题时屏幕上还是旧颜色）。
        /// 平时一律不回填：回填发生在窗口 DC 上，会和双缓冲的那次贴出错开一帧。
        /// </summary>
        private bool _listEraseOnce = true;


        private const int LVM_SETBKCOLOR = 0x1001;
        private const int LVM_SETEXTENDEDLISTVIEWSTYLE = 0x1036;
        private const int LVM_GETEXTENDEDLISTVIEWSTYLE = 0x1037;
        private const int LVS_EX_TRANSPARENTBKGND = 0x00400000;
        // 双缓冲：开了以后列表在离屏位图上画完再整体贴出，滚动时不再一行行擦了画，
        // 暗色主题下自绘多、这种现象尤其明显——用户报的"滚动闪烁"就是这个。
        private const int LVS_EX_DOUBLEBUFFER = 0x00010000;
        private const int LVM_SETTEXTCOLOR = 0x1024;
        private const int LVM_SETTEXTBKCOLOR = 0x1026;

        /// <summary>窗口类名 → 第一个匹配的后代窗口。</summary>
        private static IntPtr FindChildByClass(IntPtr parent, string className)
        {
            IntPtr found = IntPtr.Zero;

            NativeMethods.EnumChildWindows(parent, (child, lParam) =>
            {
                if (string.Equals(NativeMethods.GetClassName(child), className, StringComparison.Ordinal))
                {
                    found = child;
                    return false;   // 找到就停
                }
                return true;
            }, IntPtr.Zero);

            return found;
        }

        /// <summary>
        /// 给文件列表上色。
        ///
        /// 系统文件列表是经典 SysListView32（报表模式），不是 XAML/DirectUI，
        /// 底色、字色都是 ListView 的常规颜色，用 LVM_SET*COLOR 下发即可，
        /// 不依赖 uxtheme 的未文档化暗色开关。顺带给窗口套主题，滚动条也一起变。
        ///
        /// 只下发颜色、不自己擦背景：真正擦的时候由 ViewSubclassProc 里的
        /// WM_ERASEBKGND 统一填成同一个色（列表、DefView、宿主窗口都接管了）。
        /// </summary>
        private bool ApplyListTheme()
        {
            if (_viewHwnd == IntPtr.Zero) return false;

            IntPtr list = FindChildByClass(_viewHwnd, "SysListView32");
            if (list == IntPtr.Zero) return false;

            // 同一个列表 + 同一个主题就不重复下发：SetWindowTheme 每次都会触发
            // 整块 WM_THEMECHANGED 重绘，重复调用看起来就是"一直在闪"。
            if (list == _themedList && _themedListKind == _themeKind) return false;

            try
            {
                // 先套主题（滚动条走主题），再下发颜色，顺序反了会被主题重绘覆盖。
                //
                // 这里必须和 ThemeForWindow 给出的一致（DarkMode_ItemsView）：
                // DarkMode_Explorer 只覆盖滚动条一类外壳控件，名称列的 item 背景
                // 仍按亮色画成白底，结果就是"第一列白、其余列深"的怪样子。
                NativeMethods.AllowDarkModeForWindow(list, _darkMode);
                NativeMethods.SetWindowTheme(list, _darkMode ? "DarkMode_ItemsView" : "Explorer", null);
            }
            catch (Exception) { }

            _themedList = list;
            _themedListKind = _themeKind;
            _listHwnd = list;

            // 切主题时屏幕上留的还是旧底色，这一次必须真填（见 ViewSubclassProc 的
            // WM_ERASEBKGND 分支）；填完以后就交回给双缓冲的 WM_PAINT 一次贴出。
            _listEraseOnce = true;

            try
            {
                NativeMethods.SendMessage(list, LVM_SETBKCOLOR, IntPtr.Zero, new IntPtr(ListBackground));
                NativeMethods.SendMessage(list, LVM_SETTEXTCOLOR, IntPtr.Zero, new IntPtr(ListForeground));
                NativeMethods.SendMessage(list, LVM_SETTEXTBKCOLOR, IntPtr.Zero, new IntPtr(ListBackground));

                // 背景透明，交给父窗口（DefView）擦。
                //
                // 名称列（第一列）不是列表画的，是 DefView 按自己的主题整列填的：
                // 不开这个样式时它一律填白（暗色下白得刺眼），开了以后它才跟着主题走。
                // 父窗口的 WM_ERASEBKGND 由我们填成同一个颜色，两边就对上了。
                // 同时开 LVS_EX_DOUBLEBUFFER：列表在离屏位图上画完再整体贴出，
                // 滚动 / 重绘时不会再逐行擦背景，暗色主题下的闪烁随之消失。
                // 注意顺序：下发 LVM_SETBKCOLOR 会把透明背景重置掉，必须放在后面。
                int exStyle = LVS_EX_TRANSPARENTBKGND | LVS_EX_DOUBLEBUFFER;
                NativeMethods.SendMessage(list, LVM_SETEXTENDEDLISTVIEWSTYLE,
                    new IntPtr(exStyle), new IntPtr(exStyle));

                // 带 erase：让上面置的 _listEraseOnce 有机会真填一次新底色。
                NativeMethods.InvalidateRect(list, IntPtr.Zero, true);
            }
            catch (Exception) { }

            return true;
        }

        /// <summary>主题切换后强制重画：不重画的话列表背景还留着切换前的像素。</summary>
        private void RepaintViews()
        {
            RepaintWindow(_hwndHost);
            RepaintWindow(_viewHwnd);
        }

        /// <summary>
        /// 用缓存的画刷把 hwnd 的客户区填成当前底色，返回是否画了。
        ///
        /// 两个调用点：WM_ERASEBKGND（列表第一次 / 切主题那一次要真填）、
        /// WM_PRINTCLIENT（列表开着 LVS_EX_TRANSPARENTBKGND 时向父窗口要背景）。
        /// DC 自带裁剪区，给整块客户区也只会画到该画的地方。
        /// </summary>
        private bool FillClientArea(IntPtr hwnd, IntPtr hdc)
        {
            if (hdc == IntPtr.Zero) return false;

            try
            {
                NativeRect area;
                if (!NativeMethods.GetClientRect(hwnd, out area)) return false;
                if (area.Width <= 0 || area.Height <= 0) return false;

                // 用缓存画刷：hover / 滚动时这条路径来得很密，不能每次都建/销 GDI 对象。
                NativeMethods.FillRect(hdc, ref area, BackgroundBrush);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void RepaintWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;

            try
            {
                NativeMethods.RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero,
                    NativeMethods.RedrawInvalidate | NativeMethods.RedrawErase |
                    NativeMethods.RedrawAllChildren | NativeMethods.RedrawFrame);
                NativeMethods.InvalidateRect(hwnd, IntPtr.Zero, true);
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 已经套过主题的窗口 → 当时的明暗状态。
        ///
        /// SetWindowTheme 每调一次都会给控件发 WM_THEMECHANGED 让它整块重画，
        /// 而"补刷"要跑四轮。不去重的话同一块区域一秒内被擦画好几次，
        /// 看起来就是持续闪烁。缓存按窗口句柄记，视图重建（句柄变了）自然会重刷。
        /// </summary>
        private readonly Dictionary<IntPtr, bool> _themed = new Dictionary<IntPtr, bool>();

        private bool ApplyThemeRecursive(IntPtr hwnd, bool dark)
        {
            if (hwnd == IntPtr.Zero) return false;

            string theme = dark ? "DarkMode_Explorer" : "Explorer";

            bool changed = ApplyThemeOne(hwnd, theme, dark);

            NativeMethods.EnumChildWindows(hwnd, (child, lParam) =>
            {
                if (ApplyThemeOne(child, theme, dark)) changed = true;
                return true;
            }, IntPtr.Zero);

            return changed;
        }

        private bool ApplyThemeOne(IntPtr hwnd, string theme, bool dark)
        {
            if (hwnd == IntPtr.Zero) return false;

            bool applied;
            if (_themed.TryGetValue(hwnd, out applied) && applied == dark) return false;

            try
            {
                NativeMethods.AllowDarkModeForWindow(hwnd, dark);
                NativeMethods.SetWindowTheme(hwnd, ThemeForWindow(hwnd, theme), null);
                _themed[hwnd] = dark;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 系统视图里不同控件的暗色主题名不一样：列标题 / 列表要用 DarkMode_ItemsView，
        /// 只给 DarkMode_Explorer 的话表头会保持白底，跟下面的深色列表拼出一道白条。
        /// </summary>
        private static string ThemeForWindow(IntPtr hwnd, string fallback)
        {
            string cls = NativeMethods.GetClassName(hwnd);
            if (string.IsNullOrEmpty(cls)) return fallback;

            switch (cls)
            {
                case "SysHeader32":
                case "SysListView32":
                case "SysTreeView32":
                    return fallback == "Explorer" ? "Explorer" : "DarkMode_ItemsView";
                default:
                    return fallback;
            }
        }

        public string CurrentParsingName { get { return _parsingName; } }

        public string CurrentDisplayName { get { return _displayName; } }

        public IntPtr ViewWindowHandle { get { return _viewHwnd; } }

        /// <summary>宿主窗口句柄（自检用：确认原生视图没有越界盖住 WPF 侧栏）。</summary>
        public IntPtr HostWindowHandle { get { return _hwndHost; } }

        /// <summary>重新把视图对齐到宿主客户区（弹层开关、布局变化后调用）。</summary>
        public void SyncSize()
        {
            ResizeView();
        }

        /// <summary>最近一次导航失败的原因，供 UI 直接显示给用户。</summary>
        public string LastError { get; private set; }

        /// <summary>让上层（TabModel）能把"不支持的路径"这类原因写进 LastError。</summary>
        internal void ReportError(string message)
        {
            LastError = message;
        }

        private string _statusText;

        /// <summary>系统视图回报的状态文字（例如悬停条目的提示），显示在状态栏。</summary>
        public string StatusText { get { return _statusText; } }

        public event EventHandler StatusTextChanged;

        public bool IsBrowserReady
        {
            get { return _hwndHost != IntPtr.Zero && !_disposed; }
        }

        #region HwndHost

        protected override HandleRef BuildWindowCore(HandleRef hwndParent)
        {
            int width = ActualWidth > 1 ? (int)ActualWidth : 800;
            int height = ActualHeight > 1 ? (int)ActualHeight : 600;

            // 注意：这里不能加 WS_EX_COMPOSITED。实测在 HwndHost 上重建/reparent 时
            // CreateWindowEx 会失败（"无法创建视图宿主窗口"，文件区整个没了）。
            // 切目录白闪改用 WM_SETREDRAW 冻结重绘解决（见 CreateViewForPidl）。
            _hwndHost = NativeMethods.CreateWindowEx(
                0, "static", string.Empty,
                NativeMethods.WS_CHILD | NativeMethods.WS_VISIBLE |
                NativeMethods.WS_CLIPCHILDREN | NativeMethods.WS_CLIPSIBLINGS,
                0, 0, width, height, hwndParent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

            if (_hwndHost == IntPtr.Zero)
                throw new InvalidOperationException("无法创建视图宿主窗口。");

            // HwndHost 可能被隐藏后再次显示（例如从“此电脑”切回目录视图），
            // 窗口会重建，所以这里要把“已释放”标记清掉，让实例能复活。
            _disposed = false;

            // 立刻上色 + 挂子类，不等第一次导航。
            //
            // 以前是等 CreateViewCore → HookViewWindows 才挂，于是"窗口刚建好、还没导航"
            // 的那一小段时间里，宿主还是系统默认的浅色 Static：暗色主题下就是开窗时的
            // 一下白闪（切到"此电脑"再切回来也一样，而且旧代码里 _hostSubclassed
            // 一直保持 true，重建后的宿主根本不会被重新子类化）。
            _hostSubclassed = false;
            TryHook(_hwndHost);
            ApplyThemeRecursive(_hwndHost, _darkMode);

            return new HandleRef(this, _hwndHost);
        }

        protected override void DestroyWindowCore(HandleRef hwnd)
        {
            ReleaseAll();

            // 宿主窗口没了，子类化标记跟着失效；重建时必须重新挂。
            _hostSubclassed = false;

            // 只是窗口被销毁（隐藏 / 移出视觉树），实例本身还要继续用
            _disposed = false;
        }

        protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
        {
            base.OnRenderSizeChanged(sizeInfo);
            ResizeView();
        }

        protected override void OnWindowPositionChanged(Rect rcBoundingBox)
        {
            base.OnWindowPositionChanged(rcBoundingBox);
            ResizeView();
        }

        private void ResizeView()
        {
            if (_viewHwnd == IntPtr.Zero || _hwndHost == IntPtr.Zero) return;

            NativeRect rc;
            if (!NativeMethods.GetClientRect(_hwndHost, out rc)) return;
            if (rc.Width <= 0 || rc.Height <= 0) return;

            // 尺寸没变就别再 SetWindowPos：WPF 在启动 / 开关面板时会连着发好几次
            // 位置变化通知，每次都让 DefView 重排一遍，界面上就是一下一下地闪。
            if (rc.Width == _lastViewWidth && rc.Height == _lastViewHeight)
            {
                // 但是表头可能被系统自己重新显示出来了（图标视图下），所以仍要校对一次
                UpdateHeaderVisibility();
                return;
            }

            _lastViewWidth = rc.Width;
            _lastViewHeight = rc.Height;

            NativeMethods.SetWindowPos(
                _viewHwnd, IntPtr.Zero, 0, 0, rc.Width, rc.Height,
                NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);

            // 改窗口大小会让 DefView 重排一次，顺手把表头重新按模式收放
            // （图标视图下它会把自己重新显示出来）
            UpdateHeaderVisibility();
        }

        #endregion

        #region 导航

        public bool Navigate(string path)
        {
            if (!IsBrowserReady)
            {
                LastError = "视图尚未就绪";
                return false;
            }

            LastError = null;

            string raw = (path ?? string.Empty).Trim();
            if (raw.Length == 0)
            {
                LastError = "请输入要打开的路径";
                return false;
            }

            string normalized = NormalizeTarget(raw);
            int lastHr = 0;

            // 同一个目标可能有多种合法写法（"E:" / "E:\\" / 去掉尾部反斜杠）。
            // SHParseDisplayName 对个别写法会直接失败，所以逐个试，别因为一种写法
            // 不认就告诉用户"找不到"。
            foreach (string candidate in BuildCandidates(normalized))
            {
                IntPtr pidl = IntPtr.Zero;
                try
                {
                    uint attributes;
                    lastHr = NativeMethods.SHParseDisplayName(
                        candidate, IntPtr.Zero, out pidl, 0, out attributes);

                    if (lastHr != 0 || pidl == IntPtr.Zero) continue;

                    if (CreateViewForPidl(pidl)) return true;

                    if (string.IsNullOrEmpty(LastError)) LastError = "无法打开“" + candidate + "”";
                    App.Note("导航失败: 原始=[" + raw + "] 写法=[" + candidate + "] 解析成功但建视图失败: " + LastError);
                    RaiseNavigationFailed(path);
                    return false;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("Navigate failed: " + ex);
                    lastHr = ex.HResult;
                }
                finally
                {
                    if (pidl != IntPtr.Zero) NativeMethods.ILFree(pidl);
                }
            }

            LastError = DescribeFailure(normalized);
            App.Note("导航失败: 原始=[" + raw + "] 规范化=[" + normalized + "] hr=0x" +
                     lastHr.ToString("X8") + " 提示=[" + LastError + "]");
            RaiseNavigationFailed(path);
            return false;
        }

        /// <summary>
        /// 规范化导航目标。
        ///
        /// 关键：在"此电脑"里双击驱动器时，Shell 回传的解析名可能是 "E:"（不带反斜杠）。
        /// 而 "E:" 在 Win32 语义里是"E 盘的当前目录"，不是盘根 —— 一旦该盘没有
        /// 当前目录记录，SHParseDisplayName 就会失败。补上反斜杠才是盘根。
        ///
        /// 另外 Shell 有时会带一对引号（拖放、上下文菜单动词），
        /// 或者用正斜杠（"C:/Windows"），这里一并抹平。
        /// </summary>
        private static string NormalizeTarget(string path)
        {
            string target = (path ?? string.Empty).Trim();
            if (target.Length == 0) return target;

            // 去掉成对的引号："C:\Program Files" → C:\Program Files
            if (target.Length > 1 &&
                ((target[0] == '"' && target[target.Length - 1] == '"') ||
                 (target[0] == '\'' && target[target.Length - 1] == '\'')))
            {
                target = target.Substring(1, target.Length - 2).Trim();
            }

            try
            {
                target = Environment.ExpandEnvironmentVariables(target);
            }
            catch (Exception) { }

            // Shell 命名空间标识（"::{CLSID}"、"shell:..."）不能动分隔符
            if (!target.StartsWith("::", StringComparison.Ordinal) &&
                !target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            {
                target = target.Replace('/', '\\');

                // 盘根的各种写法（"E:"、"E:/"、"E:\\\\"）统一成 "E:\"
                if (target.Length >= 2 && IsDriveLetter(target[0]) && target[1] == ':')
                {
                    bool onlySeparators = true;
                    for (int i = 2; i < target.Length; i++)
                    {
                        if (target[i] != '\\') { onlySeparators = false; break; }
                    }

                    if (onlySeparators) return target.Substring(0, 2) + "\\";
                }
            }

            return target.Trim();
        }

        private static bool IsDriveLetter(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
        }

        /// <summary>同一个目标的若干种合法写法，按优先级从高到低。</summary>
        private static List<string> BuildCandidates(string normalized)
        {
            var list = new List<string>(4);

            if (string.IsNullOrEmpty(normalized)) return list;
            list.Add(normalized);

            string trimmed = normalized.TrimEnd('\\');
            if (trimmed.Length == 0) return list;

            // 盘根（"E:\"）和裸盘符（"E:"）在 Win32 里语义不同，两个都试一遍：
            // 空光驱/未插卡的盘往往只有其中一种能解析成功。
            if (trimmed.Length > 2 || (trimmed.Length == 2 && trimmed[1] == ':'))
            {
                if (!list.Contains(trimmed)) list.Add(trimmed);
            }

            if (!trimmed.StartsWith("::", StringComparison.Ordinal))
            {
                try
                {
                    string full = Path.GetFullPath(normalized);
                    if (!string.IsNullOrEmpty(full) && !list.Contains(full)) list.Add(full);
                }
                catch (Exception) { }
            }

            return list;
        }

        /// <summary>
        /// 把"找不到"细分成用户能自己处理的几种情况：
        /// 盘不存在 / 盘在但没就绪（空光驱、没插卡、网络盘断开）/ 路径确实不存在。
        /// </summary>
        private static string DescribeFailure(string normalized)
        {
            string root = DriveRootOf(normalized);

            if (root != null)
            {
                try
                {
                    var drive = new DriveInfo(root.Substring(0, 2));
                    if (!drive.IsReady)
                    {
                        return root + " 未就绪：可能是空光驱、未插入存储卡，或网络盘未连接";
                    }
                }
                catch (ArgumentException)
                {
                    return "找不到驱动器 " + root + "：这个盘符当前不存在";
                }
                catch (Exception) { }
            }

            return "找不到“" + normalized + "”";
        }

        /// <summary>把 "E:\" / "E:" 归成 "E:\"，其它路径返回 null。</summary>
        private static string DriveRootOf(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length < 2) return null;
            if (!IsDriveLetter(path[0]) || path[1] != ':') return null;
            if (path.Length == 2) return path + "\\";
            if (path.Length == 3 && path[2] == '\\') return path;
            return null;
        }

        /// <summary>
        /// 为"目标目录本身"创建视图。
        ///
        /// 关键点：必须先用 IShellFolder::BindToObject 拿到目标目录自己的 IShellFolder，
        /// 再在它上面 CreateViewObject。早期版本用 SHBindToParent 直接拿父目录去
        /// CreateViewObject，结果视图永远显示上一级内容（地址栏是 C:\Windows，
        /// 列表却是 C:\ 的东西），双击也会落到错误的父目录上。
        /// </summary>
        private bool CreateViewForPidl(IntPtr absolutePidl)
        {
            // 切目录时旧视图先销毁、新视图由 Shell 以系统亮色画出第一帧、再被我们上暗色，
            // 中间这段窗口期会闪一下白（暗色主题尤其明显）。用 WM_SETREDRAW 把宿主窗口
            // 冻结到上色全部完成，再一次性放开重绘——用户只会看到上色后的最终画面。
            // 注意不能用 WS_EX_COMPOSITED：实测 HwndHost 重建/reparent 时 CreateWindowEx 会失败。
            bool frozen = false;
            if (_hwndHost != IntPtr.Zero)
            {
                NativeMethods.SendMessage(_hwndHost, NativeMethods.WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero);
                frozen = true;
            }

            try
            {
                return CreateViewCore(absolutePidl);
            }
            finally
            {
                if (frozen && _hwndHost != IntPtr.Zero && NativeMethods.IsWindow(_hwndHost))
                {
                    NativeMethods.SendMessage(_hwndHost, NativeMethods.WM_SETREDRAW, new IntPtr(1), IntPtr.Zero);
                    // 冻结期间攒下的区域一次性强制重绘，避免放开后留下未刷新的白块。
                    NativeMethods.RedrawWindow(_hwndHost, IntPtr.Zero, IntPtr.Zero,
                        NativeMethods.RedrawInvalidate | NativeMethods.RedrawErase |
                        NativeMethods.RedrawAllChildren | NativeMethods.RedrawFrame);
                }
            }
        }

        /// <summary>真正创建视图的正文（重绘冻结由 CreateViewForPidl 负责）。</summary>
        private bool CreateViewCore(IntPtr absolutePidl)
        {
            DestroyCurrentView();

            IShellFolder folder = BindFolder(absolutePidl);
            if (folder == null)
            {
                LastError = "无法打开该位置";
                return false;
            }

            IntPtr viewPtr;
            Guid iidView = ShellGuids.IID_IShellView;
            int hr = folder.CreateViewObject(_hwndHost, ref iidView, out viewPtr);
            // 只认 FAILED(hr)：控制面板这类虚拟目录会返回 S_FALSE，视图其实照样能建。
            if (hr < 0 || viewPtr == IntPtr.Zero)
            {
                Marshal.FinalReleaseComObject(folder);
                LastError = "该位置不支持文件视图";
                return false;
            }

            var view = (IShellView)Marshal.GetObjectForIUnknown(viewPtr);
            Marshal.Release(viewPtr);

            NativeRect rc;
            NativeMethods.GetClientRect(_hwndHost, out rc);
            if (rc.Width <= 0) rc.Right = 800;
            if (rc.Height <= 0) rc.Bottom = 600;

            var settings = new FolderSettings
            {
                // 建窗口时就用用户选的模式，避免先闪一下图标视图再切过去
                ViewMode = FileViewModes.ToFolderViewMode(_viewMode),
                Flags = ShellViewConstants.FWF_AUTOARRANGE
            };

            IntPtr viewHwnd;
            hr = view.CreateViewWindow(null, ref settings, this, ref rc, out viewHwnd);
            // 这里必须只认 S_OK：控制面板那类 DirectUI 分类视图会返回 S_FALSE，
            // 窗口句柄虽然不为 0，但永远不会画东西（内容区会透出壁纸）。
            if (hr != 0 || viewHwnd == IntPtr.Zero)
            {
                Marshal.FinalReleaseComObject(view);
                Marshal.FinalReleaseComObject(folder);
                LastError = "该位置不支持内嵌显示 (0x" + hr.ToString("X8") + ")";
                return false;
            }

            _currentView = view;
            _currentFolder = folder;
            _viewHwnd = viewHwnd;
            _currentChildPidl = IntPtr.Zero;

            if (_currentPidl != IntPtr.Zero)
            {
                NativeMethods.ILFree(_currentPidl);
                _currentPidl = IntPtr.Zero;
            }

            // 以视图"实际打开"的目录为准读取路径，而不是以用户输入为准。
            // 这样无论是被 Shell 重定向（如"文档"指向 OneDrive）、还是从别处
            // 回调进来，地址栏和历史栈都不会与实际内容错位。
            if (!ReadBackCurrentFolder())
            {
                _currentPidl = NativeMethods.ILClone(absolutePidl);
                _parsingName = NativeMethods.GetNameFromIDList(absolutePidl, Sigdn.DesktopAbsoluteParsing);
                _displayName = NativeMethods.GetNameFromIDList(absolutePidl, Sigdn.NormalDisplay);
            }

            try
            {
                view.UIActivate(ShellViewConstants.SVUIA_ACTIVATE_FOCUS);
            }
            catch (Exception) { }

            ResizeView();
            HookViewWindows(viewHwnd);
            ApplyTheme(_themeKind);
            ApplyListFont();
            ApplyViewMode();
            ApplyDarkModeLater();
            EnsureViewModeLater();
            RaiseNavigated();

            return true;
        }

        /// <summary>取得绝对 PIDL 所对应目录自己的 IShellFolder。</summary>
        private IShellFolder BindFolder(IntPtr absolutePidl)
        {
            IntPtr desktopPtr;
            if (NativeMethods.SHGetDesktopFolder(out desktopPtr) != 0 || desktopPtr == IntPtr.Zero)
                return null;

            IShellFolder desktop = null;
            try
            {
                desktop = (IShellFolder)Marshal.GetObjectForIUnknown(desktopPtr);
            }
            finally
            {
                Marshal.Release(desktopPtr);
            }

            // 空 PIDL 表示桌面自身，直接复用 desktop 实例（此处 +1 交给调用方释放）。
            if (absolutePidl == IntPtr.Zero || Marshal.ReadInt16(absolutePidl) == 0)
            {
                return desktop;
            }

            IntPtr folderPtr;
            Guid iidFolder = ShellGuids.IID_IShellFolder;
            int hr = desktop.BindToObject(absolutePidl, IntPtr.Zero, ref iidFolder, out folderPtr);
            Marshal.FinalReleaseComObject(desktop);

            if (hr != 0 || folderPtr == IntPtr.Zero) return null;

            var folder = (IShellFolder)Marshal.GetObjectForIUnknown(folderPtr);
            Marshal.Release(folderPtr);
            return folder;
        }

        /// <summary>从已创建的视图反查它真正显示的目录。</summary>
        private bool ReadBackCurrentFolder()
        {
            if (_currentView == null) return false;

            var folderView = _currentView as IFolderView;
            if (folderView == null) return false;

            IntPtr persistPtr = IntPtr.Zero;
            try
            {
                Guid iid = ShellGuids.IID_IPersistFolder2;
                if (folderView.GetFolder(ref iid, out persistPtr) != 0 || persistPtr == IntPtr.Zero)
                    return false;

                var persist = (IPersistFolder2)Marshal.GetObjectForIUnknown(persistPtr);
                try
                {
                    IntPtr curPidl;
                    if (persist.GetCurFolder(out curPidl) != 0 || curPidl == IntPtr.Zero) return false;

                    try
                    {
                        string parsing = NativeMethods.GetNameFromIDList(curPidl, Sigdn.DesktopAbsoluteParsing);
                        string display = NativeMethods.GetNameFromIDList(curPidl, Sigdn.NormalDisplay);
                        if (string.IsNullOrEmpty(parsing)) return false;

                        _currentPidl = NativeMethods.ILClone(curPidl);
                        _parsingName = parsing;
                        _displayName = string.IsNullOrEmpty(display) ? parsing : display;
                        return true;
                    }
                    finally
                    {
                        NativeMethods.ILFree(curPidl);
                    }
                }
                finally
                {
                    Marshal.FinalReleaseComObject(persist);
                }
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (persistPtr != IntPtr.Zero) Marshal.Release(persistPtr);
            }
        }

        private void DestroyCurrentView()
        {
            // 先把补刷定时器停掉：视图马上就没了，它们再触发就只会作用到新视图上
            // （重建主题、重发 SetWindowTheme / SetCurrentViewMode），白白多闪几下。
            StopTimer(ref _themeTimer);
            StopTimer(ref _viewModeTimer);

            RemoveViewHooks();

            if (_currentView != null)
            {
                try { _currentView.DestroyViewWindow(); }
                catch (Exception) { }
                try { Marshal.FinalReleaseComObject(_currentView); }
                catch (Exception) { }
                _currentView = null;
            }

            if (_currentFolder != null)
            {
                try { Marshal.FinalReleaseComObject(_currentFolder); }
                catch (Exception) { }
                _currentFolder = null;
            }

            _viewHwnd = IntPtr.Zero;
            _currentChildPidl = IntPtr.Zero;
            _lastViewWidth = -1;
            _lastViewHeight = -1;

            if (_listFont != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(_listFont);
                _listFont = IntPtr.Zero;
            }
        }

        public bool NavigateUp()
        {
            if (_currentPidl == IntPtr.Zero) return false;

            string parent = GetParentPath();
            if (string.IsNullOrEmpty(parent)) return false;
            return Navigate(parent);
        }

        /// <summary>当前目录的上一级（盘根会给出“此电脑”的 CLSID）。</summary>
        public string ParentParsingName { get { return GetParentPath(); } }

        /// <summary>把“回上一级”的请求转出去；没有订阅者时退回内部导航。</summary>
        private void RequestGoUp()
        {
            var handler = UpRequested;
            if (handler != null)
            {
                handler(this, EventArgs.Empty);
                return;
            }

            NavigateUp();
        }

        /// <summary>把鼠标侧键 / 视图的后退请求转给标签页的历史栈。</summary>
        private void RequestGoBack()
        {
            App.Diag("收到后退请求(鼠标侧键/视图)");
            var handler = BackRequested;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        /// <summary>把鼠标侧键 / 视图的前进请求转给标签页的历史栈。</summary>
        private void RequestGoForward()
        {
            App.Diag("收到前进请求(鼠标侧键/视图)");
            var handler = ForwardRequested;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        /// <summary>
        /// 处理一次鼠标侧键（去抖后延后到消息处理结束再做导航）。
        ///
        /// 为什么延后：Navigate 会重建系统视图，也就是把"正在派发这条鼠标消息的那个窗口"
        /// 及其子类过程一起拆掉。在它的调用栈还没退出来的时候拆窗口，
        /// 后续消息会落到已经销毁的控件上，表现为前进后退时灵时不灵、或跳到奇怪的位置。
        /// </summary>
        private void HandleSideKey(bool back)
        {
            if (!Services.SideKeyGuard.TryAccept(back)) return;

            App.Diag(back ? "鼠标侧键后退(文件区)" : "鼠标侧键前进(文件区)");

            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (back) RequestGoBack();
                else RequestGoForward();
            }));
        }

        private const string MyComputerPath = "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}";

        private string GetParentPath()
        {
            if (_currentPidl == IntPtr.Zero) return null;

            string current = _parsingName;
            if (string.IsNullOrEmpty(current)) return null;

            // 文件系统路径用路径规则算上级：C:\Windows → C:\，C:\ → 此电脑。
            // 用 PIDL 的上一级会算成"桌面"，与资源管理器的行为不符。
            if (IsFileSystemPath(current))
            {
                string trimmed = current.TrimEnd('\\');
                if (trimmed.Length == 0) return null;

                string parent = Path.GetDirectoryName(trimmed);
                if (string.IsNullOrEmpty(parent))
                {
                    // 盘符根目录的上一级是"此电脑"
                    return trimmed.Length == 2 && trimmed[1] == ':' ? MyComputerPath : null;
                }

                if (parent.Length == 2 && parent[1] == ':') parent += "\\";
                return parent;
            }

            if (string.Equals(current, MyComputerPath, StringComparison.OrdinalIgnoreCase)) return null;

            try
            {
                IShellItem item = ShellItemFactory.FromPath(current);
                IShellItem parent;
                if (item.GetParent(out parent) != 0 || parent == null) return null;

                string parentPath = ShellItemFactory.GetDisplayName(parent, Sigdn.DesktopAbsoluteParsing);
                if (string.IsNullOrEmpty(parentPath) ||
                    string.Equals(parentPath, current, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
                return parentPath;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool IsFileSystemPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (path.StartsWith("\\\\", StringComparison.Ordinal)) return true;
            return path.Length > 2 && path[1] == ':' &&
                   (path[2] == '\\' || path[2] == '/');
        }

        public bool CanNavigateUp
        {
            get
            {
                string parent = GetParentPath();
                return !string.IsNullOrEmpty(parent);
            }
        }

        public void Refresh()
        {
            if (_currentView != null)
            {
                try
                {
                    _currentView.Refresh();
                    return;
                }
                catch (Exception) { }
            }

            if (!string.IsNullOrEmpty(_parsingName)) Navigate(_parsingName);
        }

        /// <summary>
        /// 删除当前选中项：permanent=false 进回收站（Del），true 直接删（Shift+Del）。
        /// 返回是否真的删了东西。
        ///
        /// 为什么要自己接 DEL：内嵌的 DefView 并不是资源管理器那个完整外壳，
        /// 删除走的是"站点窗口 + 外壳命令"那条链路，在这里没有站点，
        /// 按键就被吞掉了（实测焦点确实落在 SysListView32 上，但按 Del 毫无反应）。
        /// 所以按键在我们的子类过程里截住，删除本身仍然交给系统做，
        /// 回收站、进度条、错误提示都和资源管理器一致。
        /// </summary>
        public bool DeleteSelection(bool permanent)
        {
            List<ShellItemInfo> items = GetSelection(int.MaxValue);
            if (items.Count == 0) return false;

            var paths = new StringBuilder();
            int count = 0;

            foreach (ShellItemInfo item in items)
            {
                string path = item == null ? null : item.ParsingName;
                if (string.IsNullOrEmpty(path)) continue;
                if (path.StartsWith("::", StringComparison.Ordinal)) continue;   // 虚拟项（此电脑/回收站）不删

                paths.Append(path).Append('\0');
                count++;
            }

            if (count == 0) return false;
            paths.Append('\0');   // 双 null 结尾

            var op = new NativeMethods.SHFILEOPSTRUCT
            {
                // 用视图窗口当 owner：对话框居中在文件区，而不是跑到屏幕中间
                hwnd = _viewHwnd != IntPtr.Zero ? _viewHwnd : _hwndHost,
                wFunc = NativeMethods.FO_DELETE,
                pFrom = paths.ToString(),
                // 永久删除时仍然保留系统的"确定要永久删除吗"提示，避免误按悄无声息地毁数据
                fFlags = permanent
                    ? NativeMethods.FOF_WANTNUKEWARNING
                    : (ushort)(NativeMethods.FOF_ALLOWUNDO | NativeMethods.FOF_NOCONFIRMATION)
            };

            try
            {
                int hr = NativeMethods.SHFileOperation(ref op);
                bool ok = hr == 0 && !op.fAnyOperationsAborted;
                if (ok) App.Diag("删除 " + count + " 项 (永久=" + permanent + ")");
                return ok;
            }
            catch (Exception ex)
            {
                App.Note("删除失败: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Ctrl+C：把选中的文件以标准 CF_HDROP 格式写进剪贴板，
        /// 这样粘贴到资源管理器、微信等任何程序都能用（和删除同理，
        /// 内嵌 DefView 没有外壳站点，快捷键被吞，只能自己兜底）。
        /// </summary>
        public bool CopySelection()
        {
            return WriteFileDropToClipboard(false);
        }

        /// <summary>
        /// Ctrl+X：和复制写的是同一份 CF_HDROP，区别只有一处 ——
        /// 额外写一条 "Preferred DropEffect" = DROPEFFECT_MOVE。
        ///
        /// 这条格式是"剪切"的唯一标记：资源管理器、本程序、其它程序都靠它决定
        /// 是"复制一份"还是"搬过去再把原处删掉"。光看着像剪了不算，粘贴方认的是它。
        /// </summary>
        public bool CutSelection()
        {
            return WriteFileDropToClipboard(true);
        }

        /// <summary>
        /// Ctrl+A：全选当前目录里的所有条目。
        ///
        /// 和 Del / Ctrl+C 同源 —— 内嵌 DefView 没有外壳站点，Ctrl+A 也被吞掉，
        /// 只能自己对着系统列表控件发 LVM_SETITEMSTATE（iItem = -1 表示"所有项"）。
        /// </summary>
        public bool SelectAllItems()
        {
            if (_listHwnd == IntPtr.Zero || !NativeMethods.IsWindow(_listHwnd)) return false;

            int total = CountViewItems();
            if (total <= 0) return false;

            var item = new NativeMethods.LVITEM
            {
                stateMask = NativeMethods.LVIS_SELECTED | NativeMethods.LVIS_FOCUSED,
                state = NativeMethods.LVIS_SELECTED | NativeMethods.LVIS_FOCUSED
            };

            try
            {
                NativeMethods.SendMessageStruct(
                    _listHwnd, NativeMethods.LVM_SETITEMSTATE, new IntPtr(-1), ref item);

                // 焦点留给列表：否则选区是"灰的"，用户会以为没选中
                NativeMethods.SetFocus(_listHwnd);
                App.Diag("全选 " + total + " 项");
                return true;
            }
            catch (Exception ex)
            {
                App.Note("全选失败: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 焦点是否落在"重命名"的就地编辑框里。
        ///
        /// DefView 的改名框是一个真实的原生子 Edit 窗口，盖在图标/名字上面。
        /// 那里按 Del / Ctrl+C / Ctrl+X / Ctrl+V 是在编辑文字，绝不能当"操作文件"，
        /// 否则用户在改名时按一下 Del，整个文件就没了（这个坑必须挡在入口）。
        /// </summary>
        public bool IsInlineEditFocused()
        {
            // 只要焦点落在本线程的一个原生 Edit 上就算在编辑文字：
            // 本程序自己不建原生编辑框（地址栏是 WPF 的），能出 Edit 的只有外壳的改名框。
            // 不去比对祖先，是因为改名框在某些系统版本上是独立宿主窗口，
            // 挂在 DefView 下反而查不到 —— 宁可放宽，也绝不能把"删文字"错做成"删文件"。
            return NativeMethods.IsFocusedEditWithin(IntPtr.Zero);
        }

        /// <summary>把选中项按 CF_HDROP（+ Preferred DropEffect）写进剪贴板。</summary>
        private bool WriteFileDropToClipboard(bool cut)
        {
            List<ShellItemInfo> items = GetSelection(int.MaxValue);
            if (items.Count == 0) return false;

            var paths = new StringBuilder();
            int count = 0;
            foreach (ShellItemInfo item in items)
            {
                string path = item == null ? null : item.ParsingName;
                if (string.IsNullOrEmpty(path)) continue;
                if (path.StartsWith("::", StringComparison.Ordinal)) continue;   // 虚拟项跳过
                paths.Append(path).Append('\0');
                count++;
            }
            if (count == 0) return false;
            paths.Append('\0');   // 双 null 结尾

            byte[] data = Encoding.Unicode.GetBytes(paths.ToString());
            int headerSize = Marshal.SizeOf(typeof(NativeMethods.DROPFILES));
            IntPtr hDrop = BuildDropMem(data, headerSize);
            if (hDrop == IntPtr.Zero) return false;

            IntPtr hEffect = BuildDwordMem(cut
                ? NativeMethods.DROPEFFECT_MOVE
                : NativeMethods.DROPEFFECT_COPY);

            bool ok = false;
            try
            {
                if (TryOpenClipboard(_hwndHost))
                {
                    try
                    {
                        NativeMethods.EmptyClipboard();
                        ok = NativeMethods.SetClipboardData(NativeMethods.CF_HDROP, hDrop) != IntPtr.Zero;
                        if (ok)
                        {
                            hDrop = IntPtr.Zero;    // 所有权已转交系统，不能释放

                            uint format = NativeMethods.RegisterClipboardFormat(
                                NativeMethods.PreferredDropEffectFormat);
                            if (format != 0 && hEffect != IntPtr.Zero &&
                                NativeMethods.SetClipboardData(format, hEffect) != IntPtr.Zero)
                            {
                                hEffect = IntPtr.Zero;
                            }
                        }
                    }
                    finally
                    {
                        NativeMethods.CloseClipboard();
                    }
                }
                else
                {
                    App.Note((cut ? "剪切" : "复制") + "失败: 剪贴板被其他程序占用");
                }
            }
            catch (Exception ex)
            {
                App.Note((cut ? "剪切" : "复制") + "失败: " + ex.Message);
            }

            if (hDrop != IntPtr.Zero) NativeMethods.GlobalFree(hDrop);
            if (hEffect != IntPtr.Zero) NativeMethods.GlobalFree(hEffect);

            if (ok)
            {
                App.Diag((cut ? "剪切 " : "复制 ") + count + " 项到剪贴板");
            }
            return ok;
        }

        /// <summary>把双 null 结尾的 Unicode 路径表包进 CF_HDROP 结构，返回全局内存句柄。</summary>
        private static IntPtr BuildDropMem(byte[] data, int headerSize)
        {
            IntPtr hMem = NativeMethods.GlobalAlloc(NativeMethods.GMEM_MOVEABLE,
                                                    new UIntPtr((uint)(headerSize + data.Length)));
            if (hMem == IntPtr.Zero) return IntPtr.Zero;

            IntPtr pMem = NativeMethods.GlobalLock(hMem);
            if (pMem == IntPtr.Zero)
            {
                NativeMethods.GlobalFree(hMem);
                return IntPtr.Zero;
            }

            try
            {
                var drop = new NativeMethods.DROPFILES
                {
                    pFiles = (uint)headerSize,
                    fNC = false,
                    fWide = true           // 路径表用 Unicode
                };
                Marshal.StructureToPtr(drop, pMem, false);
                Marshal.Copy(data, 0, IntPtr.Add(pMem, headerSize), data.Length);
            }
            catch (Exception)
            {
                NativeMethods.GlobalUnlock(hMem);
                NativeMethods.GlobalFree(hMem);
                return IntPtr.Zero;
            }
            finally
            {
                NativeMethods.GlobalUnlock(hMem);
            }

            return hMem;
        }

        /// <summary>复制／剪切标记用小内存块：一个 DWORD。</summary>
        private static IntPtr BuildDwordMem(uint value)
        {
            IntPtr hMem = NativeMethods.GlobalAlloc(NativeMethods.GMEM_MOVEABLE, new UIntPtr(4));
            if (hMem == IntPtr.Zero) return IntPtr.Zero;

            IntPtr pMem = NativeMethods.GlobalLock(hMem);
            if (pMem == IntPtr.Zero)
            {
                NativeMethods.GlobalFree(hMem);
                return IntPtr.Zero;
            }

            Marshal.WriteInt32(pMem, unchecked((int)value));
            NativeMethods.GlobalUnlock(hMem);
            return hMem;
        }

        private volatile bool _fileOperationRunning;

        /// <summary>是否正在后台复制 / 移动文件（系统进度对话框显示期间为 true）。</summary>
        public bool IsFileOperationRunning
        {
            get { return _fileOperationRunning; }
        }

        /// <summary>后台粘贴（复制 / 移动）结束后在 UI 线程触发。</summary>
        public event EventHandler<PasteCompletedEventArgs> PasteCompleted;

        /// <summary>
        /// Ctrl+V：读剪贴板里的 CF_HDROP，把文件复制（或按剪切的标记移动）到当前打开的目录。
        /// 复制进度、重名覆盖提示都由 SHFileOperation 接管，与资源管理器一致。
        ///
        /// SHFileOperation 本身是同步阻塞调用：大文件拷到一半，UI 线程被占死，
        /// 整个窗口都点不动。这里把它挪到独立的 STA 线程上跑，界面保持可操作，
        /// 完成后通过 PasteCompleted 回到 UI 线程刷新目录、更新状态栏。
        /// 返回 true 表示已开始（不是已完成）。
        /// </summary>
        public bool PasteIntoCurrentFolder()
        {
            string target = _parsingName;
            // "此电脑 / 回收站"这类虚拟视图没有落地目录，粘贴无意义
            if (string.IsNullOrEmpty(target) || target.StartsWith("::", StringComparison.Ordinal))
                return false;
            if (!Directory.Exists(target)) return false;
            if (_fileOperationRunning) return false;

            uint effect;
            string from = ReadFileDropFromClipboard(out effect);
            if (string.IsNullOrEmpty(from))
            {
                App.Note("粘贴: 剪贴板里没有文件（CF_HDROP 不存在）");
                return false;
            }

            // 剪贴板里标记成"移动"才搬，否则一律复制。没这条标记的老程序按复制处理。
            bool move = (effect & NativeMethods.DROPEFFECT_MOVE) != 0;
            lastPasteWasMove = move;

            IntPtr ownerHwnd = _viewHwnd != IntPtr.Zero ? _viewHwnd : _hwndHost;
            Dispatcher dispatcher = Dispatcher;
            _fileOperationRunning = true;

            var worker = new System.Threading.Thread(() =>
            {
                int hr = -1;
                bool aborted = true;
                string error = null;

                int comHr = NativeMethods.CoInitializeEx(IntPtr.Zero, 0x2 /* COINIT_APARTMENTTHREADED */);
                try
                {
                    var op = new NativeMethods.SHFILEOPSTRUCT
                    {
                        hwnd = ownerHwnd,
                        wFunc = move ? NativeMethods.FO_MOVE : NativeMethods.FO_COPY,
                        pFrom = from,
                        pTo = target + '\0',    // 单目标也要双 null 结尾（封送时再补一个）
                        fFlags = 0              // 保留系统的重名覆盖确认，不做静默覆盖
                    };
                    hr = NativeMethods.SHFileOperation(ref op);
                    aborted = op.fAnyOperationsAborted;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }
                finally
                {
                    if (comHr >= 0) NativeMethods.CoUninitialize();
                }

                bool ok = error == null && hr == 0 && !aborted;
                bool canceled = aborted;
                if (dispatcher != null)
                {
                    dispatcher.BeginInvoke(new Action(() =>
                    {
                        OnPasteFinished(move, target, ok, canceled, error);
                    }));
                }
            });
            worker.IsBackground = true;
            worker.SetApartmentState(System.Threading.ApartmentState.STA);
            worker.Start();

            App.Diag(move ? ("开始移动文件到 " + target) : ("开始粘贴文件到 " + target));
            return true;
        }

        private void OnPasteFinished(bool move, string target, bool ok, bool canceled, string error)
        {
            _fileOperationRunning = false;

            if (!_disposed)
            {
                // 剪切是一次性的：搬完就把剪贴板清掉，否则再按一次 Ctrl+V
                // 会尝试"移动"早已不存在的源文件，弹一堆错误。资源管理器同样这么做。
                if (ok && move) ClearClipboardQuietly();

                try { if (_currentView != null) _currentView.Refresh(); }
                catch (Exception) { }

                if (ok)
                {
                    App.Diag(move ? ("移动文件到 " + target) : ("粘贴文件到 " + target));
                }
                else if (!canceled && error != null)
                {
                    App.Note("粘贴失败: " + error);
                }
            }
            else if (ok && move)
            {
                ClearClipboardQuietly();
            }

            var handler = PasteCompleted;
            if (handler != null)
            {
                handler(this, new PasteCompletedEventArgs
                {
                    Success = ok,
                    Move = move,
                    Canceled = canceled,
                    Error = error
                });
            }
        }

        /// <summary>本次粘贴是否为"移动"。状态栏据此换措辞，不用重复读剪贴板。</summary>
        private bool lastPasteWasMove;

        public bool LastPasteWasMove
        {
            get { return lastPasteWasMove; }
        }

        /// <summary>粘贴完成后清空剪贴板（剪切专用）：失败不影响粘贴本身的结果。</summary>
        private void ClearClipboardQuietly()
        {
            try
            {
                if (!TryOpenClipboard(_hwndHost)) return;
                try
                {
                    NativeMethods.EmptyClipboard();
                }
                finally
                {
                    NativeMethods.CloseClipboard();
                }
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 打开剪贴板，最多试几次。
        ///
        /// 剪贴板是全局独占资源：别的程序（输入法、截图工具、微信）正好开着的时候
        /// OpenClipboard 会直接失败。用户看到的"按了没反应"有一半是这一下撞上了，
        /// 所以短暂重试几次，而不是一次失败就放弃。
        /// </summary>
        private static bool TryOpenClipboard(IntPtr owner)
        {
            for (int attempt = 0; attempt < 6; attempt++)
            {
                if (NativeMethods.OpenClipboard(owner)) return true;
                System.Threading.Thread.Sleep(20);
            }

            return false;
        }

        /// <summary>
        /// 从剪贴板读出 CF_HDROP，拼成 SHFileOperation 要的双 null 结尾路径表；
        /// 顺便读出"这批是复制还是剪切"的标记（读不到就按复制算）。
        /// </summary>
        private static string ReadFileDropFromClipboard(out uint effect)
        {
            effect = NativeMethods.DROPEFFECT_COPY;

            try
            {
                if (!NativeMethods.IsClipboardFormatAvailable(NativeMethods.CF_HDROP))
                    return null;
                if (!TryOpenClipboard(IntPtr.Zero)) return null;
                try
                {
                    effect = ReadDropEffectLocked();

                    IntPtr hDrop = NativeMethods.GetClipboardData(NativeMethods.CF_HDROP);
                    if (hDrop == IntPtr.Zero) return null;
                    IntPtr pDrop = NativeMethods.GlobalLock(hDrop);
                    if (pDrop == IntPtr.Zero) return null;
                    try
                    {
                        var header = (NativeMethods.DROPFILES)Marshal.PtrToStructure(
                            pDrop, typeof(NativeMethods.DROPFILES));
                        IntPtr cursor = IntPtr.Add(pDrop, (int)header.pFiles);

                        var result = new StringBuilder();
                        for (int i = 0; i < 4096; i++)           // 防御性上限，避免畸形数据死循环
                        {
                            string path = Marshal.PtrToStringUni(cursor);
                            if (string.IsNullOrEmpty(path)) break;
                            if (result.Length > 0) result.Append('\0');
                            result.Append(path);
                            cursor = IntPtr.Add(cursor, (path.Length + 1) * 2);
                        }
                        if (result.Length == 0) return null;
                        result.Append('\0');                      // 双 null 结尾
                        return result.ToString();
                    }
                    finally
                    {
                        NativeMethods.GlobalUnlock(hDrop);
                    }
                }
                finally
                {
                    NativeMethods.CloseClipboard();
                }
            }
            catch (Exception) { return null; }
        }

        /// <summary>在已经打开剪贴板的前提下读 "Preferred DropEffect"。注意不能自己再 OpenClipboard。</summary>
        private static uint ReadDropEffectLocked()
        {
            uint format = NativeMethods.RegisterClipboardFormat(NativeMethods.PreferredDropEffectFormat);
            if (format == 0) return NativeMethods.DROPEFFECT_COPY;

            IntPtr hData = NativeMethods.GetClipboardData(format);
            if (hData == IntPtr.Zero) return NativeMethods.DROPEFFECT_COPY;

            IntPtr pData = NativeMethods.GlobalLock(hData);
            if (pData == IntPtr.Zero) return NativeMethods.DROPEFFECT_COPY;

            try
            {
                return unchecked((uint)Marshal.ReadInt32(pData));
            }
            finally
            {
                NativeMethods.GlobalUnlock(hData);
            }
        }

        private void RaiseNavigated()
        {
            var handler = Navigated;
            if (handler == null) return;

            var args = new NavigatedEventArgs
            {
                ParsingName = _parsingName,
                DisplayName = _displayName,
                IsFileSystem = !string.IsNullOrEmpty(_parsingName) &&
                               _parsingName.Length > 1 && _parsingName[1] == ':'
            };

            Dispatch(() => handler(this, args));
        }

        private void RaiseNavigationFailed(string target)
        {
            var handler = NavigationFailed;
            if (handler != null) Dispatch(() => handler(this, target));
        }

        #endregion

        #region IShellBrowser

        public int GetWindow(out IntPtr phwnd)
        {
            phwnd = _hwndHost;
            return S_OK;
        }

        public int ContextSensitiveHelp(bool fEnterMode)
        {
            return E_NOTIMPL;
        }

        public int InsertMenusSB(IntPtr hmenuShared, IntPtr lpMenuWidths)
        {
            return E_NOTIMPL;
        }

        public int SetMenuSB(IntPtr hmenuShared, IntPtr holemenuRes, IntPtr hwndActiveObject)
        {
            return S_OK;
        }

        public int RemoveMenusSB(IntPtr hmenuShared)
        {
            return S_OK;
        }

        public int SetStatusTextSB(string pszStatusText)
        {
            if (string.Equals(_statusText, pszStatusText, StringComparison.Ordinal)) return S_OK;
            _statusText = pszStatusText;

            EventHandler handler = StatusTextChanged;
            if (handler != null) Dispatch(() => handler(this, EventArgs.Empty));
            return S_OK;
        }

        public int EnableModelessSB(bool fEnable)
        {
            return S_OK;
        }

        public int TranslateAcceleratorSB(IntPtr pmsg, ushort wID)
        {
            return S_FALSE;
        }

        public int BrowseObject(IntPtr pidl, uint wFlags)
        {
            // 视图请求"上一级"（SBSP_PARENT）时 pidl 为空，必须单独处理，
            // 否则双击/快捷键上移会被当成无效请求而退化成弹新窗口。
            if ((wFlags & ShellViewConstants.SBSP_PARENT) != 0)
            {
                Dispatch(() => RequestGoUp());
                return S_OK;
            }

            if (_currentPidl == IntPtr.Zero || pidl == IntPtr.Zero) return E_FAIL;

            IntPtr absolute = NativeMethods.ILCombine(_currentPidl, pidl);
            if (absolute == IntPtr.Zero) return E_FAIL;

            try
            {
                string target = NativeMethods.GetNameFromIDList(absolute, Sigdn.DesktopAbsoluteParsing);
                if (string.IsNullOrEmpty(target)) return E_FAIL;

                // 不能在 Shell 视图的回调栈里销毁视图，投递到消息队列之后再导航。
                Dispatch(() => Navigate(target));
                return S_OK;
            }
            finally
            {
                NativeMethods.ILFree(absolute);
            }
        }

        public int GetViewStateStream(uint grfMode, out IntPtr ppStrm)
        {
            ppStrm = IntPtr.Zero;
            return E_NOTIMPL;
        }

        public int GetControlWindow(uint id, out IntPtr phwnd)
        {
            phwnd = IntPtr.Zero;
            return E_NOTIMPL;
        }

        public int SendControlMsg(uint id, uint uMsg, IntPtr wParam, IntPtr lParam, out IntPtr pret)
        {
            pret = IntPtr.Zero;
            return E_NOTIMPL;
        }

        public int QueryActiveShellView(out IShellView ppshv)
        {
            ppshv = _currentView;
            return ppshv == null ? E_FAIL : S_OK;
        }

        public int OnViewWindowActive(IShellView pshv)
        {
            // view 由我们自己在 CreateViewCore 里创建并持有，回调传进来的通常就是它。
            // 若直接覆盖，旧 RCW 的一个引用计数会永远漏掉；只在自己没有时补上。
            if (pshv != null && _currentView == null) _currentView = pshv;
            return S_OK;
        }

        public int SetToolbarItems(IntPtr lpButtons, uint nButtons, uint uFlags)
        {
            return E_NOTIMPL;
        }

        #endregion

        #region 双击空白返回上级

        /// <summary>自检用：当前视图里显示了多少个条目。</summary>
        public int CountViewItems()
        {
            if (_currentView == null) return -1;

            var folderView = _currentView as IFolderView;
            if (folderView == null) return -1;

            int count;
            return folderView.ItemCount((uint)ShellViewItemFlags.AllView, out count) == 0 ? count : -1;
        }

        /// <summary>自检用：读取第 index 个条目的绝对解析名。</summary>
        public string GetItemParsingName(int index)
        {
            if (_currentView == null || _currentPidl == IntPtr.Zero) return null;

            var folderView = _currentView as IFolderView;
            if (folderView == null) return null;

            IntPtr itemPidl;
            if (folderView.Item(index, out itemPidl) != 0 || itemPidl == IntPtr.Zero) return null;

            try
            {
                IntPtr absolute = NativeMethods.ILCombine(_currentPidl, itemPidl);
                if (absolute == IntPtr.Zero) return null;
                try
                {
                    return NativeMethods.GetNameFromIDList(absolute, Sigdn.DesktopAbsoluteParsing);
                }
                finally
                {
                    NativeMethods.ILFree(absolute);
                }
            }
            finally
            {
                NativeMethods.ILFree(itemPidl);
            }
        }

        /// <summary>
        /// 自检用：模拟视图"双击第 index 个条目"，走的是和真实双击完全相同的
        /// BrowseObject 回调路径，用来验证打开文件夹不会弹新的资源管理器窗口。
        /// </summary>
        public string BrowseItemForTest(int index)
        {
            if (_currentView == null) return null;

            var folderView = _currentView as IFolderView;
            if (folderView == null) return null;

            IntPtr itemPidl;
            if (folderView.Item(index, out itemPidl) != 0 || itemPidl == IntPtr.Zero) return null;

            try
            {
                IntPtr absolute = NativeMethods.ILCombine(_currentPidl, itemPidl);
                if (absolute == IntPtr.Zero) return null;

                try
                {
                    string target = NativeMethods.GetNameFromIDList(absolute, Sigdn.DesktopAbsoluteParsing);
                    // 与真实双击一致：先返回 S_OK，再把导航投递到消息队列
                    if (BrowseObject(itemPidl, ShellViewConstants.SBSP_SAMEBROWSER) == S_OK)
                    {
                        return target;
                    }
                    return null;
                }
                finally
                {
                    NativeMethods.ILFree(absolute);
                }
            }
            finally
            {
                NativeMethods.ILFree(itemPidl);
            }
        }

        private void HookViewWindows(IntPtr hwndView)
        {
            // 宿主窗口的钩子跟它的生命周期绑定，换目录时不能一起摘掉，
            // 否则会重复 SetWindowSubclass 同一窗口。
            if (!_hostSubclassed) TryHook(_hwndHost);

            foreach (IntPtr old in _hookedViews)
            {
                if (old == _hwndHost) continue;
                if (NativeMethods.IsWindow(old))
                {
                    NativeMethods.RemoveWindowSubclass(old, _viewSubclassProc, UIntPtr.Zero);
                }
            }

            _hookedViews.Clear();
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

            // DefView 也要挂：名称列是它在 NM_CUSTOMDRAW 里自绘的，
            // 不拦它的话第一列永远白底（见 ListViewCustomDraw）。
            // 宿主 Static 也挂：视图还没建好 / 刚销毁的那一瞬间，
            // 那块区域由它的 WM_ERASEBKGND 填色，否则会先露一下系统白底。
            bool wanted = cls == "DirectUIHWND" || cls == "SysListView32" ||
                          cls == "SHELLDLL_DefView" || hwnd == _hwndHost;
            if (!wanted) return;

            // 记下"谁是列表、谁是 DefView"：擦背景 / 打印客户区要按窗口分别处理。
            if (cls == "SysListView32")
            {
                if (_listHwnd != hwnd)
                {
                    _listHwnd = hwnd;
                    _listEraseOnce = true;
                }
            }
            else if (cls == "SHELLDLL_DefView")
            {
                _defViewHwnd = hwnd;
            }

            if (_hookedViews.Contains(hwnd)) return;

            if (NativeMethods.SetWindowSubclass(hwnd, _viewSubclassProc, UIntPtr.Zero, IntPtr.Zero))
            {
                _hookedViews.Add(hwnd);
                if (hwnd == _hwndHost) _hostSubclassed = true;
            }
        }

        private void RemoveViewHooks()
        {
            foreach (IntPtr hwnd in _hookedViews)
            {
                if (hwnd == _hwndHost) continue;
                if (NativeMethods.IsWindow(hwnd))
                {
                    NativeMethods.RemoveWindowSubclass(hwnd, _viewSubclassProc, UIntPtr.Zero);
                }
            }
            _hookedViews.Clear();

            // 视图窗口要销毁了：句柄会被系统复用，缓存必须跟着清，
            // 否则新视图可能命中"看起来已经刷过"的旧记录而保持白底。
            _themed.Clear();
            if (_hwndHost != IntPtr.Zero) _themed[_hwndHost] = _darkMode;

            _themedList = IntPtr.Zero;
            _fontTarget = IntPtr.Zero;
            _fontPixels = 0;

            _listHwnd = IntPtr.Zero;
            _defViewHwnd = IntPtr.Zero;
            _listEraseOnce = true;
        }

        private IntPtr ViewSubclassProc(
            IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData)
        {
            // 整块背景自己给色，两个主题都接管 —— 但**不是每条擦背景都要真去填**。
            //
            // 系统列表擦背景用的是主题给的画刷：亮色 #F0F0F0、暗色由 uxtheme 定；
            // 而"名称列"那一列是 DefView 自己按它的主题画的（亮色纯白、暗色 #232427）。
            // 两边各画各的，就会拼出两种底色 —— 亮色下最明显：名称列白、修改日期往右发灰。
            // 所以不能让系统按主题擦，统一填 ListBackground。
            //
            // 关键在"什么时候填"：WM_ERASEBKGND 拿到的是**窗口 DC**，画上去当场就可见；
            // 紧接着的 WM_PAINT 才是列表用 LVS_EX_DOUBLEBUFFER 把"背景 + 行"整体贴出。
            // 两步分开做，中间那一帧就是用户滚滚轮时看到的闪（文件一多、一滚就整块变底色，
            // 行才冒出来）。所以列表上的擦背景平时**只回 1、不画**：底色交给 WM_PAINT
            // 一次贴出；填的颜色本来就与列表底色一致，不会留下"没刷到"的脏像素。
            // 只有新建视图 / 切主题那一次要真填，那时屏幕上还是旧颜色。
            if (uMsg == 0x0014 /* WM_ERASEBKGND */)
            {
                bool isList = (hWnd == _listHwnd);

                if (isList && !_listEraseOnce) return new IntPtr(1);

                if (FillClientArea(hWnd, wParam))
                {
                    if (isList) _listEraseOnce = false;
                    return new IntPtr(1);
                }
            }

            // 列表开了 LVS_EX_TRANSPARENTBKGND：它自己不上底色，改成向父窗口（DefView）
            // 要一块背景，走的消息正是 WM_PRINTCLIENT。这条不兜的话父窗口按默认处理，
            // 目标位图里就是没初始化过的内容 —— 滚动时闪出来的白条/灰条多半就是它。
            // 统一填 ListBackground：DC 自带裁剪区，只会画到该画的条带上。
            // 列表自己收到的 WM_PRINTCLIENT 不拦（那是外部要求它把内容画出来）。
            if (uMsg == NativeMethods.WM_PRINTCLIENT && wParam != IntPtr.Zero &&
                (hWnd == _defViewHwnd || hWnd == _hwndHost))
            {
                if (FillClientArea(hWnd, wParam)) return IntPtr.Zero;
            }

            // 列标题在暗色下是黑底黑字，这里接管它的绘制（见 HeaderCustomDraw）。
            //
            // hover / 选中变化时 SysListView32 会发出大量 WM_NOTIFY（LVN_ITEMCHANGED
            // 等），原来每条都调 TryHandle → PtrToStructure + GetClassName，非常浪费。
            // 先用 NMHDR.code 做一次廉价过滤：只有 NM_CUSTOMDRAW 才值得交给表头自绘，
            // 其余通知直接落到 DefSubclassProc，避免在 hover 热路径上反复分配。
            if (uMsg == HeaderCustomDraw.WM_NOTIFY && _themeKind != ThemeKind.Light && lParam != IntPtr.Zero)
            {
                try
                {
                    // NMHDR 布局：hwndFrom(IntPtr)、idFrom(UIntPtr)、code(uint)
                    int notifyCode = Marshal.ReadInt32(lParam, IntPtr.Size * 2);
                    if (notifyCode == HeaderCustomDraw.NM_CUSTOMDRAW)
                    {
                        int headerBg = _themeKind == ThemeKind.Dark
                            ? HeaderCustomDraw.DarkBackground
                            : GreenHeaderBackground;
                        int headerFg = _themeKind == ThemeKind.Dark
                            ? HeaderCustomDraw.DarkText
                            : GreenListForeground;
                        IntPtr result;
                        bool handled;
                        if (HeaderCustomDraw.TryHandle(lParam, headerBg, headerFg, out result, out handled) && handled)
                            return result;
                    }
                }
                catch (Exception) { }
            }

            // Del / Shift+Del：内嵌视图自己不吃这两个键（见 DeleteSelection 注释），
            // 这里接住后交给系统删。长按产生的自动重复要忽略，否则会连删好几批。
            // 改名框（原生 Edit）有焦点时一律不碰：那里按 Del 是删文字，不是删文件。
            if (uMsg == NativeMethods.WM_KEYDOWN && (long)wParam == NativeMethods.VK_DELETE &&
                !IsInlineEditFocused())
            {
                bool repeat = ((long)lParam & 0x40000000L) != 0;
                if (!repeat)
                {
                    try
                    {
                        bool shift = (NativeMethods.GetKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0;
                        if (DeleteSelection(shift)) return IntPtr.Zero;
                    }
                    catch (Exception) { }
                }
            }

            // Ctrl+C / Ctrl+X / Ctrl+V：与 Del 同源 —— 内嵌视图没有外壳站点，这几个键也被吞。
            // 焦点在文件区时按键会进到这个子类过程，这里接住并自己完成复制/剪切/粘贴。
            // 改名框有焦点时不是"操作文件"，是"操作文字"：这里一律放行，交给那个 Edit 自己处理。
            if (uMsg == NativeMethods.WM_KEYDOWN && !IsInlineEditFocused() &&
                ((long)wParam == NativeMethods.VK_C || (long)wParam == NativeMethods.VK_V ||
                 (long)wParam == NativeMethods.VK_X || (long)wParam == NativeMethods.VK_A))
            {
                bool repeat = ((long)lParam & 0x40000000L) != 0;
                bool ctrl = (NativeMethods.GetKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0;
                bool alt = (NativeMethods.GetKeyState(NativeMethods.VK_MENU) & 0x8000) != 0;
                // Ctrl+Shift+C 是"复制当前目录路径"，不是"复制这些文件"，必须让出去。
                // 这里漏判 shift 的话，用户想拷路径，拿到手的却是整个文件夹的 CF_HDROP。
                bool shift = (NativeMethods.GetKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0;
                if (!repeat && ctrl && !alt && !shift)
                {
                    try
                    {
                        bool done;
                        if ((long)wParam == NativeMethods.VK_C) done = CopySelection();
                        else if ((long)wParam == NativeMethods.VK_X) done = CutSelection();
                        else if ((long)wParam == NativeMethods.VK_A) done = SelectAllItems();
                        else done = PasteIntoCurrentFolder();
                        if (done) return IntPtr.Zero;
                    }
                    catch (Exception) { }
                }
            }

            // 鼠标侧键（前进/后退）：内嵌视图没有外壳站点，XBUTTON 不会触发导航。
            // 光标停在文件区时消息发到原生子窗口，走这里；停在标签栏等 WPF 区域时
            // 由 MainWindow.WindowProc 兜住。wParam 高位字 = XBUTTON1/2。
            if (uMsg == NativeMethods.WM_XBUTTONDOWN)
            {
                int which = (int)((long)wParam >> 16) & 0xFFFF;
                if (which == NativeMethods.XBUTTON1 || which == NativeMethods.XBUTTON2)
                {
                    // 处理完就吃掉这条消息，绝不返回 DefSubclassProc ——
                    // 交回去的话系统会把它当"没人要的侧键"继续往上抛，
                    // 主窗口钩子再处理一次，一下就退两格。
                    HandleSideKey(which == NativeMethods.XBUTTON1);
                    return new IntPtr(1);
                }
            }

            // 抬起同样吃掉：默认处理里可能把这次按压再翻译成一条 APPCOMMAND，
            // 那就等于同一次按压又触发一次导航。
            if (uMsg == NativeMethods.WM_XBUTTONUP)
            {
                return new IntPtr(1);
            }

            // 侧键被驱动翻译成 APPCOMMAND 时也会先送到光标下的原生窗口。
            // 在这里接住并消费，免得冒泡到主窗口再处理一遍（同一按压两次导航）。
            if (uMsg == NativeMethods.WM_APPCOMMAND)
            {
                int hi = (int)((long)lParam >> 16) & 0xFFFF;
                int cmd = (short)(hi & ~NativeMethods.FAPPCOMMAND_MASK);

                if (cmd == NativeMethods.APPCOMMAND_BROWSER_BACKWARD)
                {
                    HandleSideKey(true);
                    return new IntPtr(1);
                }
                if (cmd == NativeMethods.APPCOMMAND_BROWSER_FORWARD)
                {
                    HandleSideKey(false);
                    return new IntPtr(1);
                }
            }

            if (uMsg == NativeMethods.WM_LBUTTONDBLCLK)
            {
                try
                {
                    // 目录/驱动器：自己在本标签内打开，不交给 Shell 执行默认动词。
                    // 交给 Shell 的话，接管状态下会再拉起一个 NanoExplorer 进程，
                    // 请求转发回来就变成一个多余的新标签（用户看到的是
                    // "双击盘符弹出新标签、还报找不到 E:"）。
                    if (OpenSelectedFolderInPlace()) return IntPtr.Zero;

                    if (DoubleClickBlankToGoUp && IsBlankAreaClick(hWnd, lParam) && GetSelectionCount() == 0)
                    {
                        RequestGoUp();
                        return IntPtr.Zero;
                    }
                }
                catch (Exception) { }
            }

            return NativeMethods.DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        /// <summary>
        /// 双击单个目录/驱动器 → 在本标签内导航。文件不拦，仍交给 Shell 用默认程序打开。
        /// </summary>
        private bool OpenSelectedFolderInPlace()
        {
            if (GetSelectionCount() != 1) return false;

            List<ShellItemInfo> items = GetSelection(1);
            if (items.Count != 1) return false;

            ShellItemInfo info = items[0];
            if (string.IsNullOrEmpty(info.ParsingName) || !LooksLikeFolder(info.ParsingName)) return false;

            string target = info.ParsingName;
            Dispatcher dispatcher = Dispatcher;
            if (dispatcher == null) return false;

            // 投递到消息队列再导航：当前还在 Shell 视图的消息处理里，
            // 立刻销毁视图会把这套回调栈踩掉。
            dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => Navigate(target)));
            return true;
        }

        /// <summary>判断解析名是不是"能进去的目录"（含裸盘符 "E:" 这种写法）。</summary>
        private static bool LooksLikeFolder(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;

            string target = NormalizeTarget(path);

            try
            {
                if (Directory.Exists(target)) return true;
            }
            catch (Exception) { }

            return IsShellFolder(target);
        }

        private static bool IsBlankAreaClick(IntPtr hwnd, IntPtr lParam)
        {
            int x = unchecked((short)((long)lParam & 0xFFFF));
            int y = unchecked((short)(((long)lParam >> 16) & 0xFFFF));

            var pt = new NativePoint { X = x, Y = y };
            IntPtr child = NativeMethods.ChildWindowFromPoint(hwnd, pt);
            if (child == IntPtr.Zero || child == hwnd) return true;

            string cls = GetWindowClass(child);
            return cls != "SysHeader32" && cls != "ScrollBar";
        }

        /// <summary>
        /// 诊断用：向列表中的某一项投递真实的鼠标双击（按下/抬起/双击），
        /// 走完整的窗口消息链 —— 而不是像 BrowseItemForTest 那样直接调 BrowseObject。
        /// 这条路径才能验证"双击盘符会不会被 Shell 抢去执行默认动词"。
        /// </summary>
        public bool SimulateItemDoubleClick(string itemPath)
        {
            if (_viewHwnd == IntPtr.Zero || string.IsNullOrEmpty(itemPath)) return false;

            IntPtr listHwnd = FindListWindow();
            if (listHwnd == IntPtr.Zero) return false;

            string wanted = NormalizeTarget(itemPath);
            int index = -1;
            int count = CountViewItems();

            for (int i = 0; i < count; i++)
            {
                string name = GetItemParsingName(i);
                if (string.IsNullOrEmpty(name)) continue;
                if (string.Equals(NormalizeTarget(name), wanted, StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    break;
                }
            }

            if (index < 0) return false;

            var rect = new NativeRect();
            IntPtr buffer = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeRect)));

            try
            {
                Marshal.StructureToPtr(rect, buffer, false);

                if (NativeMethods.SendMessage(listHwnd, NativeMethods.LVM_GETITEMRECT,
                        (IntPtr)index, buffer) == IntPtr.Zero)
                {
                    return false;
                }

                rect = (NativeRect)Marshal.PtrToStructure(buffer, typeof(NativeRect));
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            int x = (rect.Left + rect.Right) / 2;
            int y = (rect.Top + rect.Bottom) / 2;
            IntPtr point = (IntPtr)((y << 16) | (x & 0xFFFF));

            NativeMethods.SendMessage(listHwnd, NativeMethods.WM_LBUTTONDOWN, (IntPtr)1, point);
            NativeMethods.SendMessage(listHwnd, NativeMethods.WM_LBUTTONUP, IntPtr.Zero, point);
            NativeMethods.SendMessage(listHwnd, NativeMethods.WM_LBUTTONDBLCLK, (IntPtr)1, point);
            NativeMethods.SendMessage(listHwnd, NativeMethods.WM_LBUTTONUP, IntPtr.Zero, point);

            return true;
        }

        private IntPtr FindListWindow()
        {
            IntPtr found = IntPtr.Zero;

            NativeMethods.EnumChildWindows(_viewHwnd, (child, lParam) =>
            {
                string cls = GetWindowClass(child);
                if (cls == "SysListView32" || cls == "DirectUIHWND")
                {
                    found = child;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            return found;
        }

        private int GetSelectionCount()
        {
            if (_currentView == null) return -1;

            try
            {
                var folderView = _currentView as IFolderView;
                if (folderView == null) return -1;

                int count;
                if (folderView.ItemCount((uint)ShellViewItemFlags.Selection, out count) != 0) return -1;
                return count;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        #endregion

        #region 选择项与详情

        /// <summary>当前视图里的条目总数（含隐藏项，与"文件夹选项"设置一致）。</summary>
        public int GetItemCount()
        {
            return CountViewItems();
        }

        /// <summary>
        /// 当前选中项数量。走一次 IFolderView::ItemCount，不做任何 IO，
        /// 因此可以放心地按几百毫秒的节奏轮询（状态栏与信息栏靠它感知选择变化）。
        /// </summary>
        public int SelectionCount
        {
            get
            {
                int count = GetSelectionCount();
                return count < 0 ? 0 : count;
            }
        }

        /// <summary>
        /// 选择状态的轻量签名，专供状态栏轮询判断"选择是否真的变了"。
        /// 只做 IFolderView 的 COM 调用 + 一次 SHGetNameFromIDList，
        /// 不构造 ShellItemInfo、不碰 Directory.Exists/FileInfo 等磁盘 IO——
        /// 这样每 320ms 的轮询就不会在 UI 线程上产生可感知的卡顿。
        /// 返回 "数量|焦点项解析名"，焦点项拿不到时退回选中项数量。
        /// </summary>
        public string SelectionSignature()
        {
            int count = GetSelectionCount();
            if (count <= 0) return "0|";

            string name = string.Empty;
            try
            {
                var folderView = _currentView as IFolderView;
                if (folderView != null)
                {
                    int index;
                    // 优先焦点项；焦点无效时退回第一个选中项。
                    if (folderView.GetFocusedItem(out index) != 0 || index < 0)
                        index = -1;
                    if (index < 0)
                    {
                        Guid iid = ShellGuids.IID_IEnumIDList;
                        IntPtr enumPtr;
                        if (folderView.Items((uint)ShellViewItemFlags.Selection, ref iid, out enumPtr) == 0 &&
                            enumPtr != IntPtr.Zero)
                        {
                            try
                            {
                                var enumerator = (IEnumIDList)Marshal.GetObjectForIUnknown(enumPtr);
                                try
                                {
                                    IntPtr childPidl;
                                    uint fetched;
                                    if (enumerator.Next(1, out childPidl, out fetched) == 0 &&
                                        fetched > 0 && childPidl != IntPtr.Zero)
                                    {
                                        IntPtr absolute = NativeMethods.ILCombine(_currentPidl, childPidl);
                                        if (absolute != IntPtr.Zero)
                                        {
                                            name = NativeMethods.GetNameFromIDList(
                                                absolute, Sigdn.DesktopAbsoluteParsing) ?? string.Empty;
                                            NativeMethods.ILFree(absolute);
                                        }
                                        NativeMethods.ILFree(childPidl);
                                    }
                                }
                                finally { Marshal.FinalReleaseComObject(enumerator); }
                            }
                            finally { Marshal.Release(enumPtr); }
                        }
                    }
                    else
                    {
                        IntPtr childPidl;
                        if (folderView.Item(index, out childPidl) == 0 && childPidl != IntPtr.Zero)
                        {
                            try
                            {
                                IntPtr absolute = NativeMethods.ILCombine(_currentPidl, childPidl);
                                if (absolute != IntPtr.Zero)
                                {
                                    name = NativeMethods.GetNameFromIDList(
                                        absolute, Sigdn.DesktopAbsoluteParsing) ?? string.Empty;
                                    NativeMethods.ILFree(absolute);
                                }
                            }
                            finally { NativeMethods.ILFree(childPidl); }
                        }
                    }
                }
            }
            catch (Exception) { }

            return count + "|" + name;
        }

        /// <summary>
        /// 取当前选中的条目。最多返回 max 个——状态栏与信息栏只需要知道
        /// "选了几个、第一个是什么"，没必要为几千个选中项构造对象。
        /// </summary>
        public List<ShellItemInfo> GetSelection(int max)
        {
            var items = new List<ShellItemInfo>();
            if (_currentView == null || _currentPidl == IntPtr.Zero || max <= 0) return items;

            var folderView = _currentView as IFolderView;
            if (folderView == null) return items;

            int count;
            if (folderView.ItemCount((uint)ShellViewItemFlags.Selection, out count) != 0 || count <= 0)
                return items;

            Guid iid = ShellGuids.IID_IEnumIDList;
            IntPtr enumPtr;
            if (folderView.Items((uint)ShellViewItemFlags.Selection, ref iid, out enumPtr) != 0 ||
                enumPtr == IntPtr.Zero)
            {
                return items;
            }

            try
            {
                var enumerator = (IEnumIDList)Marshal.GetObjectForIUnknown(enumPtr);
                try
                {
                    int limit = Math.Min(count, max);
                    for (int i = 0; i < limit; i++)
                    {
                        IntPtr childPidl;
                        uint fetched;
                        if (enumerator.Next(1, out childPidl, out fetched) != 0 ||
                            fetched == 0 || childPidl == IntPtr.Zero)
                        {
                            break;
                        }

                        try
                        {
                            IntPtr absolute = NativeMethods.ILCombine(_currentPidl, childPidl);
                            if (absolute == IntPtr.Zero) continue;
                            try
                            {
                                items.Add(CreateItemInfo(absolute));
                            }
                            finally
                            {
                                NativeMethods.ILFree(absolute);
                            }
                        }
                        finally
                        {
                            NativeMethods.ILFree(childPidl);
                        }
                    }
                }
                finally
                {
                    Marshal.FinalReleaseComObject(enumerator);
                }
            }
            catch (Exception) { }
            finally
            {
                Marshal.Release(enumPtr);
            }

            return items;
        }

        private static ShellItemInfo CreateItemInfo(IntPtr absolutePidl)
        {
            string path = NativeMethods.GetNameFromIDList(absolutePidl, Sigdn.DesktopAbsoluteParsing);
            string display = NativeMethods.GetNameFromIDList(absolutePidl, Sigdn.NormalDisplay);

            var info = new ShellItemInfo
            {
                ParsingName = path,
                DisplayName = string.IsNullOrEmpty(display) ? path : display,
                Size = -1,
                Modified = DateTime.MinValue
            };

            if (!string.IsNullOrEmpty(path))
            {
                // 驱动器回传的解析名可能是裸盘符 "E:"，直接 Directory.Exists("E:")
                // 会判成"不存在"，于是把驱动器显示成"文件"。先规范化再判。
                string check = NormalizeTarget(path);

                try
                {
                    if (Directory.Exists(check))
                    {
                        info.IsDirectory = true;
                        info.Modified = new DirectoryInfo(check).LastWriteTime;
                    }
                    else if (File.Exists(check))
                    {
                        var file = new FileInfo(check);
                        info.Size = file.Length;
                        info.Modified = file.LastWriteTime;
                    }
                    else if (IsShellFolder(check))
                    {
                        info.IsDirectory = true;
                    }
                }
                catch (Exception) { }
            }

            info.TypeName = info.IsDirectory
                ? "文件夹"
                : DescribeTypeName(path);

            return info;
        }

        private static string DescribeTypeName(string path)
        {
            try
            {
                string extension = string.IsNullOrEmpty(path) ? string.Empty : Path.GetExtension(path);
                if (!string.IsNullOrEmpty(extension)) return extension.TrimStart('.').ToUpperInvariant() + " 文件";
            }
            catch (Exception) { }
            return "文件";
        }

        private const uint SFGAO_FOLDER = 0x20000000;

        private static bool IsShellFolder(string path)
        {
            try
            {
                IShellItem item = ShellItemFactory.FromPath(path);
                if (item == null) return false;

                uint attributes;
                if (item.GetAttributes(SFGAO_FOLDER, out attributes) != 0) return false;
                return (attributes & SFGAO_FOLDER) != 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 在当前视图里选中指定路径（供外部请求定位文件使用）。
        /// 路径必须是当前目录下的直接子项。
        /// </summary>
        public bool SelectItemByPath(string fullPath)
        {
            if (_currentView == null || string.IsNullOrEmpty(fullPath)) return false;

            IntPtr pidl = IntPtr.Zero;
            try
            {
                uint attributes;
                if (NativeMethods.SHParseDisplayName(fullPath, IntPtr.Zero, out pidl, 0, out attributes) != 0 ||
                    pidl == IntPtr.Zero)
                {
                    return false;
                }

                Guid iidFolder = ShellGuids.IID_IShellFolder;
                IntPtr folderPtr;
                IntPtr childPidl;
                if (NativeMethods.SHBindToParent(pidl, ref iidFolder, out folderPtr, out childPidl) != 0)
                    return false;

                if (folderPtr != IntPtr.Zero) Marshal.Release(folderPtr);
                if (childPidl == IntPtr.Zero) return false;

                uint flags = ShellViewConstants.SVSI_SELECT |
                             ShellViewConstants.SVSI_FOCUSED |
                             ShellViewConstants.SVSI_ENSUREVISIBLE;

                return _currentView.SelectItem(childPidl, flags) == 0;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (pidl != IntPtr.Zero) NativeMethods.ILFree(pidl);
            }
        }

        #endregion

        private void ReleaseAll()
        {
            if (_disposed) return;
            _disposed = true;

            DestroyCurrentView();

            if (_currentPidl != IntPtr.Zero)
            {
                NativeMethods.ILFree(_currentPidl);
                _currentPidl = IntPtr.Zero;
            }

            if (_hwndHost != IntPtr.Zero)
            {
                NativeMethods.DestroyWindow(_hwndHost);
                _hwndHost = IntPtr.Zero;
            }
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
