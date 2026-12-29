using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using NanoExplorer.Interop;
using NanoExplorer.Models;
using NanoExplorer.Services;

namespace NanoExplorer
{
    public partial class MainWindow : Window
    {
        private const string ThisPcPath = NavTreeBuilder.ThisPcPath;

        private const double NavPaneWidth = 220;

        private readonly AppSettings _settings;
        private readonly CommandLineOptions _options;
        private readonly ObservableCollection<TabModel> _tabs = new ObservableCollection<TabModel>();
        private readonly ObservableCollection<BookmarkItem> _bookmarks;
        private readonly List<NavNode> _navRoots = new List<NavNode>();

        private readonly string _pendingInitialPath;

        private TabModel _activeTab;
        private bool _suppressAddressUpdate;
        private bool _addressHasError;
        private bool _fallbackToThisPc;

        private bool _navPaneVisible = true;

        /// <summary>“此电脑”根节点：同步选中项、刷新盘符时要用。</summary>
        private NavNode _navRootThisPc;

        /// <summary>程序化改选中项时置位，避免又触发一次导航。</summary>
        private bool _suppressNavSelection;

        /// <summary>
        /// 左侧导航树是否已经跟随过一次当前目录。
        /// 之后只认"用户点树"这一个来源：右边通过双击、地址栏、前进后退进的目录，
        /// 一律不再回写树（见 OnActiveTabChanged）。
        /// </summary>
        private bool _navSyncedOnce;

        /// <summary>文件区查看方式（此电脑之外的所有目录共用）。</summary>
        private FileViewMode _viewMode = FileViewMode.MediumIcons;

        /// <summary>地址栏是否处于文本编辑态（否则显示面包屑）。</summary>
        private bool _addressEditing;

        /// <summary>面包屑元素：按钮 + 分隔符，最后一项是当前目录。</summary>
        private readonly List<CrumbVisual> _crumbs = new List<CrumbVisual>();

        private ContextMenu _favoriteMenu;
        private ContextMenu _crumbOverflowMenu;

        /// <summary>接管"微信/浏览器弹出的系统资源管理器窗口"。</summary>
        private ExplorerTakeover _explorerTakeover;

        /// <summary>让别家程序的"打开/保存"对话框跟着当前目录走。</summary>
        private FileDialogSync _fileDialogSync;

        /// <summary>本窗口的 HWND：钩子线程要拿它比对"前台是不是我"。</summary>
        private IntPtr _mainHwnd;

        /// <summary>托盘图标：关窗后靠它让钩子继续待命。</summary>
        private TrayIcon _tray;

        /// <summary>真的退出（区分"关窗"和"退出"）。</summary>
        private bool _exiting;

        /// <summary>看护钩子线程，挂了自动重装。</summary>
        private DispatcherTimer _takeoverWatchdog;

        private DispatcherTimer _selectionTimer;
        private string _selectionSignature = string.Empty;
        private int _lastSelectionCount;
        private int _lastItemCount = -1;

        private TabModel _dragTab;
        private FrameworkElement _dragSource;
        private Point _dragOrigin;
        private bool _dragActive;

        /// <summary>一个面包屑的视觉元素（按钮 + 后面的分隔符）。</summary>
        private sealed class CrumbVisual
        {
            public string Name;
            public string Path;
            public Button Button;
            public TextBlock Separator;
            public bool IsLast;
        }

        public MainWindow(AppSettings settings, CommandLineOptions options)
        {
            _settings = settings ?? SettingsStore.CreateDefault();
            _options = options ?? CommandLineOptions.Parse(null);
            _bookmarks = new ObservableCollection<BookmarkItem>(
                _settings.Bookmarks ?? new List<BookmarkItem>());

            // 字号必须在解析界面之前写进资源，否则首帧会用默认值再跳一次。
            Typography.Apply(Typography.Normalize(_settings.FontScale));
            _viewMode = FileViewModes.Parse(_settings.ViewMode, FileViewMode.MediumIcons);

            InitializeComponent();

            DataContext = this;

            Width = _settings.WindowWidth > 400 ? _settings.WindowWidth : 1080;
            Height = _settings.WindowHeight > 300 ? _settings.WindowHeight : 700;

            BuildNavigation();
            SetupSelectionWatcher();
            SetupTabWidthTracking();

            ApplyPaneVisibility(_settings.ShowNavPane ?? true, false);
            ApplyMetrics();
            UpdateBookmarkHints();
            UpdateFontOptionButtons();
            UpdateViewModeChecks();

            ThemeManager.ThemeChanged += OnThemeChanged;
            UpdateThemeButton();

            Loaded += OnLoaded;
            ContentRendered += OnContentRendered;
            StateChanged += OnWindowStateChanged;
            Activated += OnWindowActivated;
            Deactivated += OnWindowDeactivated;
            Closing += OnClosing;

            _pendingInitialPath = string.IsNullOrWhiteSpace(_options.Path) ? _settings.LastPath : _options.Path;

            // 自绘标题栏（WindowStyle=None）下 XAML 的 Icon 不会落到 hwnd 上，
            // 任务栏/Alt+Tab 就只能吃 exe 图标。这里显式设一次，保证缩略图也一致。
            ApplyWindowIcon();
        }

        public ObservableCollection<TabModel> Tabs { get { return _tabs; } }

        public ObservableCollection<BookmarkItem> Bookmarks { get { return _bookmarks; } }

        /// <summary>把 app.ico 设成窗口图标（失败就保持 exe 图标，不抛异常）。</summary>
        private void ApplyWindowIcon()
        {
            try
            {
                Icon = System.Windows.Media.Imaging.BitmapFrame.Create(
                    new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute));
            }
            catch (Exception ex)
            {
                App.Note("加载窗口图标失败: " + ex.Message);
            }
        }

        private bool _startupNavMarked;

        /// <summary>首帧真的画出来了才算"看见窗口"，这里的耗时是对用户最有意义的那个数。</summary>
        private void OnContentRendered(object sender, EventArgs e)
        {
            ContentRendered -= OnContentRendered;
            StartupClock.Mark("首帧已渲染");
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            StartupClock.Mark("窗口 Loaded");

            if (_settings.WindowMaximized)
            {
                WindowState = WindowState.Maximized;
            }

            CreateTab(string.IsNullOrWhiteSpace(_pendingInitialPath) ? ThisPcPath : _pendingInitialPath);

            // 接管钩子 / 注册表读数 / 首次接管提示都不影响"窗口出现"，一律挪到首帧之后：
            // 装钩子要起线程并碰 Shell，注册表读、提示条排版也都算在"启动慢"里。
            Dispatcher.BeginInvoke(new Action(StartBackgroundServices), DispatcherPriority.Background);

            // 自检流程只在显式 /diag 时跑：环境变量 NANOEXPLORER_DIAG 只负责打开
            // 日志，否则接管这种需要"安静观察窗口"的验证会被自检里的导航打乱。
            if (_options.Diagnostics) RunDiagnostics();
        }

        /// <summary>首帧之后启动的后台服务（接管钩子、看护、工作集回收、首次接管提示）。</summary>
        private void StartBackgroundServices()
        {
            try
            {
                ApplyExplorerTakeover();
            }
            catch (Exception ex)
            {
                App.Note("启动接管失败: " + ex.Message);
            }

            try
            {
                ApplyFileDialogSync();
            }
            catch (Exception ex)
            {
                App.Note("启动对话框跟随失败: " + ex.Message);
            }

            App.Note(string.Format(
                "运行配置: 系统窗口接管={0} 钩子运行={1} 关窗留托盘={2} 开机启动={3} 对话框跟随={4}",
                _settings.ShouldTakeOverExplorerWindows,
                _explorerTakeover != null && _explorerTakeover.IsRunning,
                _settings.ShouldCloseToTray,
                AutoStartManager.IsEnabled,
                _fileDialogSync != null && _fileDialogSync.IsRunning));

            // 首帧渲染、Shell 视图与图标加载会留下一批一次性垃圾。等界面稳定后回收一次，
            // 把空闲页面还给系统，任务管理器里的内存才接近真实占用（需要时会自动换回）。
            TrimWorkingSetLater();
        }

