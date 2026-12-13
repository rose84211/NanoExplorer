using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows.Threading;
using NanoExplorer.Interop;
using NanoExplorer.Services;

namespace NanoExplorer.Models
{
    /// <summary>
    /// 一个标签页 = 一个独立的 ExplorerBrowser 实例 + 独立历史栈。
    /// 标签之间互不影响，关掉一个不会影响其它标签的浏览状态。
    /// </summary>
    public class TabModel : INotifyPropertyChanged
    {
        private readonly List<string> _history = new List<string>();
        private int _historyIndex = -1;

        // 前进/后退的"意图"：-1 后退、+1 前进、0 无。
        // 以前靠"落点等于上一条还是下一条"猜方向，历史里一旦出现相同路径就会猜反，
        // 表现就是侧键跳转错乱。现在由发起方明确写下方向，落点对上才改指针。
        private int _historyIntent;
        private string _historyIntentTarget;

        private string _title = "新标签页";
        private string _parsingName;
        private bool _isActive;
        private bool _isLoading;
        private bool _canGoUp;
        private bool _isThisPcView;

        /// <summary>宿主窗口还没就绪时暂存的导航目标。</summary>
        private string _queuedPath;

        private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

        public TabModel()
        {
            Host = new ShellViewHost();
            Host.Navigated += OnHostNavigated;
            Host.NavigationFailed += OnHostNavigationFailed;

            // 系统视图里双击空白 / 按 Backspace 回上级时也要走本标签的统一逻辑，
            // 否则从盘根往上会跳回系统原生视图，看不到自绘的“此电脑”。
            Host.UpRequested += (s, e) => GoUp();

            // 鼠标侧键（文件区原生视图里按下的前进/后退）走本标签的历史栈
            Host.BackRequested += (s, e) => GoBack();
            Host.ForwardRequested += (s, e) => GoForward();
        }

        public ShellViewHost Host { get; private set; }

        public event PropertyChangedEventHandler PropertyChanged;

        /// <summary>导航失败（路径不存在、无权限等）。</summary>
        public event EventHandler<string> NavigationFailed;

        #region 绑定属性

        public string Title
        {
            get { return _title; }
            private set
            {
                if (_title == value) return;
                _title = value;
                RaisePropertyChanged("Title");
            }
        }

        private double _tabWidth = 220.0;

        /// <summary>
        /// 这枚标签此刻的宽度（DIP），由主窗口按"标签数 / 可用宽度"统一算出来。
        ///
        /// 原来靠 MinWidth/MaxWidth 让标题自己撑，标签一多就超出可视区被裁掉，
        /// 最右边那枚的关闭按钮就跟着没了。现在宽度是外面算好的定值：
        /// 标签再多也一起变窄、标题用省略号，关闭按钮始终在视野里。
        /// </summary>
        public double TabWidth
        {
            get { return _tabWidth; }
            set
            {
                if (Math.Abs(_tabWidth - value) < 0.5) return;
                _tabWidth = value;
                RaisePropertyChanged("TabWidth");
            }
        }

        public string ParsingName
        {
            get { return _parsingName; }
            private set
            {
                if (_parsingName == value) return;
                _parsingName = value;
                RaisePropertyChanged("ParsingName");
            }
        }

        public bool IsActive
        {
            get { return _isActive; }
            set
            {
                if (_isActive == value) return;
                _isActive = value;
                RaisePropertyChanged("IsActive");
            }
        }

        public bool IsLoading
        {
            get { return _isLoading; }
            set
            {
                if (_isLoading == value) return;
                _isLoading = value;
                RaisePropertyChanged("IsLoading");
            }
        }

        public bool CanGoBack { get { return _historyIndex > 0; } }

        public bool CanGoForward
        {
            get { return _historyIndex >= 0 && _historyIndex < _history.Count - 1; }
        }

        public bool CanGoUp { get { return _canGoUp; } }

        /// <summary>
        /// 当前是否停在“此电脑”。
        /// 这里不用系统文件视图，改由窗口里的自绘视图接管（要画盘符容量条）。
        /// </summary>
        public bool IsThisPcView
        {
            get { return _isThisPcView; }
            private set
            {
                if (_isThisPcView == value) return;
                _isThisPcView = value;
                RaisePropertyChanged("IsThisPcView");
                RaisePropertyChanged("IsCustomView");
            }
        }