        /// <summary>
        /// 启动稳定后做一次垃圾回收 + 工作集修剪。不做这件事的话，
        /// 建窗口和加载图标时的临时对象会让工作集一直挂在峰值上。
        /// </summary>
        private void TrimWorkingSetLater()
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                try
                {
                    GC.Collect(2, GCCollectionMode.Forced, true);
                    GC.WaitForPendingFinalizers();
                    GC.Collect(2, GCCollectionMode.Forced, true);

                    NativeMethods.SetProcessWorkingSetSize(
                        NativeMethods.GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
                }
                catch (Exception) { }
            };
            timer.Start();
        }

        private async void RunDiagnostics()
        {
            try
            {
                await RunDiagnosticsCore();
            }
            catch (Exception ex)
            {
                App.Diag("诊断流程异常: " + ex.Message);
            }
        }

        private async Task RunDiagnosticsCore()
        {
            // 提权启动（Start-Process -Verb RunAs）时自定义环境变量可能传不进来，
            // 变成空串；Path.GetDirectoryName("") 会抛"路径的形式不合法"，把整个自检打断。
            string shotDir = null;
            try
            {
                string shotEnv = Environment.GetEnvironmentVariable("NANOEXPLORER_SHOT");
                if (!string.IsNullOrEmpty(shotEnv)) shotDir = Path.GetDirectoryName(shotEnv);
            }
            catch (ArgumentException) { }
            if (string.IsNullOrEmpty(shotDir)) shotDir = SettingsStore.ConfigDirectory;

            await Task.Delay(1800);
            ScreenCapture.BringToFront(this);
            await Task.Delay(700);

            TabModel tab = _activeTab;
            App.Diag("步骤1 初始: title=" + (tab == null ? "-" : tab.Title) +
                     " path=" + (tab == null ? "-" : tab.ParsingName) +
                     " | " + CaptureShot(shotDir, "shot-1-initial.png"));

            if (tab == null) return;

            // 目录层级：地址栏路径必须等于视图真正显示的目录
            tab.TryNavigateTo(@"C:\Windows");
            await Task.Delay(2000);
            App.Diag("步骤2 层级: path=" + tab.ParsingName +
                     " title=" + tab.Title +
                     " 视图条目=" + tab.Host.CountViewItems() +
                     " 磁盘条目=" + Directory.GetFileSystemEntries(@"C:\Windows").Length +
                     " | " + CaptureShot(shotDir, "shot-2-level.png"));

            // 查看方式：逐个切一遍，确认系统视图真的跟着变
            // （超大 / 大 / 中图标是同一个 FOLDERVIEWMODE，靠 IFolderView2 给像素尺寸）
            FileViewMode originalMode = _viewMode;
            foreach (FileViewMode mode in new[]
                     {
                         FileViewMode.Details, FileViewMode.LargeIcons,
                         FileViewMode.ExtraLargeIcons, FileViewMode.MediumIcons
                     })
            {
                SetViewMode(mode);
                await Task.Delay(1500);
                App.Diag("步骤2b 查看方式=" + FileViewModes.ToKey(mode) +
                         " 错误=[" + (tab.Host.LastViewModeError ?? "-") + "]" +
                         " | " + CaptureShot(shotDir, "shot-view-" + FileViewModes.ToKey(mode) + ".png"));
            }

            // 字号：文件列表的字要跟着设置一起放大
            double originalScale = Typography.Scale;
            SetFontScale(Typography.Huge);
            await Task.Delay(1600);
            App.Diag("步骤2c 字号=特大: 列表字号=" + tab.Host.ListFontSize +
                     " | " + CaptureShot(shotDir, "shot-font-huge.png"));

            SetFontScale(originalScale);
            SetViewMode(originalMode);
            await Task.Delay(900);

            // 地址栏：打错一个字母，必须原地不动
            AddressBox.Text = @"c:\windwos";
            NavigateFromAddressBar();
            await Task.Delay(700);
            App.Diag("步骤3 输错路径: path=" + tab.ParsingName +
                     " 提示条=" + InfoBar.Visibility +
                     " 文案=" + InfoBarText.Text +
                     " | " + CaptureShot(shotDir, "shot-3-badpath.png"));

            // 地址栏：非法格式
            AddressBox.Text = @"C::\";
            NavigateFromAddressBar();
            await Task.Delay(700);
            App.Diag("步骤4 非法格式: path=" + tab.ParsingName + " 文案=" + InfoBarText.Text);

            // 地址栏：小写盘符 + 正斜杠
            AddressBox.Text = "c:/windows/system32";
            NavigateFromAddressBar();
            await Task.Delay(2000);
            App.Diag("步骤5 正常路径: path=" + tab.ParsingName +
                     " 视图条目=" + tab.Host.CountViewItems());

            // 双击文件夹：走 BrowseObject，必须在本标签内跳转，不弹系统窗口
            string target = tab.Host.BrowseItemForTest(0);
            await Task.Delay(2200);
            App.Diag("步骤6 双击条目: 目标=" + target +
                     " 结果=" + tab.ParsingName +
                     " title=" + tab.Title);

            // 双击空白返回上一级
            string beforeTitle = tab.Title;
            SimulateBlankDoubleClick();
            await Task.Delay(2200);
            App.Diag("步骤7 双击空白: 前=" + beforeTitle + " 后=" + tab.Title +
                     " path=" + tab.ParsingName);

            ThemeKind savedTheme = ThemeManager.Current;
            ThemeManager.Apply(savedTheme == ThemeKind.Dark ? ThemeKind.Light : ThemeKind.Dark);
            await Task.Delay(1200);
            App.Diag("步骤8 主题: " + ThemeManager.Current + " | " +
                     CaptureShot(shotDir, "shot-4-dark.png"));

            ThemeManager.Apply(savedTheme);
            await Task.Delay(600);

            // 虚拟位置（此电脑）：走自绘视图，盘符要带容量条
            bool ok = tab.TryNavigateTo(ThisPcPath);
            await Task.Delay(1400);
            App.Diag("步骤9 此电脑: ok=" + ok + " path=" + tab.ParsingName +
                     " title=" + tab.Title +
                     " 自绘=" + (tab.IsThisPcView ? "是" : "否") +
                     " 面板=" + ThisPcPanel.Visibility +
                     " 磁贴=" + ThisPcPanel.ItemCount +
                     " | " + CaptureShot(shotDir, "shot-5-thispc.png"));

            // 双击驱动器磁贴：走自绘视图，必须在本标签内进到盘根
            string driveTile = ThisPcPanel.FirstDrivePath();
            App.Diag("步骤10 驱动器磁贴: " + (driveTile ?? "-"));

            if (!string.IsNullOrEmpty(driveTile))
            {
                ThisPcPanel_OpenRequested(this, driveTile);
                await Task.Delay(2000);
                App.Diag("步骤10b 打开驱动器: 目标=" + driveTile +
                         " 结果=" + tab.ParsingName + " title=" + tab.Title +
                         " 自绘=" + (tab.IsThisPcView ? "是" : "否") +
                         " 条目=" + tab.Host.CountViewItems() +
                         " 错误=[" + (tab.LastError ?? "-") + "]");
            }

            // 上级导航：盘符根目录 → 此电脑（必须是自绘视图，而不是系统原生“此电脑”）
            string beforeUp = tab.ParsingName;
            tab.GoUp();
            await Task.Delay(1400);
            App.Diag("步骤11 上移: 前=" + beforeUp + " 后=" + tab.ParsingName +
                     " 自绘=" + (tab.IsThisPcView ? "是" : "否") +
                     " title=" + tab.Title);

            // 裸盘符（"E:" 没有反斜杠）：Shell 回传的可能是这种形式，
            // 必须能被规范化成盘根 "E:\"，否则会报"无法打开 E:"。
            bool bare = tab.TryNavigateTo("E:");
            await Task.Delay(1600);
            App.Diag("步骤11b 裸盘符: ok=" + bare +
                     " path=" + tab.ParsingName + " title=" + tab.Title +
                     " 条目=" + tab.Host.CountViewItems());

            // 0.9.39 起不写注册表：这里只读状态（开机启动是启动文件夹快捷方式，旧版残留备份看文件）
            App.Diag("步骤12 启动项: 开机启动=" + AutoStartManager.IsEnabled +
                     " 启动快捷方式=" + (ShortcutHelper.StartupShortcutPath ?? "-") +
                     " 旧版接管备份=" + LegacyRegistryCleanup.HasLegacyBackup);

            // 模拟"Shell 双击文件夹调起的第二个进程"把路径转发进来，必须开新标签
            HandleExternalRequest(SingleInstanceBridge.OpenCommand + @"C:\Windows\System32");
            await Task.Delay(2400);
            App.Diag("步骤13 外部请求: tabs=" + _tabs.Count +
                     " active=" + (_activeTab == null ? "-" : _activeTab.ParsingName) +
                     " title=" + (_activeTab == null ? "-" : _activeTab.Title));

            RefreshSettingsMenu();
            PrepareSettingsPopup();
            SettingsPopup.IsOpen = true;
            await Task.Delay(900);

            var menuRoot = SettingsPopup.Child as FrameworkElement;
            string geometry = "?";
            if (menuRoot != null)
            {
                Point origin = SettingsButton.TranslatePoint(new Point(0, 0), this);
                double left = origin.X + SettingsPopup.HorizontalOffset;
                double top = origin.Y + SettingsButton.ActualHeight + SettingsPopup.VerticalOffset;
                geometry = string.Format(
                    "菜单={0:F0}x{1:F0} 左={2:F0} 上={3:F0} 右={4:F0} 下={5:F0} 窗口={6:F0}x{7:F0} 勾选=[{8}]",
                    menuRoot.ActualWidth, menuRoot.ActualHeight, left, top,
                    left + menuRoot.ActualWidth, top + menuRoot.ActualHeight,
                    ActualWidth, ActualHeight, AutoStartCheck.Text);
            }

            App.Diag("步骤14 设置菜单: " + geometry + " | " + CaptureShot(shotDir, "shot-6-settings.png"));
            SettingsPopup.IsOpen = false;

            await DiagnosePanes(shotDir);
            DiagnoseBookmarks();
        }

        /// <summary>验证导航窗格、地址栏面包屑、状态栏是否随选择变化。</summary>
        private async Task DiagnosePanes(string shotDir)
        {
            TabModel tab = _activeTab;
            if (tab == null) return;

            ApplyPaneVisibility(true, false);
            await Task.Delay(400);

            Point navOrigin = NavPane.TranslatePoint(new Point(0, 0), this);
            Point viewOrigin = tab.Host.TranslatePoint(new Point(0, 0), this);

            App.Diag("步骤16 窗格: 导航列=" + NavPaneColumn.Width.Value +
                     " 导航可见=" + NavPane.Visibility +
                     " 导航原点=" + navOrigin.X.ToString("F0") + "," + navOrigin.Y.ToString("F0") +
                     " 视图原点=" + viewOrigin.X.ToString("F0") + "," + viewOrigin.Y.ToString("F0") +
                     " 视图尺寸=" + tab.Host.ActualWidth.ToString("F0") + "x" + tab.Host.ActualHeight.ToString("F0") +
                     " 树根=" + _navRoots.Count + " 此电脑子项=" +
                     (_navRootThisPc == null ? 0 : _navRootThisPc.Children.Count) +
                     " 状态栏=[" + StatusItemsText.Text + "][" + StatusSelectionText.Text + "]");

            App.Diag("步骤16b 面包屑: 段数=" + _crumbs.Count +
                     " 折叠=" + CountHiddenCrumbs() +
                     " 文本=[" + DescribeCrumbs() + "]" +
                     " 编辑态=" + _addressEditing +
                     " 字号=" + Typography.Scale.ToString("F2"));

            // 深层路径 + 窄窗口：前面的层级必须折叠，当前目录必须还在
            WindowState previousState = WindowState;
            double windowWidth = Width;

            WindowState = WindowState.Normal;
            Width = 780;
            await Task.Delay(700);

            string deep = @"C:\Windows\System32\DriverStore\FileRepository";

            if (tab.TryNavigateTo(deep))
            {
                await Task.Delay(1800);
                App.Diag("步骤16c 深层路径: 段数=" + _crumbs.Count +
                         " 折叠=" + CountHiddenCrumbs() +
                         " 文本=[" + DescribeCrumbs() + "]");

                Width = 900;
                await Task.Delay(900);
                App.Diag("步骤16d 窗口收窄: 宽=" + ActualWidth.ToString("F0") +
                         " 折叠=" + CountHiddenCrumbs() +
                         " 文本=[" + DescribeCrumbs() + "]" +
                         " | " + CaptureShot(shotDir, "shot-11-crumb-overflow.png"));

                Width = windowWidth;
                await Task.Delay(500);
            }

            // 编辑态：点空白处（这里直接调用）应切成文本框并带出完整路径
            EnterAddressEditMode();
            await Task.Delay(400);
            App.Diag("步骤16e 地址编辑态: 编辑=" + _addressEditing +
                     " 文本框可见=" + AddressBox.Visibility +
                     " 文本=[" + AddressBox.Text + "]");
            ExitAddressEditMode();

            // 字号：调到"特大"看排版会不会崩，再调回标准
            SetFontScale(Typography.Huge);
            await Task.Delay(900);
            App.Diag("步骤16f 特大字号: 缩放=" + Typography.Scale.ToString("F2") +
                     " 标签行高=" + TabStripRow.Height.Value.ToString("F0") +
                     " 状态行高=" + StatusRow.Height.Value.ToString("F0") +
                     " 面包屑=[" + DescribeCrumbs() + "]" +
                     " | " + CaptureShot(shotDir, "shot-12-font-huge.png"));

            SetFontScale(Typography.Normal);
            await Task.Delay(600);

            if (previousState == WindowState.Maximized) WindowState = WindowState.Maximized;

            // 回到有文件的目录，便于后面验证状态栏的选中详情
            tab.TryNavigateTo(@"C:\Windows\System32");
            await Task.Delay(1800);

            // 选中一个真实文件，状态栏应随之更新。
            // 图标视图里文件夹排在前，所以从后往前找更快命中文件。
            string file = null;
            int count = tab.Host.CountViewItems();
            for (int i = count - 1; i >= 0 && i >= count - 1500; i--)
            {
                string candidate = tab.Host.GetItemParsingName(i);
                if (string.IsNullOrEmpty(candidate)) continue;

                try
                {
                    if (File.Exists(candidate))
                    {
                        file = candidate;
                        break;
                    }
                }
                catch (Exception) { }
            }

            if (file != null)
            {
                bool selected = tab.Host.SelectItemByPath(file);
                await Task.Delay(1100);
                App.Diag("步骤17 选中文件: ok=" + selected + " 文件=" + file +
                         " 选择数=" + tab.Host.SelectionCount +
                         " 状态栏=[" + StatusItemsText.Text + "][" + StatusSelectionText.Text + "]" +
                         " 详情=[" + StatusDetailText.Text + "]" +
                         " 详情宽=" + StatusDetailText.ActualWidth.ToString("F0") +
                         " | " + CaptureShot(shotDir, "shot-8-selection.png"));
            }
            else
            {
                App.Diag("步骤17 选中文件: 当前目录里没找到可测文件");
            }

            DiagnoseFavoriteMenu(shotDir);
            DiagnoseTabMenu();
        }

        /// <summary>验证标签右键菜单同样能弹（它也踩过 ItemContainerStyle 的坑）。</summary>
        private void DiagnoseTabMenu()
        {
            if (TabItems == null || _tabs.Count == 0) return;

            var container = TabItems.ItemContainerGenerator.ContainerFromIndex(0) as DependencyObject;
            Border tabBorder = FindContextMenuOwner(container);

            if (tabBorder == null || tabBorder.ContextMenu == null)
            {
                App.Diag("步骤17c 标签右键: 没找到标签容器");
                return;
            }

            ContextMenu menu = tabBorder.ContextMenu;
            menu.PlacementTarget = tabBorder;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            menu.IsOpen = true;

            App.Diag("步骤17c 标签右键: 打开=" + menu.IsOpen + " 项数=" + menu.Items.Count);
            menu.IsOpen = false;
        }

        private static Border FindContextMenuOwner(DependencyObject root)
        {
            if (root == null) return null;

            var border = root as Border;
            if (border != null && border.ContextMenu != null) return border;

            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                Border found = FindContextMenuOwner(VisualTreeHelper.GetChild(root, i));
                if (found != null) return found;
            }

            return null;
        }

        /// <summary>验证收藏右键菜单真的会弹出来（不是"点了没反应"）。</summary>
        private void DiagnoseFavoriteMenu(string shotDir)
        {
            if (_bookmarks.Count == 0)
            {
                App.Diag("步骤17b 收藏右键: 没有收藏项，跳过");
                return;
            }

            // 造一个临时收藏，用真实的右键入口打开菜单
            var probe = new BookmarkItem("诊断右键", @"C:\Windows");
            _bookmarks.Add(probe);

            try
            {
                OpenFavoriteMenu(probe, FavoriteItems);
                App.Diag("步骤17b 收藏右键: 菜单=" + (_favoriteMenu != null && _favoriteMenu.IsOpen) +
                         " 项数=" + (_favoriteMenu == null ? -1 : _favoriteMenu.Items.Count) +
                         " 收藏数=" + _bookmarks.Count +
                         " | " + CaptureShot(shotDir, "shot-10-favmenu.png"));
            }
            finally
            {
                if (_favoriteMenu != null) _favoriteMenu.IsOpen = false;
                _bookmarks.Remove(probe);
            }
        }

        /// <summary>把原生视图窗口与 WPF 视图宿主的实际位置都打出来，用于定位遮挡问题。</summary>
        private string DescribeLayout()
        {
            if (_activeTab == null) return "无活动标签";

            Point view = _activeTab.Host.TranslatePoint(new Point(0, 0), this);

            var helper = new System.Windows.Interop.WindowInteropHelper(this);
            string hostRect = "?";

            if (_activeTab.Host.HostWindowHandle != IntPtr.Zero)
            {
                NativeRect rc;
                if (NativeMethods.GetWindowRect(_activeTab.Host.HostWindowHandle, out rc))
                {
                    hostRect = rc.Left + "," + rc.Top + " " + rc.Width + "x" + rc.Height;
                }
            }

            return "视图(WPF)=" + view.X + "," + view.Y +
                   " " + _activeTab.Host.ActualWidth.ToString("F0") + "x" + _activeTab.Host.ActualHeight.ToString("F0") +
                   " 视图(原生)=" + hostRect +
                   " 窗口=" + Width.ToString("F0") + "x" + Height.ToString("F0") +
                   " hwnd=" + helper.Handle.ToString("X");
        }

        /// <summary>验证收藏的增删改查（不动真实用户数据：改完还原）。</summary>
        private void DiagnoseBookmarks()
        {
            int before = _bookmarks.Count;

            var probe = new BookmarkItem("诊断收藏", @"C:\Windows");
            _bookmarks.Add(probe);
            int index = _bookmarks.IndexOf(probe);

            _bookmarks[index] = new BookmarkItem("诊断收藏-改名", probe.Path);
            bool renamed = _bookmarks[index].Name == "诊断收藏-改名";

            _bookmarks.RemoveAt(index);
            bool removed = _bookmarks.Count == before;

            App.Diag("步骤21 收藏操作: 初始=" + before +
                     " 新增=" + (index >= 0) +
                     " 重命名=" + renamed +
                     " 删除=" + removed +
                     " 结束=" + _bookmarks.Count);
        }

        /// <summary>
        /// 自检：向文件列表的空白区域投递一次双击，验证"双击空白返回上一级"是否生效。
        /// 只在诊断模式调用。
        /// </summary>
        private void SimulateBlankDoubleClick()
        {
            TabModel tab = _activeTab;
            if (tab == null || tab.Host.ViewWindowHandle == IntPtr.Zero) return;

            IntPtr listHwnd = IntPtr.Zero;
            NativeMethods.EnumChildWindows(tab.Host.ViewWindowHandle, (child, lParam) =>
            {
                var sb = new System.Text.StringBuilder(64);
                NativeMethods.GetClassName(child, sb, sb.Capacity);
                string cls = sb.ToString();
                if (cls == "DirectUIHWND" || cls == "SysListView32")
                {
                    listHwnd = child;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            if (listHwnd == IntPtr.Zero) return;

            NativeRect rc;
            NativeMethods.GetClientRect(listHwnd, out rc);
            if (rc.Width < 20 || rc.Height < 20) return;

            int x = rc.Width * 2 / 3;
            int y = rc.Height * 2 / 3;
            IntPtr clickParam = (IntPtr)((y << 16) | (x & 0xFFFF));

            NativeMethods.SendMessage(listHwnd, NativeMethods.WM_LBUTTONDBLCLK, IntPtr.Zero, clickParam);
        }

        private static string CaptureShot(string directory, string fileName)
        {
            try
            {
                Directory.CreateDirectory(directory);
                return ScreenCapture.CaptureWindowToFile(
                    Application.Current.MainWindow, Path.Combine(directory, fileName));
            }
            catch (Exception ex)
            {
                return "截图失败: " + ex.Message;
            }
        }

        #region 标签管理

        private TabModel CreateTab(string path)
        {
            var tab = new TabModel();
            tab.Host.DoubleClickBlankToGoUp = _settings.DoubleClickBlankToGoUp;
            tab.Host.ApplyTheme(ThemeManager.Current);

            // 查看方式与字号在建视图之前交给宿主，第一个目录就直接是用户要的样子
            tab.Host.ViewMode = _viewMode;
            tab.Host.ListFontSize = Typography.Size("FontSizeBase");

            tab.Host.Visibility = Visibility.Collapsed;
            tab.Host.StatusTextChanged += Host_StatusTextChanged;
            tab.Host.PasteCompleted += Host_PasteCompleted;
            tab.PropertyChanged += Tab_PropertyChanged;
            tab.NavigationFailed += Tab_NavigationFailed;

            ViewHostGrid.Children.Add(tab.Host);
            _tabs.Add(tab);

            ActivateTab(tab);
            NavigateWhenReady(tab, path);
            return tab;
        }

        private void NavigateWhenReady(TabModel tab, string path, int attempt = 0)
        {
            if (tab.Host.IsBrowserReady)
            {
                tab.NavigateTo(path);
                return;
            }

            // 宿主窗口由 WPF 在渲染阶段创建，这里等它就绪再发起首次导航。
            if (attempt > 120) return;

            Dispatcher.BeginInvoke(
                new Action(() => NavigateWhenReady(tab, path, attempt + 1)),
                DispatcherPriority.Loaded);
        }

        private void ActivateTab(TabModel tab)
        {
            if (tab == null) return;

            foreach (TabModel item in _tabs)
            {
                item.IsActive = ReferenceEquals(item, tab);
            }

            _activeTab = tab;
            _selectionSignature = string.Empty;
            _lastSelectionCount = 0;

            SyncAddressBar();
            UpdateCommandStates();
            OnActiveTabChanged();

            // 标签多了会被标签栏裁到视野外：切换到（或新建）某个标签时把它滚进来，
            // 用户才不会对着一个"看不见的当前页"发愣。
            BringActiveTabIntoView(tab);

            // 切标签 = 换目录，外壳那边跟着更新一次
            SyncShellWindowPath();
        }

        /// <summary>把指定标签滚进标签栏可视区（等布局更新完再做，否则算到的位置是旧的）。</summary>
        private void BringActiveTabIntoView(TabModel tab)
        {
            if (tab == null) return;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    FrameworkElement container = GetTabContainer(tab);
                    if (container != null) container.BringIntoView();
                }
                catch (Exception) { }
            }), DispatcherPriority.Background);
        }

        /// <summary>切标签或导航之后，把状态栏、详细信息栏重新对齐到新内容。</summary>
        private void OnActiveTabChanged()
        {
            UpdateContentVisibility();

            if (_activeTab == null)
            {
                _lastItemCount = -1;
                return;
            }

            SyncNavFirstTime();

            // “此电脑”是自绘视图：条目数与状态栏由 RefreshThisPcPanel 自己写，
            // 不要去问系统文件视图（那时它根本没建出来）。
            if (_activeTab.IsThisPcView) return;

            _lastItemCount = _activeTab.Host.IsBrowserReady ? _activeTab.Host.CountViewItems() : -1;
            UpdateItemCountStatus();
            RefreshSelectionUi(_activeTab, _activeTab.Host.SelectionCount);

            // 系统文件视图是异步填充的：刚创建时条目数经常还是 0，
            // 过一会儿再取一次才是真正的数量。
            ScheduleItemCountRefresh();
        }

        /// <summary>
        /// 只把导航树对到"启动时的那个目录"一次。
        ///
        /// 之后右边无论怎么换目录（双击文件夹、走地址栏、前进后退），
        /// 都不再回写树 —— 树只跟随用户自己的点击。否则用户一边浏览一边看着
        /// 左边高亮乱跳，很容易误点，也看不出自己是从哪儿点进来的。
        /// </summary>
        private void SyncNavFirstTime()
        {
            if (_navSyncedOnce || _activeTab == null) return;

            string path = _activeTab.ParsingName;

            // 标签刚建、还没导航完时路径是空的，等落到目录之后再对
            if (string.IsNullOrEmpty(path)) return;

            _navSyncedOnce = true;
            QueueNavSync(path);
        }

        /// <summary>
        /// 决定当前该显示哪个内容视图：系统文件视图，还是自绘的“此电脑”。
        /// HwndHost 永远画在 WPF 内容之上，所以非当前视图必须真正折叠起来。
        /// </summary>
        private void UpdateContentVisibility()
        {
            bool thisPc = _activeTab != null && _activeTab.IsThisPcView;
            bool custom = thisPc;

            foreach (TabModel item in _tabs)
            {
                if (item.Host == null) continue;

                bool show = !custom && ReferenceEquals(item, _activeTab);
                item.Host.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            }

            if (ThisPcPanel != null)
            {
                ThisPcPanel.Visibility = thisPc ? Visibility.Visible : Visibility.Collapsed;
                if (thisPc) RefreshThisPcPanel();
            }

            // 离开“此电脑”就停掉容量轮询；进来时（激活状态下）顺带开始
            UpdateDriveCapacityPolling(thisPc);
        }

        private DispatcherTimer _itemCountTimer;

        private void ScheduleItemCountRefresh()
        {
            if (_itemCountTimer == null)
            {
                _itemCountTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
                _itemCountTimer.Tick += (s, e) =>
                {
                    _itemCountTimer.Stop();
                    RefreshItemCount();
                };
            }

            _itemCountTimer.Stop();
            _itemCountTimer.Start();
        }

        private void RefreshItemCount()
        {
            if (_activeTab == null) return;
            if (_activeTab.IsCustomView) return;

            int count = _activeTab.Host.IsBrowserReady ? _activeTab.Host.CountViewItems() : -1;
            if (count == _lastItemCount) return;

            _lastItemCount = count;
            UpdateItemCountStatus();

            if (_activeTab.Host.SelectionCount == 0)
            {
                RefreshSelectionUi(_activeTab, 0);
            }
        }

        private void CloseTab(TabModel tab)
        {
            if (tab == null) return;

            int index = _tabs.IndexOf(tab);
            if (index < 0) return;

            tab.PropertyChanged -= Tab_PropertyChanged;
            tab.NavigationFailed -= Tab_NavigationFailed;
            tab.Host.StatusTextChanged -= Host_StatusTextChanged;
            tab.Host.PasteCompleted -= Host_PasteCompleted;

            ViewHostGrid.Children.Remove(tab.Host);
            // HwndHost 不会因移除出可视化树而自动销毁：不 Dispose 就会泄漏整套
            // 原生窗口 + IShellView/IShellFolder 的 COM 引用 + PIDL。频繁开关标签会持续累积。
            try { tab.Host.Dispose(); }
            catch (Exception) { }
            _tabs.Remove(tab);

            if (_tabs.Count == 0)
            {
                Close();
                return;
            }

            if (ReferenceEquals(_activeTab, tab))
            {
                int nextIndex = Math.Min(index, _tabs.Count - 1);
                ActivateTab(_tabs[nextIndex]);
            }
            else
            {
                UpdateCommandStates();
            }
        }

        /// <summary>
        /// 关掉全部标签，但不触发关窗（收进托盘时用）。
        /// 每个标签仍按 CloseTab 的方式解绑事件、移除宿主并 Dispose，原生视图和 COM 引用
        /// 一起释放，后台只剩接管钩子与托盘图标。
        /// </summary>
        private void CloseAllTabs()
        {
            if (_tabs.Count == 0) return;

            int closed = _tabs.Count;
            _dragTab = null;
            _dragActive = false;

            foreach (TabModel tab in _tabs.ToList())
            {
                tab.PropertyChanged -= Tab_PropertyChanged;
                tab.NavigationFailed -= Tab_NavigationFailed;
                tab.Host.StatusTextChanged -= Host_StatusTextChanged;
                tab.Host.PasteCompleted -= Host_PasteCompleted;

                ViewHostGrid.Children.Remove(tab.Host);
                try { tab.Host.Dispose(); }
                catch (Exception) { }
                _tabs.Remove(tab);
            }

            _activeTab = null;
            _selectionSignature = string.Empty;
            _lastSelectionCount = 0;
            _lastItemCount = -1;

            UpdateContentVisibility();
            UpdateCommandStates();
            SyncAddressBar();
            App.Diag("已关闭全部标签: " + closed + " 个");
        }

        /// <summary>
        /// 收进托盘时标签已经全部关掉：再次显示窗口（托盘双击 / 外部请求）时补回一个标签，
        /// 回到关窗前所在的目录（SaveSettings 已经记下 LastPath）。
        /// </summary>
        private void EnsureAtLeastOneTab()
        {
            if (_tabs.Count > 0) return;

            string path = _settings.LastPath;
            if (string.IsNullOrWhiteSpace(path)) path = ThisPcPath;
            CreateTab(path);
            App.Diag("无标签可显示，已自动新建标签: " + path);
        }

        private void SwitchTab(int offset)
        {
            if (_tabs.Count < 2 || _activeTab == null) return;

            int index = _tabs.IndexOf(_activeTab);
            int next = (index + offset) % _tabs.Count;
            if (next < 0) next += _tabs.Count;

            ActivateTab(_tabs[next]);
        }

        private void Tab_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            var tab = sender as TabModel;
            if (!ReferenceEquals(tab, _activeTab)) return;

            if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == "ParsingName")
            {
                SyncAddressBar();
                // 目录变了：把新路径报给外壳（外部工具靠它取"当前目录"）
                SyncShellWindowPath();
            }

            // 在“此电脑”与系统视图之间切换：立刻换内容，别留在旧画面上
            if (e.PropertyName == "IsCustomView" || e.PropertyName == "IsThisPcView")
            {
                UpdateContentVisibility();
            }

            // 导航成功（目录变了）说明上一条错误提示已经过时。
            if (e.PropertyName == "ParsingName")
            {
                HideInfoBar();
                OnActiveTabChanged();

                // 启动耗时打点：第一次真正落进一个目录（这一下最贵，要建 Shell 视图）。
                if (!_startupNavMarked && !string.IsNullOrEmpty(tab.ParsingName))
                {
                    _startupNavMarked = true;
                    StartupClock.Mark("首个目录已进入: " + tab.ParsingName);
                }
            }

            UpdateCommandStates();
        }

        private void Tab_NavigationFailed(object sender, string target)
        {
            if (!ReferenceEquals(sender, _activeTab)) return;

            SyncAddressBar();

            var tab = sender as TabModel;
            if (tab == null) return;

            // 启动时如果上次的目录已经不存在（例如移动硬盘被拔掉），
            // 退回到"此电脑"，不要留一个空白窗口。
            if (string.IsNullOrEmpty(tab.ParsingName) && !_fallbackToThisPc)
            {
                _fallbackToThisPc = true;
                tab.TryNavigateTo(ThisPcPath);
            }

            if (!string.IsNullOrEmpty(tab.LastError))
            {
                ShowInfoBar(tab.LastError);
            }
        }

        #endregion

        #region 导航命令

        private void SyncAddressBar()
        {
            if (AddressBox == null) return;

            _addressHasError = false;

            if (_activeTab != null)
            {
                _suppressAddressUpdate = true;
                AddressBox.Text = GetAddressText(_activeTab, true);
                _suppressAddressUpdate = false;

                RebuildCrumbs(_activeTab);
            }

            // 导航已经落地，编辑态自然结束（框里保留的是新路径）。
            ExitAddressEditMode();
        }

        /// <summary>
        /// 地址栏显示规则：文件系统路径显示完整路径；虚拟位置（此电脑 / 控制面板…）
        /// 在面包屑里显示友好名称，切到编辑态时留空 —— CLSID 那种串对用户没有意义。
        /// </summary>
        private static string GetAddressText(TabModel tab, bool editing)
        {
            if (tab == null) return string.Empty;

            string parsing = tab.ParsingName ?? string.Empty;
            bool virtualFolder = IsVirtualPath(parsing);

            if (virtualFolder) return editing ? string.Empty : (tab.Title ?? string.Empty);
            return parsing;
        }

        private static bool IsVirtualPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;

            return path.StartsWith("::", StringComparison.Ordinal) ||
                   path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase);
        }

        private void UpdateCommandStates()
        {
            bool has = _activeTab != null;

            BackButton.IsEnabled = has && _activeTab.CanGoBack;
            ForwardButton.IsEnabled = has && _activeTab.CanGoForward;
            UpButton.IsEnabled = has && _activeTab.CanGoUp;
            RefreshButton.IsEnabled = has;
        }

        private void NavigateFromAddressBar()
        {
            if (_activeTab == null) return;

            string typed = (AddressBox.Text ?? string.Empty).Trim();

            // 空地址（“此电脑”等虚拟位置点开地址栏就是这个状态）：直接退出编辑，
            // 不要拿空串去解析，更不要弹“路径无效”。
            if (typed.Length == 0)
            {
                _addressHasError = false;
                AddressBox.Text = GetAddressText(_activeTab, false);
                ExitAddressEditMode();
                Keyboard.ClearFocus();
                return;
            }

            // 地址栏在非编辑态显示的是虚拟文件夹的友好名称（如"此电脑"），
            // 用户直接回车不该被当成路径去解析。
            if (!string.IsNullOrEmpty(_activeTab.ParsingName) &&
                _activeTab.ParsingName.StartsWith("::", StringComparison.Ordinal) &&
                string.Equals(typed, _activeTab.Title, StringComparison.OrdinalIgnoreCase))
            {
                _addressHasError = false;
                AddressBox.Text = GetAddressText(_activeTab, false);
                Keyboard.ClearFocus();
                return;
            }

            AddressResult result = AddressResolver.Resolve(typed, _activeTab.ParsingName);

            // 控制面板这一族（含"所有控制面板项"）不再在程序内显示：
            // 地址栏里敲进来也按快捷方式处理，交给系统窗口。
            if (result.Kind != AddressKind.Invalid && !string.IsNullOrEmpty(result.Target) &&
                NavTreeBuilder.IsControlPanelPath(result.Target))
            {
                _addressHasError = false;
                AddressBox.Text = GetAddressText(_activeTab, false);
                Keyboard.ClearFocus();
                OpenControlPanelShortcut();
                return;
            }

            switch (result.Kind)
            {
                case AddressKind.Invalid:
                    // 关键：输入无效时绝不导航，停在原地并把光标留在地址栏，
                    // 避免"打错一个字却跳到别的目录"。
                    _addressHasError = true;
                    ShowInfoBar(result.Message);
                    AddressBox.Focus();
                    AddressBox.SelectAll();
                    return;

                case AddressKind.File:
                    _addressHasError = false;
                    AddressBox.Text = GetAddressText(_activeTab, false);
                    Keyboard.ClearFocus();
                    // 与系统资源管理器一致：地址栏里输入的是文件，就用默认程序打开它。
                    OpenWithShell(result.Target);
                    return;

                default:
                    if (_activeTab.TryNavigateTo(result.Target))
                    {
                        _addressHasError = false;
                        HideInfoBar();
                        Keyboard.ClearFocus();
                        SyncAddressBar();
                    }
                    else
                    {
                        _addressHasError = true;
                        ShowInfoBar(string.IsNullOrEmpty(_activeTab.LastError)
                            ? "无法打开“" + typed + "”"
                            : _activeTab.LastError);
                    }
                    return;
            }
        }

        /// <summary>进入目录并在其中选中指定文件（地址栏输入文件路径等外部定位都走这里）。</summary>
        private void NavigateToLocationAndSelect(string directory, string filePath)
        {
            if (_activeTab == null) return;
            if (string.IsNullOrEmpty(directory)) return;

            if (!_activeTab.TryNavigateTo(directory))
            {
                ShowInfoBar(string.IsNullOrEmpty(_activeTab.LastError)
                    ? "无法打开“" + directory + "”"
                    : _activeTab.LastError);
                return;
            }

            HideInfoBar();
            SelectAfterNavigation(_activeTab, filePath);
        }

        /// <summary>导航完成后立即尝试选中；视图可能还在填充，失败就再试两次。</summary>
        private void SelectAfterNavigation(TabModel tab, string filePath, int attempt = 0)
        {
            if (tab == null || string.IsNullOrEmpty(filePath)) return;

            if (tab.Host.SelectItemByPath(filePath)) return;
            if (attempt >= 2) return;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
                timer.Tick += (s, e) =>
                {
                    timer.Stop();
                    SelectAfterNavigation(tab, filePath, attempt + 1);
                };
                timer.Start();
            }), DispatcherPriority.Background);
        }

        private void OpenWithShell(string path)
        {
            try
            {
                System.Diagnostics.Process.Start(
                    new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
                ShowInfoBar("已用默认程序打开：" + Path.GetFileName(path));
            }
            catch (Exception ex)
            {
                ShowInfoBar("无法打开“" + Path.GetFileName(path) + "”：" + ex.Message);
            }
        }

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            if (_activeTab != null) _activeTab.GoBack();
        }

        private void Forward_Click(object sender, RoutedEventArgs e)
        {
            if (_activeTab != null) _activeTab.GoForward();
        }

        private void Up_Click(object sender, RoutedEventArgs e)
        {
            if (_activeTab != null) _activeTab.GoUp();
        }

        private void Refresh_Click(object sender, RoutedEventArgs e)
        {
            if (_activeTab == null) return;

            if (_activeTab.IsThisPcView)
            {
                // 静默重读：磁贴不先清空，容量原地更新，选中项不丢
                RefreshThisPcPanel(true);
                return;
            }

            _activeTab.Refresh();
        }

        #endregion

        #region 查看方式

        private void ViewModeButton_Click(object sender, RoutedEventArgs e)
        {
            UpdateViewModeChecks();
            ViewModePopup.IsOpen = true;
        }

        private void ViewModeOption_Click(object sender, RoutedEventArgs e)
        {
            ViewModePopup.IsOpen = false;

            var button = sender as Button;
            if (button == null) return;

            SetViewMode(FileViewModes.Parse(button.Tag as string, _viewMode));
        }

        /// <summary>
        /// 统一设置所有目录的查看方式：记住这一份，当前视图立即生效，
        /// 之后每个新目录建视图时也直接用它。
        /// </summary>
        private void SetViewMode(FileViewMode mode)
        {
            _viewMode = mode;
            _settings.ViewMode = FileViewModes.ToKey(mode);
            SaveSettings();
            UpdateViewModeChecks();

            foreach (TabModel tab in _tabs)
            {
                // 值没变时宿主会直接返回，不会白刷一遍
                if (tab.Host != null) tab.Host.ViewMode = mode;
            }

            // 当前这一屏到底切没切过去（"此电脑"是自绘的，本来就切不了）
            bool anyApplied = _activeTab != null && !_activeTab.IsCustomView &&
                              _activeTab.Host != null && _activeTab.Host.CountViewItems() >= 0;

            // 这个位置是自绘的（盘符磁贴），看不到变化，说一句免得用户以为设置没生效。
            if (_activeTab != null && _activeTab.IsThisPcView)
            {
                ShowInfoBar("“此电脑”固定用磁贴显示；“" + FileViewModes.Describe(mode) +
                            "”已应用到其它目录。");
            }
            else if (!anyApplied && _activeTab != null && _activeTab.Host != null &&
                     !string.IsNullOrEmpty(_activeTab.Host.LastViewModeError))
            {
                // 视图本身不支持（少数虚拟目录），如实告诉用户
                ShowInfoBar(_activeTab.Host.LastViewModeError);
            }

            App.Diag("查看方式: " + FileViewModes.ToKey(mode) +
                     " 生效=" + (anyApplied ? "是" : "否") +
                     " 提示=" + (_activeTab == null || _activeTab.Host == null
                         ? "-" : (_activeTab.Host.LastViewModeError ?? "-")));
        }

        private void UpdateViewModeChecks()
        {
            MarkViewCheck(ViewCheckExtraLargeIcons, _viewMode == FileViewMode.ExtraLargeIcons);
            MarkViewCheck(ViewCheckLargeIcons, _viewMode == FileViewMode.LargeIcons);
            MarkViewCheck(ViewCheckMediumIcons, _viewMode == FileViewMode.MediumIcons);
            MarkViewCheck(ViewCheckSmallIcons, _viewMode == FileViewMode.SmallIcons);
            MarkViewCheck(ViewCheckList, _viewMode == FileViewMode.List);
            MarkViewCheck(ViewCheckDetails, _viewMode == FileViewMode.Details);
            MarkViewCheck(ViewCheckTiles, _viewMode == FileViewMode.Tiles);
        }

        private static void MarkViewCheck(TextBlock mark, bool selected)
        {
            if (mark != null) mark.Text = selected ? "✓" : string.Empty;
        }

        #endregion

        #region 左侧导航窗格

        /// <summary>
        /// 建树：结构与资源管理器一致 —— 快速访问 / 此电脑 / 网络 / 控制面板。
        /// 子目录一律等展开时再枚举，避免启动时把整台机器的目录读一遍。
        /// </summary>
        private void BuildNavigation()
        {
            _navRoots.Clear();
            _navRootThisPc = null;

            List<NavNode> roots = NavTreeBuilder.BuildRoots(_bookmarks.ToList());
            foreach (NavNode root in roots)
            {
                _navRoots.Add(root);
                if (root.Kind == NavNodeKind.ThisPc) _navRootThisPc = root;
            }

            if (NavTree != null) NavTree.ItemsSource = _navRoots;

            // 根节点图标（此电脑 / 网络 / 控制面板）在后台线程取：
            // "网络"那一下要走 Shell 的网络命名空间，机器慢的时候能卡一两秒，
            // 不能算在开窗上（取到之前那一格图标是空的，几毫秒后补上）。
            NavTreeBuilder.ResolveRootIconsAsync(_navRoots);

            // 展开放在首帧之后：读驱动器 + 取盘符图标要碰磁盘，别拖慢窗口出现。
            Dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() =>
                {
                    foreach (NavNode root in _navRoots)
                    {
                        if (root.Kind == NavNodeKind.QuickAccess || root.Kind == NavNodeKind.ThisPc)
                        {
                            root.IsExpanded = true;
                        }
                    }
                }));
        }

        /// <summary>收藏变化后重建“快速访问”的子项（不重排整棵树）。</summary>
        private void RefreshNavQuickAccess()
        {
            NavNode quick = _navRoots.FirstOrDefault(n => n.Kind == NavNodeKind.QuickAccess);
            if (quick == null) return;

            quick.Invalidate();
            if (quick.IsExpanded) quick.Load();
        }

        /// <summary>
        /// 重新读盘符（插拔 U 盘 / 手机、映射网络盘之后调用）。
        /// 后台枚举完再原地比对替换：盘符没变就不动树（设备消息常连发几条，
        /// 全量重建会把已展开的目录收起来、还闪一下），变了也只换驱动器那几项。
        /// </summary>
        private void RefreshNavDrives()
        {
            if (_navRootThisPc == null) return;

            if (!_navRootThisPc.IsExpanded)
            {
                _navRootThisPc.Invalidate();
                _navRootThisPc.Load();
                return;
            }

            NavTreeBuilder.RefreshDriveNodesAsync(_navRootThisPc);
        }

        private void ToggleNavPane_Click(object sender, RoutedEventArgs e)
        {
            ApplyPaneVisibility(!_navPaneVisible, true);
        }

        private void ApplyPaneVisibility(bool nav, bool persist)
        {
            _navPaneVisible = nav;

            if (NavPane != null)
            {
                NavPane.Visibility = nav ? Visibility.Visible : Visibility.Collapsed;
                NavPaneColumn.Width = new GridLength(nav ? NavPaneWidth : 0);
            }

            if (NavPaneCheck != null) NavPaneCheck.Text = nav ? "✓" : string.Empty;
            if (NavPaneButton != null) NavPaneButton.Opacity = nav ? 1.0 : 0.55;

            if (persist)
            {
                _settings.ShowNavPane = nav;
                SaveSettings();
            }

            if (nav)
            {
                RefreshNavDrives();

                // 重新打开窗格时不抢高亮：只在还没对过一次时补一次
                SyncNavFirstTime();
            }
        }

        #region 导航树交互

        private void NavTree_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // 点在展开箭头上：交给 ToggleButton，别在这里再切一次
            if (FindAncestor<ToggleButton>(e.OriginalSource as DependencyObject) != null) return;

            TreeViewItem item = FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject);
            if (item == null) return;

            var node = item.DataContext as NavNode;
            if (node == null) return;

            // "控制面板"只是一条外部快捷方式：按下就直接交给系统打开。
            // 这里把事件吃掉，让它不参与本程序的选中 / 导航 —— 否则连点两下会开两个窗口。
            if (NavTreeBuilder.IsControlPanelPath(node.Path))
            {
                e.Handled = true;
                OpenControlPanelShortcut();
                return;
            }

            // "快速访问"是纯容器根节点：点一下只展开或收起，不做导航。
            // "此电脑"虽也是根节点，但要当普通位置处理 —— 走下面的原生选中流程，
            // 首次点击靠 SelectedItemChanged 导航，重复点击靠末尾那行兜底。
            if (node.IsRoot && node.Kind != NavNodeKind.Place && node.Kind != NavNodeKind.ThisPc)
            {
                if (node.ShowExpander)
                {
                    node.IsExpanded = !node.IsExpanded;
                    e.Handled = true;
                }
                return;
            }

            // 再点一次"已经选中"的那一条：TreeView 不会再发 SelectedItemChanged，
            // 而这时右边可能早就浏览到别的目录了，得靠这里补一次导航。
            if (node.IsSelected) NavigateFromNavNode(node);
        }

        private void NavTree_SelectedItemChanged(object sender,
            RoutedPropertyChangedEventArgs<object> e)
        {
            if (_suppressNavSelection) return;

            var node = e.NewValue as NavNode;
            if (node == null) return;

            NavigateFromNavNode(node);
        }

        /// <summary>
        /// 用户点了导航树上的某一项 → 右边定位到该目录。
        /// 这是右边内容变化的唯一"树驱动"入口（其余方式进的目录不回写树）。
        /// </summary>
        private void NavigateFromNavNode(NavNode node)
        {
            // 根节点里"网络""控制面板""此电脑"是可导航的位置，只有"快速访问"是纯容器。
            if (node.IsRoot && node.Kind == NavNodeKind.QuickAccess) return;
            if (string.IsNullOrEmpty(node.Path) || _activeTab == null) return;

            // "控制面板"在本程序里只是一条快捷方式：控制面板是 DirectUI 分类视图，
            // 摊开成一堆磁贴既费内存又难用，改为直接交给系统窗口打开，程序内不展示。
            if (NavTreeBuilder.IsControlPanelPath(node.Path))
            {
                OpenControlPanelShortcut();
                return;
            }

            // 已经在这个目录里，就不用再导航一次（否则系统视图会白刷新一遍）
            if (PathEquals(node.Path, _activeTab.ParsingName)) return;

            if (_activeTab.TryNavigateTo(node.Path)) return;

            string error = _activeTab.LastError;
            string fallback = _activeTab.ParsingName;
            if (!string.IsNullOrEmpty(fallback)) _activeTab.TryNavigateTo(fallback);

            // 控制面板这类分类视图拒绝在我们的宿主里建窗口（返回 S_FALSE），
            // 与其留一片空白，不如交给系统资源管理器去开 —— 和第三方浏览器的做法一致。
            if (IsShellNamespacePath(node.Path) && OpenWithSystemExplorer(node.Path))
            {
                ShowInfoBar("“" + node.Name + "”需要系统资源管理器显示，已在新窗口打开");
                return;
            }

            ShowInfoBar(string.IsNullOrEmpty(error) ? "无法打开该位置：" + node.Path : error);
        }


        /// <summary>shell 命名空间路径（"::", "shell:"）不是真实目录，判断时不能读盘。</summary>
        private static bool IsShellNamespacePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            return path.StartsWith("::", StringComparison.Ordinal) ||
                   path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>交给系统资源管理器打开（控制面板这类视图只有它能显示）。</summary>
        private static bool OpenWithSystemExplorer(string path)
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
                return true;
            }
            catch (Exception ex)
            {
                App.Note("调起系统资源管理器失败: " + path + " -> " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 控制面板在本程序里只是一条"快捷方式"：点侧栏那一项就用系统窗口打开它，
        /// 不再把控制面板的分类 / 各项设置铺成磁贴画在程序里。
        /// </summary>
        private void OpenControlPanelShortcut()
        {
            if (!OpenWithSystemExplorer(NavTreeBuilder.ControlPanelPath))
            {
                ShowInfoBar("无法打开控制面板");
                return;
            }

            ShowInfoBar("控制面板已在系统窗口打开（本程序不内置控制面板视图）");

            // 点完树里的高亮会停在这一行，可右边内容一点没变 —— 拉回当前目录，别误导。
            if (_activeTab != null && !string.IsNullOrEmpty(_activeTab.ParsingName))
            {
                QueueNavSync(_activeTab.ParsingName);
            }
        }

        private void NavTree_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            TreeViewItem item = FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject);
            if (item == null) return;

            var node = item.DataContext as NavNode;
            if (node == null || node.Bookmark == null) return;

            OpenFavoriteMenu(node.Bookmark, item);
            e.Handled = true;
        }

        private string _pendingNavSync;
        private bool _navSyncQueued;
        private DispatcherTimer _navSyncTimer;

        /// <summary>
        /// 延迟到界面空闲再同步树的选中项。
        /// 导航完成的通知是在 Shell 自己的调用栈里发出来的，此时去读盘、取图标
        /// 会踩到 Shell 的重入，直接把进程带走，所以必须让它先返回。
        /// </summary>
        private void QueueNavSync(string path)
        {
            _pendingNavSync = path;

            if (_navSyncQueued) return;
            _navSyncQueued = true;

            // 给系统视图留出一小段时间把首帧画完，再去做树的读盘 / 展开，
            // 两边挤在一起容易踩到 Shell 的重入。
            if (_navSyncTimer == null)
            {
                _navSyncTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
                _navSyncTimer.Tick += (s2, e2) =>
                {
                    _navSyncTimer.Stop();
                    _navSyncQueued = false;

                    string target = _pendingNavSync;
                    _pendingNavSync = null;
                    if (!string.IsNullOrEmpty(target)) SyncNavToPath(target);
                };
            }

            _navSyncTimer.Stop();
            _navSyncTimer.Start();
        }

        /// <summary>把当前目录在树里点亮；路径较深时会逐级展开，把它露出来。</summary>
        private void SyncNavToPath(string path)
        {
            if (NavTree == null || _navRoots.Count == 0) return;
            if (!_navPaneVisible) return;

            App.Diag("导航树同步: " + path);

            NavNode match = FindNavNode(path);

            _suppressNavSelection = true;
            try
            {
                ClearNavSelection();
                if (match != null)
                {
                    match.IsSelected = true;

                    // 被选中的节点可能在视口外（控制面板排在树的最末尾），滚过去
                    var container = FindTreeContainer(NavTree, match);
                    if (container != null) container.BringIntoView();
                }
            }
            finally
            {
                _suppressNavSelection = false;
            }
        }

        /// <summary>在树里找某个节点对应的 TreeViewItem（逐层下钻，找不到返回 null）。</summary>
        private static TreeViewItem FindTreeContainer(ItemsControl parent, object item)
        {
            if (parent == null) return null;

            var direct = parent.ItemContainerGenerator.ContainerFromItem(item) as TreeViewItem;
            if (direct != null) return direct;

            foreach (object child in parent.Items)
            {
                var container = parent.ItemContainerGenerator.ContainerFromItem(child) as TreeViewItem;
                if (container == null) continue;

                TreeViewItem found = FindTreeContainer(container, item);
                if (found != null) return found;
            }

            return null;
        }

        private void ClearNavSelection()
        {
            foreach (NavNode root in _navRoots)
            {
                ClearNavSelection(root);
            }
        }

        private static void ClearNavSelection(NavNode node)
        {
            if (node == null) return;
            node.IsSelected = false;

            foreach (NavNode child in node.Children)
            {
                ClearNavSelection(child);
            }
        }

        private NavNode FindNavNode(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;

            // 虚拟位置（此电脑 / 网络 / 控制面板）与已展开的分支：直接找
            foreach (NavNode root in _navRoots)
            {
                NavNode hit = FindLoaded(root, path);
                if (hit != null) return hit;
            }

            if (!IsFileSystemPath(path)) return null;

            // 文件系统路径：从“此电脑”逐级展开，把当前目录露出来（Win 资源管理器也是这个行为）
            NavNode current = _navRootThisPc;
            if (current == null) return null;

            List<string> chain = BuildAncestorChain(path);
            if (chain.Count == 0) return null;

            foreach (string ancestor in chain)
            {
                if (!current.IsExpanded) current.IsExpanded = true;

                NavNode next = current.Children.FirstOrDefault(c => PathEquals(c.Path, ancestor));
                if (next == null) return null;
                current = next;
            }

            return current;
        }

        private static NavNode FindLoaded(NavNode node, string path)
        {
            if (node == null) return null;
            if (PathEquals(node.Path, path)) return node;

            foreach (NavNode child in node.Children)
            {
                if (!child.IsExpanded) continue;

                NavNode hit = FindLoaded(child, path);
                if (hit != null) return hit;
            }

            return null;
        }

        private static bool IsFileSystemPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (path.StartsWith("\\\\", StringComparison.Ordinal)) return true;
            return path.Length > 2 && path[1] == ':' && (path[2] == '\\' || path[2] == '/');
        }

        /// <summary>"C://Windows//System32" → ["C://", "C://Windows", "C://Windows//System32"]</summary>
        private static List<string> BuildAncestorChain(string path)
        {
            var result = new List<string>();

            string full = path;
            try { full = Path.GetFullPath(path.Replace('/', '\\')); }
            catch (Exception) { }

            full = full.TrimEnd('\\');
            if (full.Length == 2 && full[1] == ':') full += "\\";
            if (full.StartsWith("\\\\", StringComparison.Ordinal)) return result;

            string[] parts = full.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return result;

            string acc = parts[0] + "\\";
            result.Add(acc);

            for (int i = 1; i < parts.Length; i++)
            {
                acc = acc.TrimEnd('\\') + "\\" + parts[i];
                result.Add(acc);
            }

            return result;
        }

        private static bool PathEquals(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;

            return string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }

        private static T FindAncestor<T>(DependencyObject start) where T : DependencyObject
        {
            DependencyObject current = start;

            while (current != null)
            {
                var typed = current as T;
                if (typed != null) return typed;

                // 内容元素（Run/TextBlock）不在视觉树里，得先走逻辑父级
                var content = current as ContentElement;
                if (content != null)
                {
                    current = ContentOperations.GetParent(content);
                    if (current == null)
                    {
                        var frameworkContent = content as FrameworkContentElement;
                        if (frameworkContent != null) current = frameworkContent.Parent;
                    }
                    continue;
                }

                current = VisualTreeHelper.GetParent(current);
            }

            return null;
        }

        #endregion

        #region “此电脑”自绘视图

        private void ThisPcPanel_OpenRequested(object sender, string path)
        {
            if (_activeTab == null || string.IsNullOrEmpty(path)) return;

            if (!_activeTab.TryNavigateTo(path))
            {
                ShowInfoBar(string.IsNullOrEmpty(_activeTab.LastError)
                    ? "无法打开该位置：" + path
                    : _activeTab.LastError);
            }
        }

        /// <summary>“此电脑”磁贴右键「在新标签页中打开」。</summary>
        private void ThisPcPanel_OpenInNewTabRequested(object sender, string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            CreateTab(path);
        }

        /// <summary>“此电脑”磁贴右键「复制路径」。</summary>
        private void ThisPcPanel_CopyPathRequested(object sender, string path)
        {
            CopyPathToClipboard(path, false);
        }

        /// <summary>重建“此电脑”里的文件夹与驱动器磁贴（可用空间要现读）。</summary>
        /// <param name="keepCurrent">
        /// true = 后台读完再换（设备插拔时用）：先保留当前这屏，避免整页先清空再跳回来。
        /// </param>
        private void RefreshThisPcPanel(bool keepCurrent = false)
        {
            if (ThisPcPanel == null) return;

            var folders = new List<ThisPcFolder>();

            AddThisPcFolder(folders, "3D 对象", NavTreeBuilder.Objects3DPath);
            AddThisPcFolder(folders, "桌面", NavTreeBuilder.DesktopPath);
            AddThisPcFolder(folders, "文档", NavTreeBuilder.DocumentsPath);
            AddThisPcFolder(folders, "下载", NavTreeBuilder.DownloadsPath);
            AddThisPcFolder(folders, "图片", NavTreeBuilder.PicturesPath);
            AddThisPcFolder(folders, "音乐", NavTreeBuilder.MusicPath);
            AddThisPcFolder(folders, "视频", NavTreeBuilder.VideosPath);

            // 驱动器放到后台线程读（容量、卷标、网络盘都会碰 I/O），
            // 先给一版"只有文件夹"的界面，读完再补 —— 别让首屏等在这儿。
            if (!keepCurrent)
            {
                ThisPcPanel.Load(folders, new List<DriveTile>(), true);
                ApplyThisPcStatus();
            }

            ReadDriveTilesAsync(folders, ++_thisPcDriveGeneration, keepCurrent);
        }

        /// <summary>“此电脑”视图的驱动器是后台读的，过期结果不能回填（连续切目录会连发几次）。</summary>
        private int _thisPcDriveGeneration;

        /// <summary>上次摆上界面的驱动器/设备指纹：设备事件刷新时若没变就不重排磁贴。</summary>
        private string _lastDriveTileSignature = string.Empty;

        /// <summary>
        /// “此电脑”视图停在屏幕上时，别的程序（或本程序另一个标签）还在往磁盘里写东西，
        /// 「可用空间」要自己跟上，不能只在切目录/按 F5 时才读一次。
        /// 只在窗口激活且当前确实在看“此电脑”时轮询。
        /// </summary>
        private static readonly TimeSpan DriveCapacityPollInterval = TimeSpan.FromSeconds(3);

        private DispatcherTimer _driveCapacityTimer;

        /// <summary>后台正在读驱动器磁贴的线程数（网络盘卡住时可能很久）：轮询不叠加请求。</summary>
        private int _driveTilesReads;

        private bool DriveTilesReading
        {
            get { return System.Threading.Volatile.Read(ref _driveTilesReads) > 0; }
        }

        /// <summary>按当前状态开/关容量轮询：只有「窗口激活 + 正在看此电脑」才跑。</summary>
        private void UpdateDriveCapacityPolling(bool thisPcVisible)
        {
            bool shouldRun = thisPcVisible && IsActive && IsVisible &&
                             _activeTab != null && _activeTab.IsThisPcView;

            if (!shouldRun)
            {
                if (_driveCapacityTimer != null) _driveCapacityTimer.Stop();
                return;
            }

            if (_driveCapacityTimer == null)
            {
                _driveCapacityTimer = new DispatcherTimer { Interval = DriveCapacityPollInterval };
                _driveCapacityTimer.Tick += (s, e) =>
                {
                    if (_activeTab == null || !_activeTab.IsThisPcView || !IsActive || !IsVisible)
                    {
                        _driveCapacityTimer.Stop();
                        return;
                    }
                    if (DriveTilesReading) return;   // 上一轮还没读完，不叠线程
                    RefreshThisPcPanel(true);
                };
            }

            if (!_driveCapacityTimer.IsEnabled) _driveCapacityTimer.Start();
        }

        private static string DriveTileSignature(IList<DriveTile> tiles)
        {
            if (tiles == null || tiles.Count == 0) return string.Empty;

            var sb = new System.Text.StringBuilder();
            foreach (DriveTile tile in tiles)
            {
                if (tile == null) continue;
                sb.Append(tile.Path).Append('|').Append(tile.Name).Append('|').Append(tile.UsageText).Append('\n');
            }
            return sb.ToString();
        }

        /// <summary>上一次界面上的驱动器集合（判断盘符/名称/顺序是否没变，只容量变了）。</summary>
        private List<DriveTile> _lastDrivesSnapshot;

        private static bool SameDriveSet(IList<DriveTile> a, IList<DriveTile> b)
        {
            if (a == null || b == null || a.Count != b.Count) return false;

            for (int i = 0; i < a.Count; i++)
            {
                DriveTile x = a[i], y = b[i];
                if (x == null || y == null) return false;
                if (!string.Equals(x.Path, y.Path, StringComparison.OrdinalIgnoreCase)) return false;
                if (!string.Equals(x.Name, y.Name, StringComparison.Ordinal)) return false;
            }
            return true;
        }

        private void ReadDriveTilesAsync(IList<ThisPcFolder> folders, int generation, bool skipIfUnchanged)
        {
            System.Threading.Interlocked.Increment(ref _driveTilesReads);
            var thread = new Thread(() =>
            {
                var drives = new List<DriveTile>();
                try
                {

                // 走外壳枚举“此电脑”：除了盘符，还能列出手机/相机这类便携设备
                // （它们没有盘符，DriveInfo 看不见）。外壳顺带把名称和图标也给了。
                try
                {
                    foreach (ShellEntry entry in ShellThisPc.EnumerateThisPc())
                    {
                        if (entry == null) continue;
                        if (!entry.IsDrive && !entry.IsDevice) continue;   // 文件夹由上面固定 7 项负责
                        if (string.IsNullOrEmpty(entry.Path)) continue;

                        try { drives.Add(DriveTile.FromShellEntry(entry)); }
                        catch (Exception) { }
                    }
                }
                catch (Exception) { }

                if (drives.Count == 0)
                {
                    // 外壳枚举没结果时退回老办法，至少保证盘符还在
                    try
                    {
                        foreach (DriveInfo drive in DriveInfo.GetDrives())
                        {
                            try
                            {
                                if (drive.DriveType != DriveType.Fixed &&
                                    drive.DriveType != DriveType.Removable &&
                                    drive.DriveType != DriveType.Network) continue;

                                drives.Add(DriveTile.FromDrive(drive));
                            }
                            catch (Exception) { }
                        }
                    }
                    catch (Exception) { }
                }

                }
                finally
                {
                    System.Threading.Interlocked.Decrement(ref _driveTilesReads);
                }

                Application app = Application.Current;
                if (app == null) return;

                app.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (generation != _thisPcDriveGeneration) return;   // 已经过期的结果
                    if (ThisPcPanel == null) return;

                    string signature = DriveTileSignature(drives);
                    if (skipIfUnchanged && signature == _lastDriveTileSignature)
                    {
                        // 盘符/设备与容量都没变化：界面保持原样，不重排磁贴（避免闪一下、丢选中）
                        return;
                    }

                    bool structureUnchanged = _lastDriveTileSignature.Length > 0 &&
                                              SameDriveSet(_lastDrivesSnapshot, drives);
                    _lastDriveTileSignature = signature;
                    _lastDrivesSnapshot = drives;

                    // 只是容量变了：把新容量写进现有磁贴（属性通知原地刷新），
                    // 不重置 ItemsSource，选中项和滚动位置都保住。
                    if (structureUnchanged && ThisPcPanel.TryUpdateDrivesInPlace(drives))
                    {
                        ApplyThisPcStatus();
                        App.Diag("此电脑磁贴: 容量原地更新 " + drives.Count + " 个驱动器/设备");
                        return;
                    }

                    ThisPcPanel.Load(folders, drives);
                    ApplyThisPcStatus();
                    App.Diag("此电脑磁贴: " + drives.Count + " 个驱动器/设备（后台读取完成）");
                }));
            })
            {
                IsBackground = true,
                Name = "NanoExplorer.ThisPcDrives"
            };

            // 磁贴图标要走 Shell，给个 STA 更稳（图标在后台线程已经 Freeze 过）
            try
            {
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
            }
            catch (Exception)
            {
                System.Threading.Interlocked.Decrement(ref _driveTilesReads);
                throw;
            }
        }

        private void ApplyThisPcStatus()
        {
            if (ThisPcPanel == null) return;
            if (_activeTab == null || !_activeTab.IsThisPcView) return;

            _lastItemCount = ThisPcPanel.ItemCount;
            StatusItemsText.Text = _lastItemCount + " 个项目";
            StatusSelectionText.Text = string.Empty;
            SetStatusDetail(string.Empty);
        }

        private static void AddThisPcFolder(List<ThisPcFolder> list, string name, string path)
        {
            if (string.IsNullOrEmpty(path)) return;

            try
            {
                if (!Directory.Exists(path)) return;
            }
            catch (Exception)
            {
                return;
            }

            list.Add(new ThisPcFolder
            {
                Name = name,
                Path = path,
                // 磁贴里按 28 DIP 显示，这里就传 28：保持一致，WPF 不用再缩一次
                Icon = ShellIconProvider.GetPathIcon(path, 28)
            });
        }

        #endregion

        #endregion

        #region 状态栏详情

        /// <summary>
        /// 字号与行高的度量：行高跟着字号一起放大，否则大字号会把文字挤掉。
        /// </summary>
        private void ApplyMetrics()
        {
            if (TabStripRow == null) return;

            double s = Typography.Scale;

            TabStripRow.Height = new GridLength(Math.Round(40 * s));
            FavoriteRow.Height = new GridLength(Math.Round(32 * s));
            ToolbarRow.Height = new GridLength(Math.Round(46 * s));
            StatusRow.Height = new GridLength(Math.Round(28 * s));

            MinWidth = Math.Round(780 * s);
            MinHeight = Math.Round(440 * s);
        }

        /// <summary>虚拟文件夹（"::{CLSID}"）不直接展示给用户。</summary>
        private static string DisplayPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return string.Empty;
            if (path.StartsWith("::", StringComparison.Ordinal)) return "此电脑";
            return path;
        }

        private static string GetParentDisplay(string path)
        {
            if (string.IsNullOrEmpty(path)) return string.Empty;
            if (path.StartsWith("::", StringComparison.Ordinal)) return "桌面";

            try
            {
                string trimmed = path.TrimEnd('\\');
                string parent = Path.GetDirectoryName(trimmed);
                if (string.IsNullOrEmpty(parent)) return trimmed.Length == 2 ? "此电脑" : string.Empty;
                return parent;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private static string FormatSize(long bytes)
        {
            if (bytes < 0) return string.Empty;
            if (bytes < 1024) return bytes + " 字节";

            double value = bytes / 1024.0;
            string[] units = { "KB", "MB", "GB", "TB" };

            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }

            return value.ToString(value >= 100 ? "F0" : "F1") + " " + units[unit];
        }

        private static string FormatTime(DateTime time)
        {
            return time.ToString("yyyy-MM-dd HH:mm");
        }

        /// <summary>选择变化时才刷新状态栏与详细信息栏，避免每次轮询都重排布局。</summary>
        private void SetupSelectionWatcher()
        {
            _selectionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(320) };
            _selectionTimer.Tick += SelectionTimer_Tick;
            _selectionTimer.Start();
        }

        private void SelectionTimer_Tick(object sender, EventArgs e)
        {
            TabModel tab = _activeTab;
            if (tab == null || tab.IsCustomView) return;
            if (!tab.Host.IsBrowserReady) return;
            if (!IsVisible) return;

            // 用轻量签名判断选择是否真的变了：只做 COM + 名称解析，不读磁盘。
            // 原来这里调 GetSelection(1) 会构造 ShellItemInfo（含 Directory.Exists /
            // FileInfo 等 stat），每 320ms 在 UI 线程跑一次，点击切换选中项时明显卡顿。
            string signature = tab.Host.SelectionSignature();
            if (signature == _selectionSignature) return;

            _selectionSignature = signature;

            int count = tab.Host.SelectionCount;
            _lastSelectionCount = count;
            RefreshSelectionUi(tab, count);
        }

        private void RefreshSelectionUi(TabModel tab, int count)
        {
            if (tab == null) return;

            if (count <= 0)
            {
                StatusItemsText.Text = _lastItemCount >= 0 ? _lastItemCount + " 个项目" : string.Empty;
                StatusSelectionText.Text = string.Empty;
                SetStatusDetail(DescribeFolder(tab));
                return;
            }

            if (count == 1)
            {
                List<ShellItemInfo> items = tab.Host.GetSelection(1);
                if (items.Count == 0)
                {
                    StatusSelectionText.Text = string.Empty;
                    return;
                }

                ShellItemInfo info = items[0];
                StatusSelectionText.Text = "已选择 1 个项目";

                var detail = new List<string>();
                detail.Add(info.DisplayName);
                if (!string.IsNullOrEmpty(info.TypeName)) detail.Add(info.TypeName);
                if (info.HasSize) detail.Add(FormatSize(info.Size));
                if (info.HasModified) detail.Add(FormatTime(info.Modified));

                SetStatusDetail(string.Join("  ·  ", detail.ToArray()));
                return;
            }

            // 多选时只统计前 64 项的大小：几千个选中项逐个取大小会让状态栏卡顿。
            // 64 项足够给出量级参考，再用总数按比例估算也不失真。
            List<ShellItemInfo> many = tab.Host.GetSelection(64);
            long total = 0;
            int sized = 0;

            foreach (ShellItemInfo item in many)
            {
                if (!item.HasSize) continue;
                total += item.Size;
                sized++;
            }

            StatusSelectionText.Text = "已选择 " + count + " 个项目" +
                                       (sized > 0 ? " · " + FormatSize(total) : string.Empty);
            SetStatusDetail("按住 Ctrl 可加选，Shift 可连选");
        }

        /// <summary>没有选中项时，状态栏右侧显示当前目录的关键信息（对齐资源管理器）。</summary>
        private string DescribeFolder(TabModel tab)
        {
            if (tab == null) return string.Empty;

            string path = tab.ParsingName ?? string.Empty;
            if (path.StartsWith("::", StringComparison.Ordinal)) return string.Empty;

            var parts = new List<string>();
            if (!string.IsNullOrEmpty(tab.Title)) parts.Add(tab.Title);

            try
            {
                if (Directory.Exists(path))
                {
                    parts.Add("文件夹");
                    DateTime modified = new DirectoryInfo(path).LastWriteTime;
                    if (modified != DateTime.MinValue) parts.Add(FormatTime(modified));
                }
            }
            catch (Exception) { }

            return string.Join("  ·  ", parts.ToArray());
        }

        /// <summary>状态栏右侧文字：选中详情优先，其次才是系统视图回报的悬停提示。</summary>
        private void SetStatusDetail(string text)
        {
            if (StatusDetailText == null) return;
            StatusDetailText.Text = text ?? string.Empty;
        }

        #endregion

        #region 状态栏

        private void UpdateItemCountStatus()
        {
            if (_lastItemCount < 0)
            {
                StatusItemsText.Text = string.Empty;
                return;
            }

            StatusItemsText.Text = _lastItemCount + " 个项目";
        }

        private void Host_StatusTextChanged(object sender, EventArgs e)
        {
            var host = sender as ShellViewHost;
            if (host == null || _activeTab == null || !ReferenceEquals(host, _activeTab.Host)) return;

            // 系统视图回报的是悬停提示（例如"大小 1.2 MB"）。
            // 只在没有选中项的时候占用状态栏，否则会和"已选择…"打架。
            // 用轮询缓存的选择数，避免每次 hover 提示变化都打一次 COM（SelectionCount）。
            if (_lastSelectionCount > 0) return;
            SetStatusDetail(host.StatusText);
        }

        /// <summary>后台粘贴（复制 / 移动）完成：刷新状态栏与项目数。</summary>
        private void Host_PasteCompleted(object sender, PasteCompletedEventArgs e)
        {
            var host = sender as ShellViewHost;
            if (host == null) return;

            TabModel tab = null;
            foreach (TabModel item in _tabs)
            {
                if (ReferenceEquals(item.Host, host)) { tab = item; break; }
            }
            if (tab == null) return;
            if (!ReferenceEquals(tab, _activeTab)) return;

            if (e.Success)
            {
                SetStatusDetail(e.Move ? "已移动到当前文件夹" : "已粘贴到当前文件夹");
                ScheduleItemCountRefresh();
            }
            else if (e.Canceled)
            {
                SetStatusDetail(e.Move ? "已取消移动" : "已取消粘贴");
            }
            else
            {
                SetStatusDetail("粘贴失败" + (string.IsNullOrEmpty(e.Error) ? "" : "：" + e.Error));
            }
        }

        #endregion

        #region 标签栏交互

        private void TabBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            var border = sender as FrameworkElement;
            var tab = border == null ? null : border.DataContext as TabModel;
            if (tab == null) return;

            ActivateTab(tab);

            // 记下起点，用于判断"是不是在拖动排序"（点一下不该被当成拖动）
            _dragTab = tab;
            _dragOrigin = e.GetPosition(this);
            _dragActive = false;

            // 抓鼠标：不然光标一离开这个标签，MouseMove 就不再送到这里，拖一半就断了
            _dragSource = border;
            border.CaptureMouse();

            e.Handled = true;
        }

        private void TabBorder_MouseMove(object sender, MouseEventArgs e)
        {
            if (_dragTab == null || e.LeftButton != MouseButtonState.Pressed) return;

            Point now = e.GetPosition(this);

            if (!_dragActive)
            {
                if (Math.Abs(now.X - _dragOrigin.X) < 12 || Math.Abs(now.Y - _dragOrigin.Y) > 26) return;
                _dragActive = true;
                BeginTabDragVisual(now);
            }

            // 按"光标越过哪个标签的中线"决定落点：这样把标签拖到标签条左右两端的
            // 空白区域时也能排到最前 / 最后，而不是只能丢在另一个标签身上。
            int target = FindTabDropIndex(now);

            if (target >= 0)
            {
                int from = _tabs.IndexOf(_dragTab);
                if (from >= 0 && from != target) MoveTabWithAnimation(from, target);
            }

            // 索引变了布局位置也变了，重新把这枚标签贴回光标下面
            UpdateTabDragVisual(now);
        }

        private void TabBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            EndTabDrag();
        }

        private void TabBorder_LostMouseCapture(object sender, MouseEventArgs e)
        {
            EndTabDrag();
        }

        #region 拖动排序的动画

        /// <summary>拖动中标签的抓取点相对标签中心的偏移，保证光标抓着哪儿就不跑。</summary>
        private double _dragGrabOffset;

        private FrameworkElement GetTabContainer(TabModel tab)
        {
            if (TabItems == null || tab == null) return null;
            return TabItems.ItemContainerGenerator.ContainerFromItem(tab) as FrameworkElement;
        }

        /// <summary>容器的布局位置（不含我们加的平移动画），用来算"让位"的起点。</summary>
        private double GetTabLayoutX(FrameworkElement container)
        {
            if (container == null || container.ActualWidth <= 0) return double.NaN;

            try
            {
                double x = container.TranslatePoint(new Point(0, 0), this).X;
                var transform = container.RenderTransform as TranslateTransform;
                return x - (transform == null ? 0 : transform.X);
            }
            catch (Exception)
            {
                return double.NaN;
            }
        }

        private static TranslateTransform EnsureTabTransform(FrameworkElement container)
        {
            var transform = container.RenderTransform as TranslateTransform;
            if (transform == null)
            {
                transform = new TranslateTransform();
                container.RenderTransform = transform;
            }
            return transform;
        }

        private void BeginTabDragVisual(Point pointer)
        {
            FrameworkElement container = GetTabContainer(_dragTab);
            if (container == null) return;

            _dragGrabOffset = pointer.X - (GetTabLayoutX(container) + container.ActualWidth / 2);

            // 拖起来的那枚标签浮到最上层，并加一点阴影，和浏览器的观感一致
            Panel.SetZIndex(container, 100);
            container.Opacity = 0.94;
            container.Effect = new DropShadowEffect
            {
                BlurRadius = 14,
                ShadowDepth = 3,
                Direction = 270,
                Opacity = 0.45,
                Color = Colors.Black
            };
        }

        private void UpdateTabDragVisual(Point pointer)
        {
            FrameworkElement container = GetTabContainer(_dragTab);
            if (container == null) return;

            double layoutX = GetTabLayoutX(container);
            if (double.IsNaN(layoutX)) return;

            EnsureTabTransform(container).X =
                pointer.X - _dragGrabOffset - (layoutX + container.ActualWidth / 2);
        }

        /// <summary>把平移量清零，避免上一次动画的残余值被当成布局位置。</summary>
        private void ResetTabTransforms()
        {
            foreach (TabModel item in _tabs)
            {
                FrameworkElement container = GetTabContainer(item);
                if (container == null) continue;

                var transform = container.RenderTransform as TranslateTransform;
                if (transform == null) continue;

                transform.BeginAnimation(TranslateTransform.XProperty, null);
                transform.X = 0;
            }
        }

        /// <summary>
        /// 调整顺序并做"让位"动画：其余标签先瞬移到旧位置，再滑回新位置（FLIP），
        /// 视觉上就是被拖动的标签把别人挤开。
        /// </summary>
        private void MoveTabWithAnimation(int from, int to)
        {
            ResetTabTransforms();

            var before = new Dictionary<TabModel, double>();
            foreach (TabModel item in _tabs)
            {
                double x = GetTabLayoutX(GetTabContainer(item));
                if (!double.IsNaN(x)) before[item] = x;
            }

            _tabs.Move(from, to);
            TabItems.UpdateLayout();

            foreach (TabModel item in _tabs)
            {
                // 跟着光标走的那枚由 UpdateTabDragVisual 负责，不能再叠加动画
                if (ReferenceEquals(item, _dragTab)) continue;

                double previous;
                if (!before.TryGetValue(item, out previous)) continue;

                FrameworkElement container = GetTabContainer(item);
                if (container == null) continue;

                double offset = previous - GetTabLayoutX(container);
                if (double.IsNaN(offset) || Math.Abs(offset) < 0.5) continue;

                TranslateTransform transform = EnsureTabTransform(container);
                transform.BeginAnimation(TranslateTransform.XProperty, null);
                transform.X = offset;
                transform.BeginAnimation(TranslateTransform.XProperty,
                    new DoubleAnimation(0, TimeSpan.FromMilliseconds(180))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    });
            }
        }

        #endregion

        private void EndTabDrag()
        {
            TabModel dragging = _dragTab;
            FrameworkElement container = GetTabContainer(dragging);
            bool wasActive = _dragActive;

            _dragTab = null;
            _dragActive = false;

            // 先摘掉引用再释放：ReleaseMouseCapture 会再触发一次 LostMouseCapture，
            // 那时 _dragSource 已经是 null，不会递归。
            FrameworkElement source = _dragSource;
            _dragSource = null;

            if (source != null && source.IsMouseCaptured) source.ReleaseMouseCapture();

            if (container == null) return;

            Panel.SetZIndex(container, 0);
            container.Opacity = 1.0;
            container.Effect = null;

            var transform = container.RenderTransform as TranslateTransform;
            if (transform == null) return;

            double offset = transform.X;
            transform.BeginAnimation(TranslateTransform.XProperty, null);
            transform.X = 0;

            // 松手时不要瞬移：从当前位置滑回新格子
            if (wasActive && Math.Abs(offset) > 0.5)
            {
                transform.X = offset;
                transform.BeginAnimation(TranslateTransform.XProperty,
                    new DoubleAnimation(0, TimeSpan.FromMilliseconds(150))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    });
            }
        }

        /// <summary>拖动排序时的目标索引：光标越过几个标签的中线，就落到第几位。</summary>
        private int FindTabDropIndex(Point windowPoint)
        {
            if (TabItems == null || _tabs.Count == 0) return -1;

            int index = -1;

            for (int i = 0; i < _tabs.Count; i++)
            {
                double center = GetTabCenterX(_tabs[i]);
                if (double.IsNaN(center)) continue;

                if (windowPoint.X >= center) index = i;
            }

            // 光标还在第一个标签中线左侧（标签条最左的空白处）→ 排到最前
            return index < 0 ? 0 : index;
        }

        private double GetTabCenterX(TabModel tab)
        {
            FrameworkElement container = GetTabContainer(tab);
            double x = GetTabLayoutX(container);
            if (double.IsNaN(x)) return double.NaN;

            return x + container.ActualWidth / 2;
        }

        private void TabClose_Click(object sender, RoutedEventArgs e)
        {
            var element = sender as FrameworkElement;
            var tab = element == null ? null : element.DataContext as TabModel;
            CloseTab(tab);
            e.Handled = true;
        }

        /// <summary>鼠标中键点在标签上直接关闭（与浏览器一致）。</summary>
        private void TabBorder_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Middle) return;

            var element = sender as FrameworkElement;
            var tab = element == null ? null : element.DataContext as TabModel;
            if (tab == null) return;

            e.Handled = true;
            App.Diag("中键关闭标签: " + tab.Title);
            CloseTab(tab);
        }

        private void NewTab_Click(object sender, RoutedEventArgs e)
        {
            // 新标签固定从“此电脑”开始，与资源管理器一致（不继承当前目录）
            CreateTab(ThisPcPath);
        }

        private static TabModel GetTabFromMenu(object sender)
        {
            var element = sender as FrameworkElement;
            return element == null ? null : element.DataContext as TabModel;
        }

        private void TabMenuNew_Click(object sender, RoutedEventArgs e)
        {
            CreateTab(ThisPcPath);
        }

        private void TabMenuDuplicate_Click(object sender, RoutedEventArgs e)
        {
            TabModel tab = GetTabFromMenu(sender);
            if (tab == null) return;
            CreateTab(tab.ParsingName ?? ThisPcPath);
        }

        private void TabMenuClose_Click(object sender, RoutedEventArgs e)
        {
            CloseTab(GetTabFromMenu(sender));
        }

        private void TabMenuCloseOthers_Click(object sender, RoutedEventArgs e)
        {
            TabModel keep = GetTabFromMenu(sender);
            if (keep == null) return;

            foreach (TabModel tab in _tabs.ToList())
            {
                if (!ReferenceEquals(tab, keep)) CloseTab(tab);
            }
        }

        private void TabMenuCloseRight_Click(object sender, RoutedEventArgs e)
        {
            TabModel pivot = GetTabFromMenu(sender);
            if (pivot == null) return;

            int index = _tabs.IndexOf(pivot);
            if (index < 0) return;

            foreach (TabModel tab in _tabs.Skip(index + 1).ToList())
            {
                CloseTab(tab);
            }
        }

        private void TabScroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            TabScroller.ScrollToHorizontalOffset(TabScroller.HorizontalOffset - e.Delta);
            e.Handled = true;
        }

        #region 标签宽度自适应

        // 单个标签的宽度上下限。上限沿用原来的观感，下限只保证"关闭按钮还看得见"：
        // 再窄的话 × 会和标题抢地方，不如让标题只剩省略号。
        private const double TabMaxWidth = 220.0;
        private const double TabMinWidth = 40.0;
        private const double TabGap = 4.0;          // 标签之间的右外边距
        private const double NewTabBudget = 40.0;   // 末尾"+"按钮占的宽度

        /// <summary>
        /// 让所有标签平摊标签栏宽度。
        ///
        /// 之前每个标签是按标题长度自己撑的（MinWidth 120 / MaxWidth 220）：
        /// 标签一多，总宽度超出可视区，ScrollViewer 直接在右边界裁掉半枚标签 ——
        /// 用户看到的就是"最右边那几个没有关闭按钮"。
        /// 现在宽度由这里统一算：装不下就一起变窄、标题走省略号，× 永远在视野里。
        /// </summary>
        private void UpdateTabWidths()
        {
            int count = _tabs.Count;
            if (count == 0) return;

            double avail = TabScroller == null ? 0 : TabScroller.ActualWidth;
            if (avail <= 0)
            {
                // 首次布局前 ActualWidth 还是 0，用窗口宽度估一个，
                // 反正 SizeChanged 一到就会重算。
                avail = Math.Max(320, ActualWidth - 160);
            }

            double usable = Math.Max(TabMinWidth + TabGap, avail - NewTabBudget);
            double width = Math.Floor(usable / count - TabGap);
            if (width < TabMinWidth) width = TabMinWidth;
            if (width > TabMaxWidth) width = TabMaxWidth;

            foreach (TabModel tab in _tabs) tab.TabWidth = width;
        }

        private void SetupTabWidthTracking()
        {
            _tabs.CollectionChanged += (s, e) => UpdateTabWidths();

            if (TabScroller != null)
            {
                TabScroller.SizeChanged += (s, e) => UpdateTabWidths();
            }
        }

        #endregion

        private void FavoriteScroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            var scroller = sender as ScrollViewer;
            if (scroller == null) return;
            scroller.ScrollToHorizontalOffset(scroller.HorizontalOffset - e.Delta);
            e.Handled = true;
        }

        /// <summary>
        /// 标签栏空白处按住左键拖动 = 移动窗口。
        ///
        /// 用隧道事件而不是冒泡：ScrollViewer 会把空白区域的 MouseLeftButtonDown 标成
        /// Handled，冒泡到这一层时已经收不到了。Preview 阶段先经过这里，反而能拿到。
        /// 落在标签 / 加号 / 窗口按钮上时不接管，交给它们各自的点击逻辑。
        /// </summary>
        private void TabStrip_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;

            if (IsTabStripInteractive(e.OriginalSource as DependencyObject, sender as DependencyObject)) return;

            if (e.ClickCount == 2)
            {
                ToggleMaximize();
                e.Handled = true;
                return;
            }

            Point point = e.GetPosition(this);

            try
            {
                if (WindowState == WindowState.Maximized) RestoreForDrag(point);
                DragMove();
            }
            catch (Exception)
            {
                // 鼠标已释放等边界情况，忽略。
            }
        }

        /// <summary>判断这次点击是不是落在标签、加号按钮、窗口按钮这些"有自己逻辑"的元素上。</summary>
        private static bool IsTabStripInteractive(DependencyObject hit, DependencyObject stopAt)
        {
            while (hit != null && !ReferenceEquals(hit, stopAt))
            {
                var element = hit as FrameworkElement;
                if (element != null && element.DataContext is TabModel) return true;

                if (hit is System.Windows.Controls.Primitives.ButtonBase) return true;

                var visual = hit as Visual;
                hit = visual == null ? null : VisualTreeHelper.GetParent(visual);
            }

            return false;
        }

        /// <summary>
        /// 最大化状态下拖标签栏：把窗口还原，并让光标仍落在窗口内原来的相对位置，
        /// 这样松手前窗口不会跳到屏幕另一端。
        /// </summary>
        private void RestoreForDrag(Point pointInWindow)
        {
            Rect restore = RestoreBounds;
            double width = restore.Width > 0 ? restore.Width : Width;
            double height = restore.Height > 0 ? restore.Height : Height;

            double currentWidth = Math.Max(1, ActualWidth);
            double ratioX = Math.Min(0.92, Math.Max(0.08, pointInWindow.X / currentWidth));

            // 最大化时 WPF 的 Left/Top 给的是"还原矩形"的位置，拿它当基准会算歪，
            // 这里直接问窗口句柄要屏幕矩形（物理像素），再换算成 DIP。
            double screenLeft = 0;
            double screenTop = 0;

            IntPtr handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            NativeRect bounds;
            if (handle != IntPtr.Zero && NativeMethods.GetWindowRect(handle, out bounds))
            {
                DpiScale dpi = VisualTreeHelper.GetDpi(this);
                screenLeft = bounds.Left / dpi.DpiScaleX;
                screenTop = bounds.Top / dpi.DpiScaleY;
            }

            WindowState = WindowState.Normal;

            Width = width;
            Height = height;

            // 光标仍落在还原后窗口的同一横向比例位置、同一纵向高度上，松手前不会跳。
            Left = screenLeft + pointInWindow.X - ratioX * width;
            Top = screenTop + pointInWindow.Y;
        }

        #endregion

        #region 收藏

        /// <summary>右键菜单当前作用的收藏项（菜单在视觉树之外，靠这个传递上下文）。</summary>
        private BookmarkItem _favoriteMenuBookmark;

        private BookmarkItem GetBookmark(object sender)
        {
            var element = sender as FrameworkElement;
            if (element != null)
            {
                var fromData = element.DataContext as BookmarkItem;
                if (fromData != null) return fromData;

                var fromNavNode = element.DataContext as NavNode;
                if (fromNavNode != null && fromNavNode.Bookmark != null) return fromNavNode.Bookmark;

                var fromTag = element.Tag as BookmarkItem;
                if (fromTag != null) return fromTag;

                var fromStringTag = element.Tag as string;
                if (!string.IsNullOrEmpty(fromStringTag))
                {
                    BookmarkItem match = _bookmarks.FirstOrDefault(b =>
                        string.Equals(b.Path, fromStringTag, StringComparison.OrdinalIgnoreCase));
                    if (match != null) return match;
                }
            }

            return _favoriteMenuBookmark;
        }

        private void Favorite_Click(object sender, RoutedEventArgs e)
        {
            BookmarkItem bookmark = GetBookmark(sender);
            if (bookmark == null || _activeTab == null || string.IsNullOrEmpty(bookmark.Path)) return;

            if (!_activeTab.TryNavigateTo(bookmark.Path))
            {
                ShowInfoBar(string.IsNullOrEmpty(_activeTab.LastError)
                    ? "这个收藏打不开了：" + bookmark.Path
                    : _activeTab.LastError);
            }
        }

        /// <summary>
        /// 收藏项右键：显式打开菜单。
        ///
        /// 早先是在 DataTemplate 里挂 ContextMenu + PlacementTarget 绑定来取数据上下文，
        /// 实际运行时菜单不弹（模板内 ContextMenu 的绑定时机不可靠）。
        /// 这里改成"一个共享菜单 + 打开时注入当前收藏"，行为确定，顶栏和侧栏共用同一套。
        /// </summary>
        private void FavoriteItem_RightButtonUp(object sender, MouseButtonEventArgs e)
        {
            var element = sender as FrameworkElement;
            if (element == null) return;

            BookmarkItem bookmark = element.DataContext as BookmarkItem;
            if (bookmark == null) bookmark = GetBookmark(element);
            if (bookmark == null) return;

            OpenFavoriteMenu(bookmark, element);
            e.Handled = true;
        }

        private void OpenFavoriteMenu(BookmarkItem bookmark, FrameworkElement target)
        {
            if (bookmark == null) return;

            _favoriteMenuBookmark = bookmark;

            if (_favoriteMenu == null) _favoriteMenu = BuildFavoriteMenu();

            _favoriteMenu.PlacementTarget = target;
            _favoriteMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            _favoriteMenu.IsOpen = true;
        }

        private ContextMenu BuildFavoriteMenu()
        {
            // 注意：这里不能给 ContextMenu 设 ItemContainerStyle。
            // 菜单里同时有 MenuItem 和 Separator，WPF 把 MenuItem 样式套到
            // Separator 容器上会抛 InvalidOperationException，整个菜单就弹不出来。
            var menu = new ContextMenu
            {
                Style = TryFindResource("MenuContext") as Style
            };

            menu.Items.Add(CreateMenuItem("打开", FavoriteMenuOpen_Click));
            menu.Items.Add(CreateMenuItem("在新标签中打开", FavoriteMenuOpenNewTab_Click));
            menu.Items.Add(CreateMenuItem("打开所在文件夹", FavoriteMenuOpenParent_Click));
            menu.Items.Add(new Separator { Style = TryFindResource("MenuSeparator") as Style });
            menu.Items.Add(CreateMenuItem("重命名…", FavoriteMenuRename_Click));
            menu.Items.Add(CreateMenuItem("左移", FavoriteMenuMoveLeft_Click));
            menu.Items.Add(CreateMenuItem("右移", FavoriteMenuMoveRight_Click));
            menu.Items.Add(new Separator { Style = TryFindResource("MenuSeparator") as Style });
            menu.Items.Add(CreateMenuItem("删除收藏", FavoriteMenuDelete_Click));

            return menu;
        }

        private MenuItem CreateMenuItem(string header, RoutedEventHandler handler)
        {
            var item = new MenuItem
            {
                Header = header,
                Style = TryFindResource("MenuContextItem") as Style
            };
            item.Click += handler;
            return item;
        }

        private void AddFavorite_Click(object sender, RoutedEventArgs e)
        {
            AddCurrentToFavorites();
        }

        private void AddCurrentToFavorites()
        {
            if (_activeTab == null || string.IsNullOrEmpty(_activeTab.ParsingName)) return;

            bool exists = _bookmarks.Any(b =>
                string.Equals(b.Path, _activeTab.ParsingName, StringComparison.OrdinalIgnoreCase));
            if (exists)
            {
                ShowInfoBar("当前目录已经在收藏里了。");
                return;
            }

            _bookmarks.Add(new BookmarkItem(_activeTab.Title, _activeTab.ParsingName));
            SaveSettings();

            UpdateBookmarkHints();
            ShowInfoBar("已收藏“" + _activeTab.Title + "”。右键收藏项可以重命名或删除。");
        }

        private void UpdateBookmarkHints()
        {
            // 导航树里的“快速访问”直接列出收藏，收藏一变就要重建这一支
            RefreshNavQuickAccess();
        }

        private void FavoriteMenuOpen_Click(object sender, RoutedEventArgs e)
        {
            BookmarkItem bookmark = GetBookmark(sender);
            if (bookmark == null || _activeTab == null) return;

            _activeTab.TryNavigateTo(bookmark.Path);
        }

        private void FavoriteMenuOpenNewTab_Click(object sender, RoutedEventArgs e)
        {
            BookmarkItem bookmark = GetBookmark(sender);
            if (bookmark == null) return;

            CreateTab(bookmark.Path);
        }

        private void FavoriteMenuOpenParent_Click(object sender, RoutedEventArgs e)
        {
            BookmarkItem bookmark = GetBookmark(sender);
            if (bookmark == null || _activeTab == null) return;

            string parent = null;
            try { parent = Path.GetDirectoryName(bookmark.Path.TrimEnd('\\')); }
            catch (Exception) { }

            if (string.IsNullOrEmpty(parent))
            {
                ShowInfoBar("这个位置没有上一级。");
                return;
            }

            if (!_activeTab.TryNavigateTo(parent))
            {
                ShowInfoBar("无法打开“" + parent + "”。");
            }
        }

        private void FavoriteMenuRename_Click(object sender, RoutedEventArgs e)
        {
            BookmarkItem bookmark = GetBookmark(sender);
            if (bookmark == null) return;

            string name = InputPrompt.Show(this, "重命名收藏",
                "只改显示名，不影响它指向的路径。", bookmark.Name);
            if (string.IsNullOrWhiteSpace(name)) return;

            int index = _bookmarks.IndexOf(bookmark);
            if (index < 0) return;

            // BookmarkItem 没有实现 INotifyPropertyChanged：直接换一个对象，
            // 绑定会自然刷新（比给模型加通知接口更省事）。
            _bookmarks[index] = new BookmarkItem(name.Trim(), bookmark.Path);
            SaveSettings();
        }

        private void FavoriteMenuMoveLeft_Click(object sender, RoutedEventArgs e)
        {
            MoveBookmark(GetBookmark(sender), -1);
        }

        private void FavoriteMenuMoveRight_Click(object sender, RoutedEventArgs e)
        {
            MoveBookmark(GetBookmark(sender), 1);
        }

        private void MoveBookmark(BookmarkItem bookmark, int offset)
        {
            if (bookmark == null) return;

            int index = _bookmarks.IndexOf(bookmark);
            if (index < 0) return;

            int target = index + offset;
            if (target < 0 || target >= _bookmarks.Count) return;

            _bookmarks.Move(index, target);
            SaveSettings();
        }

        private void FavoriteMenuDelete_Click(object sender, RoutedEventArgs e)
        {
            BookmarkItem bookmark = GetBookmark(sender);
            if (bookmark == null) return;

            int index = _bookmarks.IndexOf(bookmark);
            if (index < 0) return;

            string name = bookmark.Name;
            _bookmarks.RemoveAt(index);
            SaveSettings();
            UpdateBookmarkHints();

            // 删除不弹确认框：直接删 + 给一次撤销机会，比"确定吗"更少打断。
            ShowInfoBar("已删除收藏“" + name + "”", "撤销", () =>
            {
                if (index >= _bookmarks.Count) _bookmarks.Add(bookmark);
                else _bookmarks.Insert(index, bookmark);

                SaveSettings();
                UpdateBookmarkHints();
                ShowInfoBar("已恢复收藏“" + name + "”。");
            }, null, null);
        }

        #endregion

        #region 地址栏：面包屑 / 文本编辑

        private bool _crumbLayoutBusy;
        private double _lastCrumbPanelWidth = -1;

        private void AddressBarHost_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // 点面包屑按钮时事件已被 Button 吃掉，走到这里说明点的是空白处。
            EnterAddressEditMode();
            e.Handled = true;
        }

        private void AddressBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                NavigateFromAddressBar();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                _addressHasError = false;
                HideInfoBar();
                ExitAddressEditMode();
                Keyboard.ClearFocus();
                e.Handled = true;
            }
        }

        private void AddressBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            // 上次输入被判为无效时，框里保留的是用户刚敲的内容，
            // 不能在这里用当前路径覆盖掉，否则用户没法改错字。
            if (_addressHasError)
            {
                AddressBox.SelectAll();
                return;
            }

            if (_activeTab != null)
            {
                _suppressAddressUpdate = true;
                AddressBox.Text = GetAddressText(_activeTab, true);
                _suppressAddressUpdate = false;
            }

            AddressBox.SelectAll();
        }

        private void AddressBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (_suppressAddressUpdate) return;

            // 非法输入时保持编辑态和用户输入，等他自己改。
            if (_addressHasError) return;

            ExitAddressEditMode();
        }

        private void FocusAddressBar()
        {
            EnterAddressEditMode();
        }

        /// <summary>切到文本编辑态（整条路径可改）。</summary>
        private void EnterAddressEditMode()
        {
            if (AddressBox == null) return;

            _addressEditing = true;

            CrumbHost.Visibility = Visibility.Collapsed;
            AddressBox.Visibility = Visibility.Visible;

            _suppressAddressUpdate = true;
            AddressBox.Text = GetAddressText(_activeTab, true);
            _suppressAddressUpdate = false;

            AddressBox.Focus();
            AddressBox.SelectAll();
        }

        /// <summary>切回面包屑态。</summary>
        private void ExitAddressEditMode()
        {
            if (AddressBox == null) return;
            if (!_addressEditing) return;

            _addressEditing = false;
            AddressBox.Visibility = Visibility.Collapsed;
            CrumbHost.Visibility = Visibility.Visible;

            UpdateCrumbOverflow();
        }

        /// <summary>
        /// 按当前路径重建面包屑。每一级都是可点按钮，
        /// 最后一级是当前目录（不可点）。
        /// </summary>
        private void RebuildCrumbs(TabModel tab)
        {
            if (CrumbPanel == null) return;

            CrumbPanel.Children.Clear();
            _crumbs.Clear();

            List<CrumbVisual> list = BuildCrumbList(tab);
            if (list.Count == 0) return;

            Style buttonStyle = TryFindResource("CrumbButton") as Style;
            Style separatorStyle = TryFindResource("CrumbSeparator") as Style;

            for (int i = 0; i < list.Count; i++)
            {
                CrumbVisual crumb = list[i];
                crumb.IsLast = i == list.Count - 1;

                var label = new TextBlock
                {
                    Text = crumb.Name ?? string.Empty,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };

                var button = new Button
                {
                    Content = label,
                    Tag = crumb.Path,
                    ToolTip = string.IsNullOrEmpty(crumb.Path) ? null : crumb.Path,
                    Style = buttonStyle,
                    Cursor = crumb.IsLast ? Cursors.Arrow : Cursors.Hand
                };

                if (!crumb.IsLast) button.Click += Crumb_Click;

                crumb.Button = button;
                CrumbPanel.Children.Add(button);
                _crumbs.Add(crumb);

                if (!crumb.IsLast)
                {
                    var separator = new TextBlock { Style = separatorStyle };
                    crumb.Separator = separator;
                    CrumbPanel.Children.Add(separator);
                }
            }

            UpdateCrumbOverflow();
        }

        /// <summary>把解析名拆成"盘符 / 目录 / 目录…"的层级链。</summary>
        private static List<CrumbVisual> BuildCrumbList(TabModel tab)
        {
            var list = new List<CrumbVisual>();
            if (tab == null) return list;

            string parsing = tab.ParsingName ?? string.Empty;
            if (parsing.Length == 0) return list;

            // 虚拟文件夹（此电脑、回收站…）本身没有层级，只显示一个名字。
            if (parsing.StartsWith("::", StringComparison.Ordinal) ||
                parsing.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(new CrumbVisual
                {
                    Name = string.IsNullOrEmpty(tab.Title) ? "此电脑" : tab.Title,
                    Path = parsing
                });
                return list;
            }

            // UNC：\\server\share 作为第一级
            if (parsing.StartsWith("\\\\", StringComparison.Ordinal))
            {
                string[] parts = parsing.Substring(2).Split(
                    new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);

                if (parts.Length == 0)
                {
                    list.Add(new CrumbVisual { Name = parsing, Path = parsing });
                    return list;
                }

                string share = parts.Length > 1 ? parts[0] + "\\" + parts[1] : parts[0];
                list.Add(new CrumbVisual { Name = share, Path = "\\\\" + share });

                string acc = "\\\\" + share;
                for (int i = 2; i < parts.Length; i++)
                {
                    acc = acc.TrimEnd('\\') + "\\" + parts[i];
                    list.Add(new CrumbVisual { Name = parts[i], Path = acc });
                }

                return list;
            }

            // 本地路径：此电脑 + 盘符 + 各级目录
            if (parsing.Length >= 2 && parsing[1] == ':')
            {
                string letter = parsing.Substring(0, 1).ToUpperInvariant();
                string root = letter + ":\\";

                // 最前面加一级"此电脑"，点击可回到此电脑视图
                list.Add(new CrumbVisual { Name = "此电脑", Path = NavTreeBuilder.ThisPcPath });

                list.Add(new CrumbVisual { Name = DescribeDrive(letter), Path = root });

                string rest = parsing.Length > 3 ? parsing.Substring(3) : string.Empty;
                string acc = root;

                foreach (string segment in rest.Split(
                    new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    acc = acc.TrimEnd('\\') + "\\" + segment;
                    list.Add(new CrumbVisual { Name = segment, Path = acc });
                }

                return list;
            }

            list.Add(new CrumbVisual { Name = parsing, Path = parsing });
            return list;
        }

        private static string DescribeDrive(string letter)
        {
            try
            {
                var drive = new DriveInfo(letter);
                string label = drive.IsReady ? drive.VolumeLabel : null;

                if (!string.IsNullOrWhiteSpace(label))
                {
                    return label.Trim() + " (" + letter + ")";
                }
            }
            catch (Exception) { }

            // 面包屑里盘符不带冒号，只显示字母（如 C）
            return letter;
        }

        private void Crumb_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button == null || _activeTab == null) return;

            string path = button.Tag as string;
            if (string.IsNullOrEmpty(path)) return;

            if (!_activeTab.TryNavigateTo(path))
            {
                ShowInfoBar(string.IsNullOrEmpty(_activeTab.LastError)
                    ? "无法打开“" + path + "”"
                    : _activeTab.LastError);
            }
        }

        private void CrumbPanel_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            // 只在宽度真的变了才重排，避免"重排→尺寸变化→重排"的抖动。
            if (Math.Abs(e.NewSize.Width - _lastCrumbPanelWidth) < 0.5) return;

            _lastCrumbPanelWidth = e.NewSize.Width;
            UpdateCrumbOverflow();
        }

        /// <summary>
        /// 路径太长时从最左边开始折叠，永远保证当前目录可见。
        /// 折叠掉的部分可以通过「«」按钮找回。
        /// </summary>
        private void UpdateCrumbOverflow()
        {
            if (CrumbPanel == null || _crumbs.Count == 0) return;
            if (_crumbLayoutBusy) return;

            double available = CrumbPanel.ActualWidth;
            int count = _crumbs.Count;

            _crumbLayoutBusy = true;
            try
            {
                // 先全部展开并量一次自然宽度
                for (int i = 0; i < count; i++)
                {
                    CrumbVisual crumb = _crumbs[i];
                    crumb.Button.Visibility = Visibility.Visible;
                    crumb.Button.MaxWidth = double.PositiveInfinity;
                    if (crumb.Separator != null) crumb.Separator.Visibility = Visibility.Visible;
                }

                if (available <= 1)
                {
                    if (CrumbOverflowButton != null) CrumbOverflowButton.Visibility = Visibility.Collapsed;
                    return;
                }

                double[] widths = new double[count];
                double separatorWidth = 0;

                for (int i = 0; i < count; i++)
                {
                    _crumbs[i].Button.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    widths[i] = _crumbs[i].Button.DesiredSize.Width;

                    if (_crumbs[i].Separator != null)
                    {
                        _crumbs[i].Separator.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                        separatorWidth = Math.Max(separatorWidth, _crumbs[i].Separator.DesiredSize.Width);
                    }
                }

                double total = 0;
                for (int i = 0; i < count; i++) total += widths[i];
                total += separatorWidth * Math.Max(0, count - 1);

                if (total <= available)
                {
                    if (CrumbOverflowButton != null) CrumbOverflowButton.Visibility = Visibility.Collapsed;
                    return;
                }

                // 「«」按钮自己也要占位
                double overflowWidth = 22;
                double budget = Math.Max(60, available - overflowWidth);

                int keep = 0;
                double used = 0;

                for (int i = count - 1; i >= 0; i--)
                {
                    double need = widths[i] + (keep > 0 ? separatorWidth : 0);

                    if (used + need > budget)
                    {
                        if (keep == 0)
                        {
                            // 连当前目录都放不下：截断它，但必须留着。
                            _crumbs[i].Button.MaxWidth = Math.Max(48, budget);
                            keep = 1;
                        }
                        break;
                    }

                    used += need;
                    keep++;
                }

                int firstVisible = count - keep;

                for (int i = 0; i < count; i++)
                {
                    bool visible = i >= firstVisible;
                    _crumbs[i].Button.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

                    if (_crumbs[i].Separator != null)
                    {
                        bool showSeparator = visible && i < count - 1;
                        _crumbs[i].Separator.Visibility = showSeparator
                            ? Visibility.Visible
                            : Visibility.Collapsed;
                    }
                }

                if (CrumbOverflowButton != null)
                {
                    CrumbOverflowButton.Visibility = firstVisible > 0
                        ? Visibility.Visible
                        : Visibility.Collapsed;
                }
            }
            finally
            {
                _crumbLayoutBusy = false;
            }
        }

        private void CrumbOverflow_Click(object sender, RoutedEventArgs e)
        {
            var hidden = new List<CrumbVisual>();
            foreach (CrumbVisual crumb in _crumbs)
            {
                if (crumb.Button.Visibility != Visibility.Visible) hidden.Add(crumb);
            }

            if (hidden.Count == 0) return;

            if (_crumbOverflowMenu == null)
            {
                _crumbOverflowMenu = new ContextMenu
                {
                    Style = TryFindResource("MenuContext") as Style
                };
            }

            _crumbOverflowMenu.Items.Clear();

            foreach (CrumbVisual crumb in hidden)
            {
                var item = new MenuItem
                {
                    Header = crumb.Name,
                    Tag = crumb.Path,
                    Style = TryFindResource("MenuContextItem") as Style
                };
                item.Click += CrumbOverflowItem_Click;
                _crumbOverflowMenu.Items.Add(item);
            }

            _crumbOverflowMenu.PlacementTarget = CrumbOverflowButton;
            _crumbOverflowMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            _crumbOverflowMenu.IsOpen = true;
        }

        private void CrumbOverflowItem_Click(object sender, RoutedEventArgs e)
        {
            var item = sender as MenuItem;
            if (item == null || _activeTab == null) return;

            string path = item.Tag as string;
            if (string.IsNullOrEmpty(path)) return;
            if (_crumbOverflowMenu != null) _crumbOverflowMenu.IsOpen = false;

            if (!_activeTab.TryNavigateTo(path))
            {
                ShowInfoBar(string.IsNullOrEmpty(_activeTab.LastError)
                    ? "无法打开“" + path + "”"
                    : _activeTab.LastError);
            }
        }

        /// <summary>自检用：当前被折叠掉的面包屑数量。</summary>
        private int CountHiddenCrumbs()
        {
            int hidden = 0;
            foreach (CrumbVisual crumb in _crumbs)
            {
                if (crumb.Button.Visibility != Visibility.Visible) hidden++;
            }
            return hidden;
        }

        /// <summary>自检用：面包屑的文字串。</summary>
        private string DescribeCrumbs()
        {
            var parts = new List<string>();
            foreach (CrumbVisual crumb in _crumbs)
            {
                parts.Add(crumb.Name + (crumb.Button.Visibility == Visibility.Visible ? string.Empty : "(折叠)"));
            }
            return string.Join(" › ", parts.ToArray());
        }

        #endregion

        #region 提示条

        private DispatcherTimer _infoBarTimer;
        private Action _infoBarAction;
        private Action _infoBarAction2;

        /// <summary>
        /// 在工具栏下方就地提示。放在独立行而不是覆盖内容区，
        /// 是因为内容区是 Win32 视图（HwndHost），WPF 覆盖层会被它盖住。
        /// </summary>
        private void ShowInfoBar(string message)
        {
            ShowInfoBar(message, null, null, null, null);
        }

        /// <summary>
        /// 带操作按钮的提示条。带按钮时不自动消失——需要用户做决定的内容
        /// 不能读着读着就没了。
        /// </summary>
        private void ShowInfoBar(string message, string actionText, Action action,
                                 string secondaryText, Action secondary)
        {
            if (InfoBar == null || InfoBarText == null) return;
            if (string.IsNullOrEmpty(message)) return;

            InfoBarText.Text = message;
            InfoBar.Visibility = Visibility.Visible;

            _infoBarAction = action;
            InfoBarAction.Content = actionText ?? string.Empty;
            InfoBarAction.Visibility = action == null ? Visibility.Collapsed : Visibility.Visible;

            _infoBarAction2 = secondary;
            InfoBarAction2.Content = secondaryText ?? string.Empty;
            InfoBarAction2.Visibility = secondary == null ? Visibility.Collapsed : Visibility.Visible;

            if (_infoBarTimer == null)
            {
                _infoBarTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
                _infoBarTimer.Tick += (s, e) =>
                {
                    _infoBarTimer.Stop();
                    HideInfoBar();
                };
            }

            _infoBarTimer.Stop();

            // 纯提示 6 秒自动收起；带按钮的等用户点
            if (action == null && secondary == null) _infoBarTimer.Start();
        }

        private void HideInfoBar()
        {
            if (_infoBarTimer != null) _infoBarTimer.Stop();
            if (InfoBar != null) InfoBar.Visibility = Visibility.Collapsed;

            _infoBarAction = null;
            _infoBarAction2 = null;
        }

        private void InfoBarClose_Click(object sender, RoutedEventArgs e)
        {
            HideInfoBar();
        }

        private void InfoBarAction_Click(object sender, RoutedEventArgs e)
        {
            Action action = _infoBarAction;
            HideInfoBar();
            if (action != null) action();
        }

        private void InfoBarAction2_Click(object sender, RoutedEventArgs e)
        {
            Action action = _infoBarAction2;
            HideInfoBar();
            if (action != null) action();
        }

        #endregion

        #region 窗口与主题

        private void Minimize_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void MaximizeRestore_Click(object sender, RoutedEventArgs e)
        {
            ToggleMaximize();
        }

        private void CloseWindow_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void ToggleMaximize()
        {
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);

            var helper = new System.Windows.Interop.WindowInteropHelper(this);
            _mainHwnd = helper.Handle;
            System.Windows.Interop.HwndSource source =
                System.Windows.Interop.HwndSource.FromHwnd(helper.Handle);
            if (source != null) source.AddHook(WindowProc);

            // 把本窗口登记进 ShellWindows 集合：Listary 的 Ctrl+G 这类"取当前文件管理器
            // 目录"的功能，是靠枚举这个集合 + 问 IWebBrowser2 拿路径的，资源管理器
            // 自己就是这么暴露的。不登记的话对方根本看不见我们，只能退回上一个目录。
            ShellWindowsBridge.Attach(helper.Handle, CurrentFolderPathForShell);

            // 渲染模式由代码控制，不再依赖全局注册表 DisableHWAcceleration：
            // 默认软件渲染可规避部分显卡上硬件加速导致自绘界面不显示的问题，
            // 命令行 /hw 可临时改回硬件加速。
            string renderMode = _options.RenderModeOverride ?? _settings.RenderMode;
            RenderModeHelper.Apply(this, renderMode);
        }

        private IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == (int)NativeMethods.WM_GETMINMAXINFO)
            {
                FixMaximizedBounds(hwnd, lParam);
            }
            else if (msg == (int)NativeMethods.WM_XBUTTONDOWN)
            {
                // 鼠标侧键：wParam 高位字 = XBUTTON1(后退)/XBUTTON2(前进)。
                // 光标在文件区时原生子窗口会先消费；这里主要覆盖标签栏、工具栏等
                // WPF 自绘区域，以及没被消费而冒泡上来的情况。
                // 去抖是必须的：同一次按压可能既发 XBUTTON 又发 APPCOMMAND。
                int which = (int)((long)wParam >> 16) & 0xFFFF;
                if ((which == NativeMethods.XBUTTON1 || which == NativeMethods.XBUTTON2) &&
                    _activeTab != null)
                {
                    bool back = which == NativeMethods.XBUTTON1;
                    if (SideKeyGuard.TryAccept(back))
                    {
                        App.Diag(back ? "鼠标侧键后退(窗口层)" : "鼠标侧键前进(窗口层)");
                        if (back) _activeTab.GoBack();
                        else _activeTab.GoForward();
                    }

                    handled = true;
                    return new IntPtr(1);
                }
            }
            else if (msg == (int)NativeMethods.WM_XBUTTONUP)
            {
                // 抬起一律吃掉，避免默认处理把同一次按压再翻译成一条 APPCOMMAND。
                handled = true;
                return new IntPtr(1);
            }
            else if (msg == (int)NativeMethods.WM_APPCOMMAND)
            {
                // 部分鼠标驱动（罗技/Razer 等）侧键发的是 APPCOMMAND 而非 XBUTTON。
                // 命令号 = GET_APPCOMMAND_LPARAM = (short)(HIWORD(lParam) & ~FAPPCOMMAND_MASK)。
                int hi = (int)((long)lParam >> 16) & 0xFFFF;
                int cmd = (short)(hi & ~NativeMethods.FAPPCOMMAND_MASK);

                bool? back = null;
                if (cmd == NativeMethods.APPCOMMAND_BROWSER_BACKWARD) back = true;
                else if (cmd == NativeMethods.APPCOMMAND_BROWSER_FORWARD) back = false;

                if (back.HasValue && _activeTab != null)
                {
                    if (SideKeyGuard.TryAccept(back.Value))
                    {
                        App.Diag(back.Value ? "APPCOMMAND 后退" : "APPCOMMAND 前进");
                        if (back.Value) _activeTab.GoBack();
                        else _activeTab.GoForward();
                    }

                    handled = true;
                    return new IntPtr(1);
                }
            }

            else if (msg == (int)NativeMethods.WM_DEVICECHANGE)
            {
                // 插拔 U 盘 / 手机 / 读卡器、映射网络盘：系统广播给所有顶层窗口。
                // 原来完全没接这条消息，所以左侧栏和“此电脑”页一直停在插拔前的样子，
                // 手机这类便携设备更是从来没被列出来过。
                int evt = (int)((long)wParam & 0xFFFF);
                if (evt == NativeMethods.DBT_DEVNODES_CHANGED ||
                    evt == NativeMethods.DBT_DEVICEARRIVAL ||
                    evt == NativeMethods.DBT_DEVICEREMOVEPENDING ||
                    evt == NativeMethods.DBT_DEVICEREMOVECOMPLETE)
                {
                    OnDeviceChanged(evt);
                }
            }

            return IntPtr.Zero;
        }

        #region 设备变化（插拔 U 盘 / 手机等）

        /// <summary>
        /// 设备变化后什么时候去重读：先等一下让卷挂载好，再补两次 ——
        /// 便携设备（MTP 手机）从系统报"设备到了"到外壳命名空间里真能列出它，
        /// 常要过一两秒（首次插上还要装驱动），只刷一次会扑空。
        /// </summary>
        private static readonly int[] DeviceRefreshDelays = { 400, 1800, 3600 };

        private DispatcherTimer _deviceRefreshTimer;
        private int _deviceRefreshStage;

        private void OnDeviceChanged(int evt)
        {
            App.Diag("设备变化: 0x" + evt.ToString("X"));

            if (_deviceRefreshTimer == null)
            {
                _deviceRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(DeviceRefreshDelays[0]) };
                _deviceRefreshTimer.Tick += (s, e) =>
                {
                    _deviceRefreshTimer.Stop();
                    RunDeviceRefresh();
                };
            }

            // 一轮里连续来好几条消息（一次插拔常连发 DEVNODES_CHANGED + ARRIVAL）：
            // 每次重新计时，合并成一批刷新。
            _deviceRefreshStage = 0;
            _deviceRefreshTimer.Stop();
            _deviceRefreshTimer.Interval = TimeSpan.FromMilliseconds(DeviceRefreshDelays[0]);
            _deviceRefreshTimer.Start();
        }

        private void RunDeviceRefresh()
        {
            RefreshNavDrives();

            if (_activeTab != null && _activeTab.IsThisPcView)
            {
                // 静默刷新：新结果回来前一屏不动，避免磁贴先清空再跳回来
                RefreshThisPcPanel(true);
            }

            // 拔掉 U 盘 / 手机后，停在那台设备上的标签要自己关掉，别留着一个打不开的目录
            CloseTabsOnRemovedDevices();

            _deviceRefreshStage++;
            if (_deviceRefreshStage < DeviceRefreshDelays.Length)
            {
                int delta = DeviceRefreshDelays[_deviceRefreshStage] - DeviceRefreshDelays[_deviceRefreshStage - 1];
                _deviceRefreshTimer.Interval = TimeSpan.FromMilliseconds(delta);
                _deviceRefreshTimer.Start();
            }
        }

        /// <summary>
        /// 拔掉 U 盘 / 手机后，关掉还停在已移除设备上的标签（“相应的文件夹自动关闭”）。
        /// 盘符类：取路径根（"E://"），不在当前逻辑驱动器列表里即为已拔；
        /// 便携设备（MTP）：路径是 "::{此电脑}\..." 形式，后台枚举一次外壳里的设备根再比对。
        /// </summary>
        private void CloseTabsOnRemovedDevices()
        {
            if (_tabs.Count == 0) return;

            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (DriveInfo drive in DriveInfo.GetDrives())
                {
                    try { roots.Add(drive.RootDirectory.FullName); } catch (Exception) { }
                }
            }
            catch (Exception) { }

            var removed = new List<TabModel>();
            var virtualTabs = new List<TabModel>();

            foreach (TabModel tab in _tabs.ToList())
            {
                if (tab.IsCustomView) continue;
                string path = tab.ParsingName;
                if (string.IsNullOrEmpty(path)) continue;

                if (IsDriveLetterPath(path))
                {
                    string root = null;
                    try { root = Path.GetPathRoot(path); } catch (Exception) { }
                    if (!string.IsNullOrEmpty(root) && !roots.Contains(root)) removed.Add(tab);
                }
                else if (path.StartsWith(ShellThisPc.ThisPcParsing + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    virtualTabs.Add(tab);
                }
            }

            CloseRemovedTabs(removed, "驱动器已移除");

            if (virtualTabs.Count > 0)
            {
                // 外壳枚举放后台 STA 线程：设备刚拔时命名空间可能响应慢，不能卡住界面
                int generation = ++_deviceTabCheckGeneration;
                var thread = new Thread(() =>
                {
                    var present = new List<string>();
                    int hr = NativeMethods.CoInitializeEx(IntPtr.Zero, 0x2);
                    try
                    {
                        foreach (ShellEntry entry in ShellThisPc.EnumerateThisPc())
                        {
                            if (!entry.IsFileSystem && !string.IsNullOrEmpty(entry.ParsingName))
                                present.Add(entry.ParsingName);
                        }
                    }
                    catch (Exception) { }
                    finally
                    {
                        if (hr >= 0) NativeMethods.CoUninitialize();
                    }

                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (generation != _deviceTabCheckGeneration) return;

                        var gone = new List<TabModel>();
                        foreach (TabModel tab in _tabs.ToList())
                        {
                            if (tab.IsCustomView) continue;
                            string path = tab.ParsingName;
                            if (string.IsNullOrEmpty(path)) continue;
                            if (!path.StartsWith(ShellThisPc.ThisPcParsing + "\\", StringComparison.OrdinalIgnoreCase)) continue;

                            bool alive = false;
                            foreach (string device in present)
                            {
                                if (path.Equals(device, StringComparison.OrdinalIgnoreCase) ||
                                    path.StartsWith(device + "\\", StringComparison.OrdinalIgnoreCase))
                                {
                                    alive = true;
                                    break;
                                }
                            }
                            if (!alive) gone.Add(tab);
                        }
                        CloseRemovedTabs(gone, "设备已移除");
                    }));
                });
                thread.IsBackground = true;
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
            }
        }

        private int _deviceTabCheckGeneration;

        private static bool IsDriveLetterPath(string path)
        {
            return !string.IsNullOrEmpty(path) && path.Length >= 2 && path[1] == ':' &&
                   ((path[0] >= 'A' && path[0] <= 'Z') || (path[0] >= 'a' && path[0] <= 'z'));
        }

        /// <summary>
        /// 关掉指定标签；如果所有标签都在被拔掉的设备上，保留当前标签并退回“此电脑”，
        /// 不因为拔个 U 盘把整个窗口关掉。
        /// </summary>
        private void CloseRemovedTabs(List<TabModel> doomed, string reason)
        {
            if (doomed == null || doomed.Count == 0) return;

            TabModel keep = null;
            if (doomed.Count >= _tabs.Count)
            {
                keep = _activeTab != null && doomed.Contains(_activeTab) ? _activeTab : doomed[0];
                doomed.Remove(keep);
            }

            foreach (TabModel tab in doomed.ToList())
            {
                App.Diag(reason + "，关闭标签: " + tab.Title + " (" + tab.ParsingName + ")");
                CloseTab(tab);
            }

            if (keep != null)
            {
                App.Diag(reason + "，当前标签退回此电脑: " + keep.ParsingName);
                keep.NavigateTo(ThisPcPath);
            }
        }

        #endregion

        /// <summary>
        /// 无边框窗口最大化时会按"整块显示器"铺开，把任务栏也盖掉 ——
        /// 结果就是底部状态栏被压在任务栏下面看不见。这里把最大化范围
        /// 限制到显示器工作区（物理像素，这个结构本身就是按物理像素算的）。
        /// </summary>
        private static void FixMaximizedBounds(IntPtr hwnd, IntPtr lParam)
        {
            IntPtr monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (monitor == IntPtr.Zero) return;

            var info = new MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf(typeof(MonitorInfo)) };
            if (!NativeMethods.GetMonitorInfo(monitor, ref info)) return;

            var mmi = (MinMaxInfo)System.Runtime.InteropServices.Marshal.PtrToStructure(
                lParam, typeof(MinMaxInfo));

            NativeRect work = info.Work;
            NativeRect screen = info.Monitor;

            mmi.MaxPosition.X = work.Left - screen.Left;
            mmi.MaxPosition.Y = work.Top - screen.Top;
            mmi.MaxSize.X = work.Width;
            mmi.MaxSize.Y = work.Height;

            System.Runtime.InteropServices.Marshal.StructureToPtr(mmi, lParam, true);
        }

        private void OnWindowStateChanged(object sender, EventArgs e)
        {
            bool maximized = WindowState == WindowState.Maximized;

            if (MaximizeButton != null)
            {
                MaximizeButton.Content = maximized ? "❐" : "□";
                MaximizeButton.ToolTip = maximized ? "还原" : "最大化";
            }

            if (RootBorder != null)
            {
                RootBorder.BorderThickness = maximized ? new Thickness(0) : new Thickness(1);
            }
        }

        private void ToggleTheme_Click(object sender, RoutedEventArgs e)
        {
            ThemeManager.Toggle();
            SaveSettings();
        }

        /// <summary>设置菜单里的主题按钮：浅色 / 深色 / 护眼绿三选一。</summary>
        private void ThemeOption_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button == null) return;

            ThemeKind kind = ThemeManager.Parse(button.Tag as string);
            if (kind == ThemeManager.Current) return;

            ThemeManager.Apply(kind);
            SaveSettings();
        }

        private void OnThemeChanged(object sender, EventArgs e)
        {
            UpdateThemeButton();
            UpdateThemeOptionButtons();

            ThemeKind kind = ThemeManager.Current;
            foreach (TabModel tab in _tabs)
            {
                if (tab.Host != null) tab.Host.ApplyTheme(kind);
            }
        }

        private void UpdateThemeButton()
        {
            if (ThemeButton == null) return;

            ThemeKind current = ThemeManager.Current;
            ThemeKind next = current == ThemeKind.Light
                ? ThemeKind.Dark
                : current == ThemeKind.Dark ? ThemeKind.Green : ThemeKind.Light;

            ThemeButton.Content = current == ThemeKind.Dark ? "☀"
                : current == ThemeKind.Green ? "◐"
                : "☾";
            ThemeButton.ToolTip = "当前主题：" + ThemeName(current) + "（点击切换到" + ThemeName(next) + "）";
        }

        private static string ThemeName(ThemeKind kind)
        {
            return kind == ThemeKind.Dark ? "深色" : kind == ThemeKind.Green ? "护眼绿" : "浅色";
        }

        private void UpdateThemeOptionButtons()
        {
            ThemeKind current = ThemeManager.Current;
            MarkFontOption(ThemeLightButton, current == ThemeKind.Light);
            MarkFontOption(ThemeDarkButton, current == ThemeKind.Dark);
            MarkFontOption(ThemeGreenButton, current == ThemeKind.Green);
        }

        #endregion

        #region 快捷键

        private int _clipboardShortcutKey = -1;
        private int _clipboardShortcutTick;

        /// <summary>
        /// Ctrl+C / Ctrl+X / Ctrl+V 的统一入口。
        ///
        /// 两处会调进来：App 的线程级消息过滤（无论焦点在文件区还是工具栏都能收到）、
        /// 以及原生视图子类过程（焦点在文件区时的老路）。同一条按键可能被两边都看到，
        /// 所以 300ms 内同键只执行一次，避免"粘贴粘出两份"。
        /// </summary>
        public bool TryHandleClipboardShortcut(int virtualKey)
        {
            // 地址栏、重命名框里的 Ctrl+C/X/V 是在操作文字，绝不能抢
            if (IsTextEditing()) return false;
            // 文件区里的"就地重命名"是一个原生 Edit：选中文字按 Ctrl+C 应该拷文字，
            // 不是拷文件名。这条不挡的话，改名时一按 Ctrl+X 整个文件就被"剪"走了。
            if (IsNativeEditFocused()) return false;

            TabModel tab = _activeTab;
            if (tab == null || tab.Host == null) return false;
            if (tab.IsCustomView) return false;      // 此电脑等自绘视图没有文件选区

            int now = Environment.TickCount;
            if (virtualKey == _clipboardShortcutKey &&
                unchecked(now - _clipboardShortcutTick) < 300)
            {
                return true;
            }

            bool done;
            bool pasteStarted = false;
            if (virtualKey == NativeMethods.VK_C) done = tab.Host.CopySelection();
            else if (virtualKey == NativeMethods.VK_X) done = tab.Host.CutSelection();
            else
            {
                if (tab.Host.IsFileOperationRunning)
                {
                    SetStatusDetail("正在复制或移动文件，请等待完成…");
                    return true;
                }
                done = tab.Host.PasteIntoCurrentFolder();
                pasteStarted = done;
            }

            if (done)
            {
                _clipboardShortcutKey = virtualKey;
                _clipboardShortcutTick = now;

                // 粘贴现在在后台线程拷贝：这里只提示"开始"，完成结果由 Host_PasteCompleted 更新
                SetStatusDetail(virtualKey == NativeMethods.VK_C
                    ? "已复制到剪贴板"
                    : virtualKey == NativeMethods.VK_X
                        ? "已剪切到剪贴板（粘贴后原文件会被移走）"
                        : pasteStarted
                            ? (tab.Host.LastPasteWasMove ? "正在移动文件…" : "正在复制文件…")
                            : "已粘贴到当前文件夹");
            }
            else if (!tab.IsCustomView)
            {
                // 没做成也给一句提示：否则按下去一片安静，用户只会以为"快捷键坏了"
                SetStatusDetail(virtualKey == NativeMethods.VK_C
                    ? "没有选中文件"
                    : virtualKey == NativeMethods.VK_X
                        ? "没有选中文件"
                        : "剪贴板里没有可粘贴的文件");
            }

            return done;
        }

        /// <summary>
        /// Ctrl+A：全选当前目录。
        ///
        /// 和 Ctrl+C 同源 —— 内嵌 DefView 没有外壳站点，Ctrl+A 根本没人接；
        /// 而地址栏 / 重命名框里的 Ctrl+A 是在选文字，必须先让出去。
        /// </summary>
        public bool TryHandleSelectAll()
        {
            if (IsTextEditing()) return false;
            if (IsNativeEditFocused()) return false;

            TabModel tab = _activeTab;
            if (tab == null || tab.Host == null) return false;
            if (tab.IsCustomView) return false;      // 此电脑等自绘视图没有系统列表

            if (tab.Host.SelectAllItems())
            {
                SetStatusDetail("已全选");
                return true;
            }

            return false;
        }

        /// <summary>
        /// Ctrl+Shift+C：把当前目录的完整路径放进剪贴板（资源管理器同款快捷键）。
        ///
        /// 为什么需要它：Listary 的 Ctrl+G（快速切换）只认它内置支持的几个文件管理器
        /// （资源管理器、Total Commander 等），靠"前台窗口类名 + 地址栏控件"取目录，
        /// 而本程序的窗口类是 WPF 的 HwndWrapper[...]，且那串 GUID 每次启动都变，
        /// 它第一步就把我们跳过了（实测它的历史库对我们的导航零记录）。
        /// 所以给一条不依赖任何外部工具的路：复制路径 → 在「打开/保存」对话框里
        /// 按 Ctrl+L（或点地址栏）粘贴 → 回车，一样能跳到这个文件夹。
        /// </summary>
        public bool TryHandleCopyPath()
        {
            // 地址栏、重命名框里的 Ctrl+Shift+C 属于文字编辑，不抢
            if (IsTextEditing()) return false;
            if (IsNativeEditFocused()) return false;

            TabModel tab = _activeTab;
            if (tab == null) return false;

            return CopyPathToClipboard(tab.ParsingName);
        }

        /// <summary>
        /// 把一个目录路径放进剪贴板，并在状态栏说明结果。
        /// 快捷键和标签右键菜单共用这一段，免得两处行为不一致。
        /// </summary>
        private bool CopyPathToClipboard(string path, bool isCurrentFolder = true)
        {
            if (string.IsNullOrEmpty(path)) return false;

            // 「此电脑」「回收站」这类位置的内部名是 ::{GUID}，粘到文件对话框里
            // 跳不过去。与其让用户粘完发现没反应，不如这里就说清楚。
            if (path.StartsWith("::", StringComparison.Ordinal))
            {
                SetStatusDetail("当前位置没有可复制的文件夹路径（这是虚拟位置）");
                return true;
            }

            // WPF 的 Clipboard.SetDataObject 没有重试重载（那是 WinForms 的），
            // 剪贴板被别的程序短暂占用时会直接抛 COMException，所以自己重试几轮。
            // copy: true —— 本程序退出后剪贴板内容仍然有效。
            bool ok = false;
            for (int attempt = 0; attempt < 8 && !ok; attempt++)
            {
                try
                {
                    Clipboard.SetDataObject(path, true);
                    ok = true;
                }
                catch (Exception)
                {
                    if (attempt < 7) System.Threading.Thread.Sleep(40);
                }
            }

            if (!ok)
            {
                SetStatusDetail("复制路径失败：剪贴板被其他程序占用，请稍后重试");
                return true;
            }

            SetStatusDetail((isCurrentFolder ? "已复制当前目录路径：" : "已复制路径：") + path);
            return true;
        }

        /// <summary>标签右键菜单：复制该标签当前文件夹的完整路径。</summary>
        private void TabMenuCopyPath_Click(object sender, RoutedEventArgs e)
        {
            var tab = (sender as FrameworkElement)?.DataContext as TabModel;
            if (tab != null) CopyPathToClipboard(tab.ParsingName);
        }

        /// <summary>
        /// Ctrl+G：当前目录快速跳转（内建，不依赖 Listary）。
        ///
        /// 为什么要延后一拍：这条按键常常是在消息泵过滤里被看见的（焦点在系统
        /// 文件视图时，WPF 的 PreviewKeyDown 根本收不到），而在消息泵回调里直接
        /// ShowDialog 会在同一条消息里再开一个消息循环，容易把状态搅乱。
        /// 所以这里只负责排到 Dispatcher 队尾，真正的界面另起一拍再开。
        /// </summary>
        public void QueueQuickSearch()
        {
            if (QuickSearchWindow.IsOpen) return;

            Dispatcher.BeginInvoke(new Action(() => TryHandleQuickSearch()),
                System.Windows.Threading.DispatcherPriority.Input);
        }

        /// <summary>打开快速跳转面板，并按用户选择导航 / 打开文件。</summary>
        public bool TryHandleQuickSearch()
        {
            if (QuickSearchWindow.IsOpen) return false;

            TabModel tab = _activeTab;
            if (tab == null) return false;

            // 就地重命名时按 Ctrl+G 不该弹面板（那是原生 Edit，用户可能只是想
            // 输入字母 g）。地址栏里则无所谓，照样弹。
            if (IsNativeEditFocused()) return false;

            QuickSearchResult result = QuickSearchWindow.Prompt(this, tab.ParsingName);
            if (result == null || string.IsNullOrEmpty(result.Path)) return true;

            if (result.IsDirectory)
            {
                // 目录：直接跳进去（同一个目录就不动，免得白闪一下）
                string current = (tab.ParsingName ?? string.Empty).TrimEnd('\\');
                string target = result.Path.TrimEnd('\\');
                if (string.Equals(current, target, StringComparison.OrdinalIgnoreCase))
                {
                    SetStatusDetail("已经在这个文件夹里了");
                }
                else
                {
                    NavigateToLocationAndSelect(result.Path, null);
                }
            }
            else
            {
                // 文件：先选中它（这样面板关掉后视线正好落在目标上），再交给默认程序
                SelectAfterNavigation(tab, result.Path);
                OpenWithShell(result.Path);
            }

            return true;
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;

            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            bool alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;

            if (ctrl && key == Key.T)
            {
                NewTab_Click(null, null);
                e.Handled = true;
            }
            else if (ctrl && key == Key.W)
            {
                CloseTab(_activeTab);
                e.Handled = true;
            }
            else if (ctrl && key == Key.Tab)
            {
                SwitchTab(shift ? -1 : 1);
                e.Handled = true;
            }
            else if (ctrl && key == Key.L)
            {
                FocusAddressBar();
                e.Handled = true;
            }
            else if (ctrl && key == Key.B)
            {
                ToggleNavPane_Click(null, null);
                e.Handled = true;
            }
            else if (ctrl && key == Key.G)
            {
                // 焦点在 WPF 控件（工具栏 / 标签栏 / 地址栏）时走这里；
                // 焦点在系统文件视图时按键由 App 的消息泵过滤接住。
                QueueQuickSearch();
                e.Handled = true;
            }
            else if (ctrl && key == Key.D)
            {
                AddCurrentToFavorites();
                e.Handled = true;
            }
            else if (key == Key.F5)
            {
                if (_activeTab != null) _activeTab.Refresh();
                e.Handled = true;
            }
            else if (alt && key == Key.Left)
            {
                if (_activeTab != null) _activeTab.GoBack();
                e.Handled = true;
            }
            else if (alt && key == Key.Right)
            {
                if (_activeTab != null) _activeTab.GoForward();
                e.Handled = true;
            }
            else if (alt && key == Key.Up)
            {
                if (_activeTab != null) _activeTab.GoUp();
                e.Handled = true;
            }
            else if (key == Key.Delete)
            {
                // 文件列表自己会接 Del（焦点在系统视图里时按键根本不进 WPF），
                // 这里只兜住"焦点停在工具栏 / 标签栏等 WPF 控件上"的情况。
                // 输入框里的 Del 是编辑文字，绝不能拿去删文件。
                if (!IsTextEditing() && !IsNativeEditFocused())
                {
                    TabModel tab = _activeTab;
                    if (tab != null && tab.Host != null && !tab.IsCustomView &&
                        tab.Host.DeleteSelection(shift))
                    {
                        e.Handled = true;
                    }
                }
            }
        }

        /// <summary>
        /// 焦点是否在文件区那个原生"重命名"输入框里（不是 WPF 控件，IsTextEditing 看不到）。
        /// 那里按 Ctrl+C/X/V/A、Del 都是在编辑文字，不能当"操作文件"。
        /// </summary>
        private bool IsNativeEditFocused()
        {
            TabModel tab = _activeTab;
            return tab != null && tab.Host != null && tab.Host.IsInlineEditFocused();
        }

        /// <summary>焦点是否在可输入文字的控件上（地址栏、重命名框）。</summary>
        private static bool IsTextEditing()
        {
            var element = Keyboard.FocusedElement as DependencyObject;
            while (element != null)
            {
                if (element is TextBox || element is PasswordBox) return true;
                element = element is Visual
                    ? VisualTreeHelper.GetParent(element)
                    : LogicalTreeHelper.GetParent(element);
            }
            return false;
        }

        #endregion

        #region 系统接管

        /// <summary>
        /// 处理"另一个进程把路径转发过来"的请求。双击文件夹时 Shell 每次都会
        /// 启动一个新进程，那个进程会把路径丢给这里，所以必须开成本窗口的新标签，
        /// 不能再弹一个新窗口。
        /// </summary>
        public void HandleExternalRequest(string payload)
        {
            if (string.IsNullOrEmpty(payload) || payload == SingleInstanceBridge.ActivateCommand)
            {
                EnsureAtLeastOneTab();
                ActivateWindow();
                return;
            }

            if (!payload.StartsWith(SingleInstanceBridge.OpenCommand, StringComparison.Ordinal))
            {
                EnsureAtLeastOneTab();
                ActivateWindow();
                return;
            }

            string path = payload.Substring(SingleInstanceBridge.OpenCommand.Length).Trim();
            ActivateWindow();

            if (string.IsNullOrEmpty(path))
            {
                EnsureAtLeastOneTab();
                return;
            }

            path = CommandLineOptions.Normalize(path);
            if (string.IsNullOrEmpty(path))
            {
                EnsureAtLeastOneTab();
                return;
            }

            // 目标就是当前标签所在目录，不重复开标签
            if (_activeTab != null &&
                string.Equals(_activeTab.ParsingName, path, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // 记一条：这类"双击没反应/打不开"的反馈，第一时间要能对上日志
            App.Note("外部请求开新标签: " + path);
            CreateTab(path);
        }

        #region 接管系统资源管理器窗口

        /// <summary>
        /// 按设置开/关"对话框跟随"：在别家程序的打开/保存对话框里切一下本程序
        /// （或任意资源管理器窗口），对话框就跳到那个目录。
        /// </summary>
        private void ApplyFileDialogSync()
        {
            bool enable = _settings.ShouldSyncFileDialogs && !_options.SafeMode && _mainHwnd != IntPtr.Zero;

            if (!enable)
            {
                if (_fileDialogSync != null) _fileDialogSync.Stop();
                return;
            }

            if (_fileDialogSync == null)
            {
                _fileDialogSync = new FileDialogSync();
                _fileDialogSync.LocalPathProvider = CurrentFolderPathForShell;
            }

            _fileDialogSync.LocalWindow = _mainHwnd;
            if (!_fileDialogSync.IsRunning) _fileDialogSync.Start();

            StartTakeoverWatchdog();
        }

        /// <summary>
        /// 按设置开/关窗口接管。只管"本进程启动之后新出现的系统资源管理器窗口"，
        /// 对应微信"打开所在文件夹"、浏览器"在文件夹中显示"这类动作。
        /// </summary>
        private void ApplyExplorerTakeover()
        {
            bool enable = _settings.ShouldTakeOverExplorerWindows && !_options.SafeMode;

            if (!enable)
            {
                if (_explorerTakeover != null) _explorerTakeover.Stop();
                return;
            }

            if (_explorerTakeover == null)
            {
                _explorerTakeover = new ExplorerTakeover();
                _explorerTakeover.TakenOver += OnExplorerWindowTakenOver;
            }

            if (!_explorerTakeover.IsRunning) _explorerTakeover.Start();

            StartTakeoverWatchdog();
        }

        /// <summary>
        /// 钩子线程万一挂了（COM/Shell 的偶发异常），10 秒内自动重装，
        /// 而不是等用户发现"接管又失效了"。
        /// </summary>
        private void StartTakeoverWatchdog()
        {
            if (_takeoverWatchdog != null) return;

            _takeoverWatchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            _takeoverWatchdog.Tick += (s, e) =>
            {
                if (_exiting) return;
                if (_options.SafeMode) return;

                if (_settings.ShouldTakeOverExplorerWindows && _explorerTakeover != null &&
                    !_explorerTakeover.IsRunning)
                {
                    App.Note("接管钩子已停止，自动重启");
                    try { _explorerTakeover.Start(); }
                    catch (Exception ex) { App.Note("重启接管钩子失败: " + ex.Message); }
                }

                if (_settings.ShouldSyncFileDialogs && _fileDialogSync != null &&
                    !_fileDialogSync.IsRunning)
                {
                    App.Note("对话框跟随钩子已停止，自动重启");
                    try { _fileDialogSync.Start(); }
                    catch (Exception ex) { App.Note("重启对话框跟随失败: " + ex.Message); }
                }
            };
            _takeoverWatchdog.Start();
        }

        /// <summary>
        /// 系统资源管理器窗口被拦下来了：在 NanoExplorer 里打开同一目录，
        /// 并把原来选中的项也选上（微信"打开所在文件夹"会带一个文件）。
        /// </summary>
        private void OnExplorerWindowTakenOver(string folder, List<string> selected)
        {
            if (string.IsNullOrEmpty(folder)) return;

            ActivateWindow();

            // 压缩包这类容器：路径是文件本身，不是一个目录。
            bool container = IsContainerTarget(folder);

            TabModel target = null;

            // 已经在这个位置的标签就直接用，别为同一个位置再堆一个标签
            foreach (TabModel tab in _tabs)
            {
                if (tab.Host == null) continue;
                if (string.Equals(tab.Host.CurrentParsingName, folder, StringComparison.OrdinalIgnoreCase))
                {
                    target = tab;
                    break;
                }
            }

            if (target == null)
            {
                target = CreateTab(folder);
                if (container) WatchContainerFallback(target, folder);
            }
            else
            {
                ActivateTab(target);
            }

            if (!container && selected != null && selected.Count > 0)
            {
                SelectItemsWhenReady(target, folder, selected, 0);
            }

            ShowInfoBar("已从系统文件管理器接管：" + DescribeTakeoverTarget(folder));
        }

        /// <summary>提示条上的目标名：此电脑显示中文名，别把 CLSID 甩给用户看。</summary>
        private static string DescribeTakeoverTarget(string folder)
        {
            if (NavTreeBuilder.IsThisPcPath(folder)) return "此电脑";
            return folder;
        }

        /// <summary>是不是"能被当文件夹浏览的文件"（zip、cab 这类 shell 容器）。</summary>
        private static bool IsContainerTarget(string path)
        {
            return ShellPathInfo.IsContainerFile(path);
        }

        /// <summary>
        /// 容器文件按目录打开后可能失败：有些压缩格式没装命名空间扩展，
        /// Shell 建不出文件视图。失败就退回"打开所在目录并选中它"，
        /// 免得用户点了压缩包却停在一条错误提示上。
        /// </summary>
        private void WatchContainerFallback(TabModel tab, string file)
        {
            if (tab == null) return;

            EventHandler<string> handler = null;
            handler = (s, failedPath) =>
            {
                if (!string.Equals(failedPath, file, StringComparison.OrdinalIgnoreCase)) return;

                tab.NavigationFailed -= handler;

                string parent = null;
                string name = null;
                try
                {
                    parent = Path.GetDirectoryName(file);
                    name = Path.GetFileName(file);
                }
                catch (Exception) { }

                if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return;

                App.Note("容器无法浏览，退回所在目录: " + file);
                tab.NavigateTo(parent);
                if (!string.IsNullOrEmpty(name))
                {
                    SelectItemsWhenReady(tab, parent, new List<string> { name }, 0);
                }
                ShowInfoBar("无法在 NanoExplorer 里浏览 “" + name + "”，已打开所在目录");
            };

            tab.NavigationFailed += handler;
        }

        /// <summary>
        /// 等文件列表把这一批项建出来再选中。系统视图是异步填充的，
        /// 刚导航完就 SelectItem 会掉在空列表上。
        /// </summary>
        private void SelectItemsWhenReady(TabModel tab, string folder, List<string> names, int attempt)
        {
            if (tab == null || tab.Host == null || names == null || names.Count == 0) return;

            if (tab.Host.IsBrowserReady &&
                string.Equals(tab.Host.CurrentParsingName, folder, StringComparison.OrdinalIgnoreCase))
            {
                int done = 0;
                foreach (string name in names)
                {
                    string full;
                    try { full = System.IO.Path.Combine(folder, name); }
                    catch (Exception) { continue; }

                    if (tab.Host.SelectItemByPath(full)) done++;
                }

                if (done > 0) return;
            }

            if (attempt >= 40) return;   // 40 × 120ms ≈ 4.8s，够慢盘把目录读出来

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                SelectItemsWhenReady(tab, folder, names, attempt + 1);
            };
            timer.Start();
        }

        #endregion

        private void ActivateWindow()
        {
            // 从托盘 / 最小化状态唤回：先在 UI 线程还原并显示，
            // 再由 WindowActivator 绕开前台锁定把键盘焦点真正抢过来。
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;

            Show();
            WindowActivator.ForceActivate(this);
        }

        private void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            RefreshSettingsMenu();
            PrepareSettingsPopup();
            SettingsPopup.IsOpen = true;
        }

        /// <summary>小屏上菜单会超出屏幕，给内容加一个随工作区变化的最大高度。</summary>
        private void PrepareSettingsPopup()
        {
            if (SettingsScroll == null) return;
            double available = SystemParameters.WorkArea.Height - 150;
            SettingsScroll.MaxHeight = Math.Max(320, available);
        }

        #region 字号

        private void FontSizeOption_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button == null) return;

            string tag = button.Tag as string;

            double scale = Typography.Normal;
            if (tag == "small") scale = Typography.Small;
            else if (tag == "large") scale = Typography.Large;
            else if (tag == "huge") scale = Typography.Huge;

            SetFontScale(scale);
        }

        private void SetFontScale(double scale)
        {
            Typography.Apply(scale);

            _settings.FontScale = scale;
            ApplyMetrics();
            SaveSettings();

            UpdateFontOptionButtons();
            ApplyListFontToTabs();

            // 行高变了，地址栏宽度也变了，等一帧再重排面包屑（同步做会量到旧尺寸）。
            Dispatcher.BeginInvoke(new Action(() =>
            {
                UpdateCrumbOverflow();
            }), DispatcherPriority.Loaded);
        }

        /// <summary>
        /// 把当前字号下发给所有标签里的系统文件列表。
        /// 文件列表不是 WPF 控件，DynamicResource 改不到它，必须显式换字体。
        /// </summary>
        private void ApplyListFontToTabs()
        {
            double size = Typography.Size("FontSizeBase");

            foreach (TabModel tab in _tabs)
            {
                if (tab.Host == null) continue;
                tab.Host.ListFontSize = size;
            }
        }

        private void UpdateFontOptionButtons()
        {
            double scale = Typography.Scale;

            MarkFontOption(FontSmallButton, Math.Abs(scale - Typography.Small) < 0.01);
            MarkFontOption(FontNormalButton, Math.Abs(scale - Typography.Normal) < 0.01);
            MarkFontOption(FontLargeButton, Math.Abs(scale - Typography.Large) < 0.01);
            MarkFontOption(FontHugeButton, Math.Abs(scale - Typography.Huge) < 0.01);
        }

        private static void MarkFontOption(Button button, bool selected)
        {
            if (button == null) return;

            if (selected)
            {
                button.SetResourceReference(BackgroundProperty, "AccentSoftBrush");
                button.SetResourceReference(ForegroundProperty, "AccentBrush");
                button.FontWeight = FontWeights.SemiBold;
            }
            else
            {
                button.Background = Brushes.Transparent;
                button.SetResourceReference(ForegroundProperty, "TextPrimary");
                button.FontWeight = FontWeights.Normal;
            }
        }

        #endregion

        private void ToggleExplorerTakeover_Click(object sender, RoutedEventArgs e)
        {
            SettingsPopup.IsOpen = false;

            _settings.TakeOverExplorerWindows = !_settings.ShouldTakeOverExplorerWindows;
            SaveSettings();
            ApplyExplorerTakeover();
            RefreshSettingsMenu();

            if (_tray != null) _tray.SetTakeoverChecked(_settings.ShouldTakeOverExplorerWindows);

            ShowInfoBar(_settings.ShouldTakeOverExplorerWindows
                ? "已接管：微信“打开所在文件夹”、浏览器“在文件夹中显示”这类窗口会转到 NanoExplorer。"
                : "已关闭窗口接管：这类位置仍由系统文件管理器打开。");

            App.Diag("窗口接管切换: " + _settings.ShouldTakeOverExplorerWindows +
                     " 运行中=" + (_explorerTakeover != null && _explorerTakeover.IsRunning));
        }

        private void ToggleFileDialogSync_Click(object sender, RoutedEventArgs e)
        {
            SettingsPopup.IsOpen = false;

            _settings.SyncFileDialogs = !_settings.ShouldSyncFileDialogs;
            SaveSettings();
            ApplyFileDialogSync();
            RefreshSettingsMenu();

            ShowInfoBar(_settings.ShouldSyncFileDialogs
                ? "已开启：在打开/保存对话框里切回本程序（或资源管理器窗口），对话框会跟到那个目录。"
                : "已关闭：对话框不再跟随任何窗口的目录。");

            App.Diag("对话框跟随切换: " + _settings.ShouldSyncFileDialogs +
                     " 运行中=" + (_fileDialogSync != null && _fileDialogSync.IsRunning));
        }

        private void ToggleCloseToTray_Click(object sender, RoutedEventArgs e)
        {
            SettingsPopup.IsOpen = false;

            _settings.CloseToTray = !_settings.ShouldCloseToTray;
            SaveSettings();
            RefreshSettingsMenu();

            ShowInfoBar(_settings.ShouldCloseToTray
                ? "关闭窗口时会留在托盘继续运行，Win+E 和微信打开文件夹仍会接管；要退出请用托盘右键菜单。"
                : "关闭窗口将直接退出程序，系统文件管理器窗口的接管也会失效。");
        }

        private void ToggleAutoStart_Click(object sender, RoutedEventArgs e)
        {
            SettingsPopup.IsOpen = false;

            bool enable = !AutoStartManager.IsEnabled;
            string error;
            bool ok = AutoStartManager.SetEnabled(enable, out error);

            RefreshSettingsMenu();

            ShowInfoBar(!ok
                ? "设置开机启动失败：" + error + "（如果装了 360 等安全软件，可能是它拦截了开机启动项，允许后重试）"
                : (enable
                    ? "已设置开机自动启动（在「启动」文件夹放了快捷方式，不写注册表）。"
                    : "已取消开机自动启动。"));
        }

        private void ToggleLogging_Click(object sender, RoutedEventArgs e)
        {
            SettingsPopup.IsOpen = false;

            _settings.LoggingEnabled = !_settings.ShouldLog;
            App.SetLoggingEnabled(_settings.ShouldLog);
            SaveSettings();
            RefreshSettingsMenu();

            ShowInfoBar(_settings.ShouldLog
                ? "已开启日志：启动、接管判定等会写入配置目录的 app.log / error.log（单文件超过上限会自动清空重来）。"
                : "已关闭日志：不再写入 app.log / error.log（已有日志文件保留，不会自动删除）。");
        }

        /// <summary>
        /// 清理旧版（≤0.9.38）写进注册表的接管项，并移除开机启动快捷方式。
        /// 只做删除/还原，新装的版本点了基本是空操作；0.9.41 起的卸载登记
        /// （UninstallRegistration）由主程序维护，不在这里删。
        /// </summary>
        private void RestoreDefaults_Click(object sender, RoutedEventArgs e)
        {
            SettingsPopup.IsOpen = false;

            string message;
            bool ok = LegacyRegistryCleanup.CleanAll(out message);
            string autoError;
            AutoStartManager.SetEnabled(false, out autoError);

            RefreshSettingsMenu();

            ShowInfoBar(ok
                ? "已清理旧版写入的注册表接管项（文件夹打开方式已还原为系统默认），并移除开机启动。"
                : message);
        }

        #region 文件显示（Windows 全局文件夹选项）

        // 上一次读到的系统设置值。系统「文件夹选项」里改完回到本窗口时，
        // 用它判断到底变没变 —— 没变就别白刷一遍视图（刷新会丢选中、有 IO）。
        private bool _folderOptionsSeen;
        private bool _seenShowHidden;
        private bool _seenShowSystem;
        private bool _seenShowExtensions;

        private void OpenFolderOptions_Click(object sender, RoutedEventArgs e)
        {
            SettingsPopup.IsOpen = false;

            if (FolderOptions.OpenSystemDialog())
            {
                SetStatusDetail("已打开系统「文件夹选项」，改完回到这里会自动同步");
            }
            else
            {
                ShowInfoBar("打不开系统「文件夹选项」，可以在「运行」里输入 control folders 打开。");
            }
        }

        /// <summary>
        /// 从系统读一次三项设置，变了才刷新视图（只读注册表，不写）。
        ///
        /// 触发点：窗口重新激活 —— 用户去系统「文件夹选项」里改完回来。
        /// 系统对话框是模态的，关闭后本窗口拿回焦点，这时同步一次就不会出现"两处显示不一致"。
        /// </summary>
        private void SyncFolderOptionsFromSystem(bool forceRefreshViews)
        {
            bool hidden, system, extensions;
            try
            {
                hidden = FolderOptions.ShowHiddenFiles;
                system = FolderOptions.ShowSystemFiles;
                extensions = FolderOptions.ShowFileExtensions;
            }
            catch (Exception)
            {
                return;     // 读注册表失败：保持现状，不打扰用户
            }

            bool changed = !_folderOptionsSeen ||
                           hidden != _seenShowHidden ||
                           system != _seenShowSystem ||
                           extensions != _seenShowExtensions;

            _folderOptionsSeen = true;
            _seenShowHidden = hidden;
            _seenShowSystem = system;
            _seenShowExtensions = extensions;

            if (!changed && !forceRefreshViews) return;

            foreach (TabModel tab in _tabs)
            {
                if (tab == null || tab.Host == null) continue;
                if (tab.IsCustomView) continue;     // 此电脑是自绘的，跟这些设置无关
                try
                {
                    tab.Host.Refresh();
                }
                catch (Exception) { }
            }
        }

        private void OnWindowActivated(object sender, EventArgs e)
        {
            // 用户可能刚从系统「文件夹选项」回来：没变就什么都不做
            SyncFolderOptionsFromSystem(false);

            // 在别的程序里拷完/删完文件切回来：立刻补读一次容量并恢复轮询
            if (_activeTab != null && _activeTab.IsThisPcView)
            {
                if (!DriveTilesReading) RefreshThisPcPanel(true);
                UpdateDriveCapacityPolling(true);
            }

            // 外壳那边"当前活动浏览器是谁"靠这个状态判断：激活/失活都要报一次，
            // 否则外部工具取到的可能是别的窗口的目录。
            ShellWindowsBridge.NotifyActivated(true);
            SyncShellWindowPath();
        }

        private void OnWindowDeactivated(object sender, EventArgs e)
        {
            ShellWindowsBridge.NotifyActivated(false);

            // 窗口不在前台时不需要轮询磁盘容量；切回来时 Activated 会立刻补一次
            UpdateDriveCapacityPolling(false);
        }

        /// <summary>
        /// 告诉外壳"本窗口现在在哪个目录"（Listary 的 Ctrl+G 取的就是这个）。
        /// 虚拟项（此电脑 / 控制面板）没有真实路径，给空串让对方的缓存停在最后
        /// 一个真实目录上，比塞一句 "::{20D04FE0-...}" 更有用。
        /// </summary>
        private string CurrentFolderPathForShell()
        {
            TabModel tab = _activeTab;
            if (tab == null) return string.Empty;

            string path = tab.ParsingName;
            if (string.IsNullOrEmpty(path)) return string.Empty;
            if (path.StartsWith("::", StringComparison.Ordinal)) return string.Empty;

            return path;
        }

        private void SyncShellWindowPath()
        {
            string path = CurrentFolderPathForShell();
            if (!string.IsNullOrEmpty(path)) ShellWindowsBridge.NotifyNavigated(path);
        }

        #endregion

        private void OpenConfigFolder_Click(object sender, RoutedEventArgs e)
        {
            SettingsPopup.IsOpen = false;

            // 直接在自己窗口里打开：走 explorer.exe 的话会被"接管资源管理器窗口"
            // 拦下来再转回自己，绕一圈还多一个进程。
            string dir = SettingsStore.ConfigDirectory;
            if (string.IsNullOrEmpty(dir) || !System.IO.Directory.Exists(dir))
            {
                ShowInfoBar("配置目录还不存在：" + dir);
                return;
            }

            CreateTab(dir);
        }

        private void RefreshSettingsMenu()
        {
            if (ExplorerTakeoverCheck == null) return;

            ExplorerTakeoverCheck.Text = _settings.ShouldTakeOverExplorerWindows ? "✓" : string.Empty;
            ExplorerTakeoverStatusText.Text = _settings.ShouldTakeOverExplorerWindows
                ? "微信“打开所在文件夹”等会转到本程序（需本程序在后台运行）"
                : "已关闭：这类窗口仍由系统资源管理器打开";

            FileDialogSyncCheck.Text = _settings.ShouldSyncFileDialogs ? "✓" : string.Empty;
            FileDialogSyncStatusText.Text = _settings.ShouldSyncFileDialogs
                ? "对话框开着时切回本程序（或资源管理器），它就跟到那个目录"
                : "已关闭：对话框不会跟随任何窗口的目录";

            CloseToTrayCheck.Text = _settings.ShouldCloseToTray ? "✓" : string.Empty;
            CloseToTrayStatusText.Text = _settings.ShouldCloseToTray
                ? (_tray != null && _tray.IsVisible ? "正在后台运行：Win+E 也会接管" : "关闭窗口后程序继续在后台待命")
                : "关闭窗口即退出，接管随之失效";

            AutoStartCheck.Text = AutoStartManager.IsEnabled ? "✓" : string.Empty;

            LoggingCheck.Text = _settings.ShouldLog ? "✓" : string.Empty;
            LoggingStatusText.Text = _settings.ShouldLog
                ? "写入配置目录的 app.log / error.log（单文件 1MB / 512KB 封顶）"
                : "已关闭（默认）：不写日志文件，排查问题时再打开";

            NavPaneCheck.Text = _navPaneVisible ? "✓" : string.Empty;
            VersionText.Text = "NanoExplorer " + typeof(MainWindow).Assembly.GetName().Version.ToString(3);

            UpdateFontOptionButtons();
            UpdateThemeOptionButtons();
        }

        #endregion

        #region 设置持久化

        private void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            // 先注销 ShellWindows 登记：窗口要没了，集合里留着僵尸项会让
            // 外部工具（Listary 之类）问到一个已经失效的窗口。
            ShellWindowsBridge.Detach();

            // 关窗不等于退出：接管窗口靠的是本进程里的钩子，进程没了钩子就没了。
            // 所以默认躲进托盘继续待命；要彻底退出用托盘菜单，或 Shift+关窗。
            bool forceExit = _exiting || Keyboard.Modifiers == ModifierKeys.Shift;

            if (!forceExit && _settings.ShouldCloseToTray)
            {
                e.Cancel = true;
                SaveSettings();
                HideToTray();
                return;
            }

            if (_selectionTimer != null) _selectionTimer.Stop();

            if (_driveCapacityTimer != null) _driveCapacityTimer.Stop();

            if (_takeoverWatchdog != null)
            {
                _takeoverWatchdog.Stop();
                _takeoverWatchdog = null;
            }

            if (_tray != null)
            {
                _tray.Dispose();
                _tray = null;
            }

            if (_explorerTakeover != null)
            {
                _explorerTakeover.TakenOver -= OnExplorerWindowTakenOver;
                _explorerTakeover.Dispose();
                _explorerTakeover = null;
            }

            if (_fileDialogSync != null)
            {
                _fileDialogSync.Dispose();
                _fileDialogSync = null;
            }


            SaveSettings();
            ThemeManager.ThemeChanged -= OnThemeChanged;
        }

        #region 托盘常驻

        private void EnsureTray()
        {
            if (_tray != null)
            {
                _tray.Show();
                return;
            }

            _tray = new TrayIcon();
            _tray.ShowRequested += OnTrayShowRequested;
            _tray.ExitRequested += OnTrayExitRequested;
            _tray.TakeoverToggleRequested += OnTrayTakeoverToggleRequested;
            _tray.SetTakeoverChecked(_settings.ShouldTakeOverExplorerWindows);
            _tray.Show();
        }

        /// <summary>藏到托盘：保留进程，接管钩子继续工作。</summary>
        private void HideToTray()
        {
            EnsureTray();

            // 关之前把最大化状态还原，不然下次 Show 出来是个空壳
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;

            // 收进托盘就把所有标签都关掉，别让每个标签的原生视图 / COM 引用在后台一直挂着。
            // 再次从托盘打开时由 EnsureAtLeastOneTab 补回一个标签，回到原目录。
            UpdateDriveCapacityPolling(false);
            CloseAllTabs();

            Hide();
            _tray.ShowBackgroundHint();
            App.Note("窗口已收进托盘，接管钩子继续在后台运行");
        }

        private void OnTrayShowRequested()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                EnsureAtLeastOneTab();
                ActivateWindow();
                RefreshSettingsMenu();
            }));
        }

        private void OnTrayExitRequested()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _exiting = true;
                if (_tray != null)
                {
                    _tray.Dispose();
                    _tray = null;
                }

                Close();
            }));
        }

        private void OnTrayTakeoverToggleRequested()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _settings.TakeOverExplorerWindows = !_settings.ShouldTakeOverExplorerWindows;
                SaveSettings();
                ApplyExplorerTakeover();
                RefreshSettingsMenu();

                if (_tray != null) _tray.SetTakeoverChecked(_settings.ShouldTakeOverExplorerWindows);
            }));
        }

        #endregion

        private void SaveSettings()
        {
            _settings.Bookmarks = _bookmarks.ToList();

            // 诊断模式会把窗口拉窄做排版验证，别把这个尺寸写进用户配置。
            if (WindowState == WindowState.Normal && !App.DiagnosticsEnabled)
            {
                _settings.WindowWidth = Width;
                _settings.WindowHeight = Height;
            }

            _settings.WindowMaximized = WindowState == WindowState.Maximized;
            _settings.Theme = ThemeManager.Current.ToString();
            _settings.ShowNavPane = _navPaneVisible;
            _settings.FontScale = Typography.Scale;
            _settings.ViewMode = FileViewModes.ToKey(_viewMode);

            if (_activeTab != null && !string.IsNullOrEmpty(_activeTab.ParsingName))
            {
                _settings.LastPath = _activeTab.ParsingName;
            }

            SettingsStore.Save(_settings);
        }

        #endregion
    }
}