        /// <summary>是否由窗口自绘内容区（此时不能显示系统文件视图）。</summary>
        public bool IsCustomView
        {
            get { return _isThisPcView; }
        }

        #endregion

        #region 导航

        public string LastError { get { return Host.LastError; } }

        public void NavigateTo(string path)
        {
            TryNavigateTo(path);
        }

        /// <summary>返回是否真的导航成功，供地址栏判断要不要提示错误。</summary>
        public bool TryNavigateTo(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;

            if (NavTreeBuilder.IsThisPcPath(path))
            {
                EnterThisPc();
                return true;
            }

            // 控制面板这一族不在本程序里显示（侧栏那一项是交给系统打开的快捷方式）。
            // 走到这里说明是从地址栏 / 收藏硬闯进来的：直接失败，由窗口给出提示。
            if (NavTreeBuilder.IsControlPanelPath(path))
            {
                Host.ReportError("控制面板不在本程序里显示，请从左侧栏的“控制面板”打开系统窗口");
                return false;
            }

            string target = path.Trim();

            // 先把系统视图放出来：宿主窗口只有在可见时才会被创建，
            // 而在“此电脑”里它一直是折叠的。
            IsThisPcView = false;
            IsLoading = true;

            if (Host.IsBrowserReady)
            {
                _queuedPath = null;
                bool ok = Host.Navigate(target);
                if (!ok) IsLoading = false;
                return ok;
            }

            // 宿主窗口还没建好：排队等它就绪再导航（不能直接对着空窗口导航）
            _queuedPath = target;
            QueuePendingNavigation(0);
            return true;
        }

        private void QueuePendingNavigation(int attempt)
        {
            if (attempt > 240)
            {
                _queuedPath = null;
                IsLoading = false;
                return;
            }

            _dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                string target = _queuedPath;
                if (string.IsNullOrEmpty(target)) return;

                if (!Host.IsBrowserReady)
                {
                    QueuePendingNavigation(attempt + 1);
                    return;
                }

                _queuedPath = null;
                IsLoading = true;
                if (!Host.Navigate(target))
                {
                    IsLoading = false;
                    OnHostNavigationFailed(Host, target);
                }
            }));
        }

        public void GoBack()
        {
            MoveHistory(-1);
        }

        public void GoForward()
        {
            MoveHistory(1);
        }

        /// <summary>
        /// 沿历史栈走一步。方向是明确的，不靠"落点像不像上一条"去猜 ——
        /// 猜的时候，同一个目录在栈里出现两次（来回切换很常见）就会判断成反方向，
        /// 用户按后退却往前跳，这就是"侧键跳转错乱"的来源。
        /// </summary>
        private void MoveHistory(int delta)
        {
            int target = _historyIndex + delta;
            if (target < 0 || target >= _history.Count) return;

            string path = _history[target];

            _historyIntent = delta;
            _historyIntentTarget = path;

            // 目标打不开（被删、无权限、盘符离线）时把意图作废，历史指针不能跟着动。
            if (!TryNavigateTo(path))
            {
                _historyIntent = 0;
                _historyIntentTarget = null;
            }
        }

        public void GoUp()
        {
            if (_isThisPcView) return;

            string parent = Host.ParentParsingName;
            if (string.IsNullOrEmpty(parent)) return;

            NavigateTo(parent);
        }

        public void Refresh()
        {
            if (IsCustomView)
            {
                // 自绘视图由窗口重新读盘；这里只要让绑定刷新一下即可
                RaiseStateChanged();
                return;
            }

            Host.Refresh();
        }

        /// <summary>切到“此电脑”自绘视图：不创建系统文件视图，只更新位置与历史。</summary>
        private void EnterThisPc()
        {
            if (_isThisPcView)
            {
                // 已经在这里：本次"后退/前进"没有真的动，意图必须作废，
                // 否则会被下一次普通导航误当成方向指令。
                _historyIntent = 0;
                _historyIntentTarget = null;
                RaiseStateChanged();
                return;
            }

            _queuedPath = null;
            IsThisPcView = true;
            _canGoUp = false;
            IsLoading = false;

            Title = "此电脑";
            ParsingName = NavTreeBuilder.ThisPcPath;

            UpdateHistory(NavTreeBuilder.ThisPcPath);
            RaiseStateChanged();
        }

        private void OnHostNavigated(object sender, NavigatedEventArgs e)
        {
            _queuedPath = null;
            IsThisPcView = false;

            string display = e.DisplayName;
            if (string.IsNullOrWhiteSpace(display)) display = e.ParsingName;

            Title = string.IsNullOrWhiteSpace(display) ? "此电脑" : display;
            ParsingName = e.ParsingName;
            IsLoading = false;

            UpdateHistory(e.ParsingName);
            _canGoUp = Host.CanNavigateUp;

            RaiseStateChanged();
        }

        private void OnHostNavigationFailed(object sender, string target)
        {
            // 意图没落地：指针不动，免得后续导航被这条过期指令带偏。
            _historyIntent = 0;
            _historyIntentTarget = null;

            IsLoading = false;
            RaiseStateChanged();

            var handler = NavigationFailed;
            if (handler != null) handler(this, target);
        }

        /// <summary>
        /// 用"实际落点"驱动历史指针。落点和本次意图一致时才按方向走一格；
        /// 否则（被 Shell 重定向、路径改了写法、用户点了别处）按普通导航处理：
        /// 截掉前进栈、把落点追加到末尾。
        /// </summary>
        private void UpdateHistory(string parsingName)
        {
            if (string.IsNullOrEmpty(parsingName)) return;

            UpdateHistoryCore(parsingName);

            // 诊断模式下把指针位置也记下来：侧键/前进后退报"错乱"时，
            // 这一行能直接看出是"一次退两格"还是"指针没跟着落点走"。
            App.Diag("历史 " + (_historyIndex + 1) + "/" + _history.Count + " → " + parsingName);
        }

        private void UpdateHistoryCore(string parsingName)
        {
            if (string.IsNullOrEmpty(parsingName)) return;

            int intent = _historyIntent;
            string intended = _historyIntentTarget;
            _historyIntent = 0;
            _historyIntentTarget = null;

            if (intent != 0 && !string.IsNullOrEmpty(intended) && SamePath(intended, parsingName))
            {
                int target = _historyIndex + intent;
                if (target >= 0 && target < _history.Count)
                {
                    _historyIndex = target;
                    return;
                }
            }

            if (_historyIndex >= 0 && _historyIndex < _history.Count &&
                SamePath(_history[_historyIndex], parsingName))
            {
                return;
            }

            if (_historyIndex < 0)
            {
                _history.Clear();
                _history.Add(parsingName);
                _historyIndex = 0;
                return;
            }

            while (_history.Count > _historyIndex + 1)
            {
                _history.RemoveAt(_history.Count - 1);
            }

            _history.Add(parsingName);

            const int maxHistory = 200;
            if (_history.Count > maxHistory)
            {
                _history.RemoveRange(0, _history.Count - maxHistory);
            }

            _historyIndex = _history.Count - 1;
        }

        /// <summary>
        /// 同一个位置的不同写法要算同一条：磁盘根目录可能被读成 "E:" 或 "E:\"，
        /// 末尾多一个反斜杠时若按字符串比较就会当成新目录，历史栈里凭空多一条。
        /// </summary>
        private static bool SamePath(string left, string right)
        {
            if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase)) return true;
            if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) return false;

            string a = TrimTrailingSlash(left);
            string b = TrimTrailingSlash(right);
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        private static string TrimTrailingSlash(string path)
        {
            if (path.Length > 1 && path[path.Length - 1] == '\\')
            {
                // "C:\" 保留一个反斜杠，"C:\Windows\" 收成 "C:\Windows"
                if (path.Length == 3 && path[1] == ':') return path;
                return path.TrimEnd('\\');
            }
            return path;
        }

        #endregion

        private void RaiseStateChanged()
        {
            RaisePropertyChanged(null);
        }

        private void RaisePropertyChanged(string propertyName)
        {
            var handler = PropertyChanged;
            if (handler != null)
            {
                handler(this, new PropertyChangedEventArgs(propertyName));
            }
        }
    }
}
