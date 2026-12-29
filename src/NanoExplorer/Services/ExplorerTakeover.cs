using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using NanoExplorer.Interop;

namespace NanoExplorer.Services
{
    /// <summary>
    /// 接管“别的程序弹出来的系统资源管理器窗口”。
    ///
    /// 背景：微信里点“打开所在文件夹”、浏览器下载完成后点“在文件夹中显示”，
    /// 走的都是 Shell 的 SHOpenFolderAndSelectItems / explorer.exe /select，
    /// 由 explorer.exe 自己建窗口 —— 这条链路既不经过注册表里的文件夹动词，
    /// 也不会启动我们的进程，所以“接管双击文件夹”那套注册表方案管不到它。
    ///
    /// 做法：挂一个 WinEvent 钩子（EVENT_OBJECT_CREATE / EVENT_OBJECT_SHOW），
    /// 发现新的资源管理器窗口就先把它藏起来，读出它要显示的目录和选中项，
    /// 再把它关掉、改由 NanoExplorer 打开。用户看到的是 NanoExplorer 直接起来。
    ///
    /// 钩子为什么跑在独立线程上：WINEVENT_OUTOFCONTEXT 的回调是"投递"到装钩子的
    /// 线程的，界面线程忙着建视图时回调动辄晚 100ms 以上，资源管理器就会露一下脸。
    /// 放到自己带消息循环的 STA 线程上，从窗口露出到被藏起来只有几毫秒。
    /// </summary>
    public sealed class ExplorerTakeover : IDisposable
    {
        /// <summary>目录 + 要选中的文件名（可能为空，表示只定位到目录）。</summary>
        public event Action<string, List<string>> TakenOver;

        private const int TickMilliseconds = 15;
        private const int MaxAttempts = 100;        // 100 × 30ms = 3s，够慢机器建好文档
        private const uint WM_TIMER = 0x0113;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint WM_QUIT = 0x0012;

        private readonly List<Pending> _pending = new List<Pending>();
        private readonly HashSet<long> _seen = new HashSet<long>();

        /// <summary>已经决定"不管它"的窗口：此电脑这类虚拟位置，还给系统就好。</summary>
        private readonly HashSet<long> _released = new HashSet<long>();

        /// <summary>必须用字段接住：SetWinEventHook 只存函数指针，委托被回收就断线了。</summary>
        private readonly NativeMethods.WinEventProc _hookProc;

        private int _tick;

        private Thread _thread;
        private uint _threadId;
        private UIntPtr _timerId;
        private IntPtr _hook;
        private volatile bool _running;

        /// <summary>对一个候选窗口的处理结论。</summary>
        private enum Disposition
        {
            /// <summary>还读不出目标（文档没建好），下轮再来。</summary>
            Wait,

            /// <summary>能在自己窗口里显示，接管。</summary>
            TakeOver,

            /// <summary>我们不支持的虚拟位置（回收站、控制面板等），还给系统。</summary>
            Release
        }

        private sealed class Pending
        {
            public IntPtr Hwnd;
            public int Attempts;

            /// <summary>我们把它藏起来之前，它本来就是显示着的。</summary>
            public bool Hidden;

            /// <summary>整个过程中曾经观察到它是可见的（用来决定超时后要不要放出来）。</summary>
            public bool SawVisible;


            /// <summary>窗口原本的位置：挪出屏幕前记下来，还回去的时候要用。</summary>
            public NativeRect OriginalRect;

            /// <summary>
            /// 建窗时记下的位置能不能用来还原。Explorer 建窗时常常先把它放在 (-32000,-32000)
            /// 这类屏幕外占位坐标上（控制面板 / 回收站窗口都会），这种坐标还回去等于没还 ——
            /// 0.9.42 的"控制面板打不开"就是这么来的：窗口确实 SW_SHOW 了，只是停在屏幕外。
            /// </summary>
            public bool OriginalRectUsable;

            /// <summary>建窗时所在显示器的工作区：原位置不可用时，把窗口居中放到这里。</summary>
            public NativeRect WorkArea;
        }

        public ExplorerTakeover()
        {
            _hookProc = OnWinEvent;
        }

        public bool IsRunning
        {
            get { return _running; }
        }

        #region 启动 / 停止

        public void Start()
        {
            if (_running) return;

            _running = true;
            _thread = new Thread(HookThread)
            {
                IsBackground = true,
                Name = "NanoExplorer.WindowHook"
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }

        public void Stop()
        {
            if (!_running) return;
            _running = false;

            uint id = _threadId;
            if (id != 0)
            {
                NativeMethods.PostThreadMessage(id, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            }

            try
            {
                if (_thread != null) _thread.Join(1500);
            }
            catch (Exception) { }

            _thread = null;
            _threadId = 0;
        }

        public void Dispose()
        {
            Stop();
        }

        #endregion

        #region 钩子线程

        private void HookThread()
        {
            _threadId = NativeMethods.GetCurrentThreadId();

            try { NativeMethods.CoInitializeEx(IntPtr.Zero, NativeMethods.COINIT_APARTMENTTHREADED); }
            catch (Exception) { }

            try
            {
                // 先把消息队列建出来：没有队列时装钩子，事件会无处投递，回调一次都不来。
                NativeMethods.MSG warmup;
                NativeMethods.PeekMessage(out warmup, IntPtr.Zero,
                    NativeMethods.WM_USER, NativeMethods.WM_USER, NativeMethods.PM_NOREMOVE);

                _hook = NativeMethods.SetWinEventHook(
                    NativeMethods.EVENT_OBJECT_CREATE, NativeMethods.EVENT_OBJECT_SHOW,
                    IntPtr.Zero, _hookProc, 0, 0,
                    NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);

                if (_hook == IntPtr.Zero)
                {
                    App.Note("接管资源管理器窗口失败：SetWinEventHook 返回 0");
                    _running = false;
                    return;
                }

                App.Note("窗口接管钩子已安装，线程=" + _threadId);

                // WM_TIMER 会投递到本线程的消息队列，用它驱动"反复藏 + 反复读目录"
                _timerId = NativeMethods.SetTimer(IntPtr.Zero, IntPtr.Zero, TickMilliseconds, IntPtr.Zero);

                NativeMethods.MSG msg;
                while (_running && NativeMethods.GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
                {
                    if (msg.message == WM_TIMER)
                    {
                        ProcessPending();
                        continue;
                    }

                    NativeMethods.TranslateMessage(ref msg);
                    NativeMethods.DispatchMessage(ref msg);
                }
            }
            catch (Exception ex)
            {
                App.Diag("窗口接管线程异常: " + ex.Message);
            }
            finally
            {
                if (_timerId != UIntPtr.Zero)
                {
                    NativeMethods.KillTimer(IntPtr.Zero, new IntPtr((long)_timerId.ToUInt64()));
                    _timerId = UIntPtr.Zero;
                }

                if (_hook != IntPtr.Zero)
                {
                    NativeMethods.UnhookWinEvent(_hook);
                    _hook = IntPtr.Zero;
                }

                // 走的时候把藏起来的窗口还回去，不能因为关功能把用户的窗口吞掉
                foreach (Pending item in _pending) Restore(item);
                _pending.Clear();
                _seen.Clear();
                _released.Clear();

                try { NativeMethods.CoUninitialize(); }
                catch (Exception) { }
            }
        }

        private void OnWinEvent(
            IntPtr hook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint thread, uint time)
        {
            if (!_running) return;
            if (idObject != NativeMethods.OBJID_WINDOW || idChild != 0) return;
            if (hwnd == IntPtr.Zero) return;
            if (!IsFolderWindow(hwnd)) return;

            long key = hwnd.ToInt64();
            if (_released.Contains(key)) return;   // 已经还给系统了，别再动它

            if (_seen.Contains(key))
            {
                // 同一个窗口的后续显示事件（Explorer 会在导航完成后再 ShowWindow 一次）：
                // 立刻再藏一遍，别等下一个轮询周期，否则每次都会露一下。
                if (NativeMethods.IsWindowVisible(hwnd))
                {
                    MarkSeenVisible(hwnd);
                    NativeMethods.ShowWindowAsync(hwnd, NativeMethods.SW_HIDE);
                }
                return;
            }

            _seen.Add(key);
            if (_seen.Count > 400) _seen.Clear();   // 句柄会被系统回收复用，不必无限留

            NativeRect original;
            if (!NativeMethods.GetWindowRect(hwnd, out original)) original = default(NativeRect);
            bool originalUsable = IsUsableWindowRect(original);
            NativeRect workArea = GetWorkArea(hwnd);

            App.Diag(string.Format(
                "发现资源管理器窗口: hwnd={0} 标题=[{1}] 可见={2} 位置=({3},{4},{5},{6}) 可还原={7}",
                hwnd, NativeMethods.GetWindowTitle(hwnd), NativeMethods.IsWindowVisible(hwnd),
                original.Left, original.Top, original.Width, original.Height, originalUsable));

            // 窗口一建出来就先藏起来：等它自己露脸再去关，中间会看到一下资源管理器。
            // 创建阶段文档还没建好，读不出目录，交给 ProcessPending 反复重试。
            // 挪到屏幕外：ShowWindow 之后再藏，Explorer 还会自己再显示一次；
            // 位置挪走了，就算它再显示也只是一个屏幕外的窗口。
            MoveOffscreen(hwnd);

            bool visible = NativeMethods.IsWindowVisible(hwnd);
            var pending = new Pending
            {
                Hwnd = hwnd,
                Attempts = MaxAttempts,
                SawVisible = visible,
                Hidden = visible && NativeMethods.ShowWindowAsync(hwnd, NativeMethods.SW_HIDE),
                OriginalRect = original,
                OriginalRectUsable = originalUsable,
                WorkArea = workArea
            };

            _pending.Add(pending);

            // 建窗口时文档通常已经有了（/select 这类），能立刻处理就立刻处理
            ProcessPending(true);
        }

        private static bool IsFolderWindow(IntPtr hwnd)
        {
            string cls = NativeMethods.GetClassName(hwnd);
            if (cls != "CabinetWClass" && cls != "ExploreWClass") return false;

            // 只要顶层窗口（子窗口里也有同名类的边角控件）
            return NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT) == hwnd;
        }

        /// <summary>把"这个窗口确实露过脸"记到待处理项上，超时后才知道要不要放出来。</summary>
        private void MarkSeenVisible(IntPtr hwnd)
        {
            foreach (Pending item in _pending)
            {
                if (item.Hwnd != hwnd) continue;
                item.SawVisible = true;
                item.Hidden = true;
                return;
            }
        }

        #endregion

        #region 处理

        private void ProcessPending(bool forceProbe = false)
        {
            if (_pending.Count == 0) return;

            var snapshot = _pending.ToArray();

            // 藏窗口是"每次都要做、而且必须快"的活；读目录要建 COM、开销大得多。
            // 两者分开：藏窗口每轮都做，读目录每 4 轮做一次，免得读的时候窗口一直亮着。
            _tick++;
            bool probe = forceProbe || (_tick % 4) == 0;

            foreach (Pending item in snapshot)
            {
                if (!NativeMethods.IsWindow(item.Hwnd))
                {
                    _pending.Remove(item);
                    continue;
                }

                // 系统在窗口创建后还会自己 ShowWindow 一次，我们隔一会儿就再藏一遍，
                // 否则那一下会露出半个资源管理器。
                if (NativeMethods.IsWindowVisible(item.Hwnd))
                {
                    item.SawVisible = true;
                    NativeMethods.ShowWindowAsync(item.Hwnd, NativeMethods.SW_HIDE);
                    item.Hidden = true;
                }

            }

            if (!probe) return;

            foreach (Pending item in snapshot)
            {
                if (!NativeMethods.IsWindow(item.Hwnd) || !_pending.Contains(item)) continue;

                ShellWindowProbe.WindowInfo info;
                if (ShellWindowProbe.TryRead(item.Hwnd, out info))
                {
                    string folder = ResolveFolder(info);
                    string target;
                    Disposition disposition = Decide(folder, out target);

                    // 判定结论用 Note 常驻记录：用户反馈"没接管"时，这是唯一能看出
                    // 到底是没看见窗口、还是看见了但判定为不接管。
                    App.Note(string.Format(
                        "接管判定: hwnd={0} 标题=[{1}] folder=[{2}] 结论={3} 目标=[{4}] 选中={5}",
                        item.Hwnd, NativeMethods.GetWindowTitle(item.Hwnd),
                        folder, disposition, target, info.SelectedNames.Count));

                    if (disposition == Disposition.TakeOver)
                    {
                        _pending.Remove(item);
                        Complete(item, target, info.SelectedNames);
                        continue;
                    }

                    if (disposition == Disposition.Release)
                    {
                        // 回收站、控制面板这类我们显示不了的虚拟位置：原样还回去，
                        // 并且记下来别再碰（否则它后面再显示时又会被我们藏掉）
                        _released.Add(item.Hwnd.ToInt64());
                        Restore(item);
                        _pending.Remove(item);
                        continue;
                    }

                    item.Attempts--;
                }
                else
                {
                    item.Attempts--;
                }

                if (item.Attempts <= 0)
                {
                    App.Note("资源管理器窗口读不出目录，放弃接管: " + item.Hwnd);
                    _released.Add(item.Hwnd.ToInt64());
                    Restore(item);
                    _pending.Remove(item);
                }
            }
        }

        private void Complete(Pending item, string folder, List<string> selected)
        {
            if (!item.Hidden && NativeMethods.IsWindow(item.Hwnd))
            {
                NativeMethods.ShowWindowAsync(item.Hwnd, NativeMethods.SW_HIDE);
            }

            var names = selected ?? new List<string>();
            bool handled = false;

            try
            {
                Action<string, List<string>> handler = TakenOver;
                Dispatcher dispatcher = Application.Current == null ? null : Application.Current.Dispatcher;

                if (handler != null && dispatcher != null)
                {
                    // 开标签、选中都在界面线程做，这里只负责把系统窗口处理掉
                    dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { handler(folder, names); }
                        catch (Exception ex) { App.Diag("接管回调出错: " + ex.Message); }
                    }));
                    handled = true;
                }
            }
            catch (Exception ex)
            {
                App.Diag("接管资源管理器窗口时出错: " + ex.Message);
            }

            if (!handled)
            {
                Restore(item);
                return;
            }

            // 关之前把位置挪回原处：Explorer 会记住窗口摆放，留着 -32000 会
            // 影响用户以后自己打开的窗口。原位置本身不可用时就放到屏幕中央。
            if (item.OriginalRectUsable) RestorePosition(item);
            else PlaceInWorkArea(item);

            // 交给 NanoExplorer 之后再把系统窗口关掉：先关后开会有一瞬间“什么都没有”
            if (NativeMethods.IsWindow(item.Hwnd))
            {
                NativeMethods.PostMessage(item.Hwnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            }

            App.Note("接管资源管理器窗口: " + folder +
                     (names.Count == 0 ? "" : " 选中=" + string.Join(",", names.ToArray())));
        }

        /// <summary>把窗口挪回原来的位置（此时它还是藏着的，不会闪）。</summary>
        private static void RestorePosition(Pending item)
        {
            if (!NativeMethods.IsWindow(item.Hwnd)) return;

            try
            {
                NativeMethods.SetWindowPos(item.Hwnd, IntPtr.Zero,
                    item.OriginalRect.Left, item.OriginalRect.Top, 0, 0,
                    SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            }
            catch (Exception) { }
        }

        /// <summary>把窗口挪到屏幕外（不动大小、不改层级、不激活）。</summary>
        private static void MoveOffscreen(IntPtr hwnd)
        {
            try
            {
                NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, -32000, -32000, 0, 0,
                    SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            }
            catch (Exception) { }
        }

        private static void Restore(Pending item)
        {
            if (!NativeMethods.IsWindow(item.Hwnd)) return;

            if (item.OriginalRectUsable)
            {
                RestorePosition(item);
            }
            else
            {
                // 原位置是屏幕外占位坐标（-32000）：不能照搬，否则窗口“显示”了却还在屏幕外。
                PlaceInWorkArea(item);
                App.Note("窗口原位置在屏幕外，已放回可见区域: " + item.Hwnd);
            }

            if (!item.Hidden) return;
            if (!item.SawVisible) return;      // 本来就是藏着建的窗口，不要替它露脸

            NativeMethods.ShowWindow(item.Hwnd, NativeMethods.SW_SHOW);
        }

        /// <summary>
        /// 建窗时记下的位置是否可信：Explorer 新建窗口经常先放在 (-32000,-32000) 占位，
        /// 尺寸也可能是 0；这种坐标拿去 SetWindowPos 只会把窗口继续留在屏幕外。
        /// </summary>
        private static bool IsUsableWindowRect(NativeRect rect)
        {
            if (rect.Width < 80 || rect.Height < 80) return false;
            if (rect.Left <= -30000 || rect.Top <= -30000) return false;
            if (rect.Right <= -30000 || rect.Bottom <= -30000) return false;
            return true;
        }

        /// <summary>取窗口所在显示器的工作区（挪出屏幕前调用，否则只会问到主屏）。</summary>
        private static NativeRect GetWorkArea(IntPtr hwnd)
        {
            try
            {
                const uint MonitorDefaultToPrimary = 1;
                IntPtr monitor = NativeMethods.MonitorFromWindow(hwnd, MonitorDefaultToPrimary);
                if (monitor != IntPtr.Zero)
                {
                    var info = new MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf(typeof(MonitorInfo)) };
                    if (NativeMethods.GetMonitorInfo(monitor, ref info))
                    {
                        if (info.Work.Width > 0 && info.Work.Height > 0) return info.Work;
                        if (info.Monitor.Width > 0 && info.Monitor.Height > 0) return info.Monitor;
                    }
                }
            }
            catch (Exception) { }

            return new NativeRect { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
        }

        /// <summary>
        /// 原位置不可用时，把窗口按自身大小居中放到记录的工作区里。
        /// 控制面板 / 回收站这类还回系统的窗口走 Release 分支时靠它保证真的看得见。
        /// </summary>
        private static void PlaceInWorkArea(Pending item)
        {
            try
            {
                NativeRect rect;
                if (!NativeMethods.GetWindowRect(item.Hwnd, out rect)) return;
                if (rect.Width <= 0 || rect.Height <= 0) return;

                NativeRect work = item.WorkArea;
                if (work.Width <= 0 || work.Height <= 0)
                    work = new NativeRect { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };

                int x = work.Left + Math.Max(0, (work.Width - rect.Width) / 2);
                int y = work.Top + Math.Max(0, (work.Height - rect.Height) / 2);

                NativeMethods.SetWindowPos(item.Hwnd, IntPtr.Zero, x, y, 0, 0,
                    SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 目录优先取 Shell 给的路径；读不到就从 LocationURL 反推（file:///C:/Windows）。
        /// </summary>
        private static string ResolveFolder(ShellWindowProbe.WindowInfo info)
        {
            if (!string.IsNullOrEmpty(info.Folder)) return info.Folder;

            string url = info.Url;
            if (string.IsNullOrEmpty(url)) return null;
            if (!url.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return null;

            try
            {
                string path = new Uri(url).LocalPath;
                return string.IsNullOrEmpty(path) ? null : path.TrimEnd('\\');
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// 判断这个窗口显示的位置，我们能不能在自己的窗口里打开。
        ///
        /// 三类：
        ///   1. 真实目录 —— 直接接管。
        ///   2. 压缩包等 shell 容器 —— 资源管理器把它当文件夹打开，
        ///      路径是那个文件本身；我们同样能按命名空间浏览，接管。
        ///   3. 虚拟位置 —— "此电脑"和"快速访问"映射到我们有的视图/目录，
        ///      其余（回收站、控制面板…）还给系统。
        /// </summary>
        private static Disposition Decide(string folder, out string target)
        {
            target = folder;
            if (string.IsNullOrEmpty(folder)) return Disposition.Wait;

            if (folder.StartsWith("::", StringComparison.Ordinal) ||
                folder.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            {
                if (NavTreeBuilder.IsThisPcPath(folder))
                {
                    target = NavTreeBuilder.ThisPcPath;
                    return Disposition.TakeOver;
                }

                // Win+E 在默认设置下开的是"快速访问"（Win11 叫"主文件夹"）。
                // 我们这边没有对应的聚合视图，退到用户主目录 —— 就地接管，
                // 总比把窗口丢回资源管理器、让用户以为接管失效要好。
                if (IsQuickAccessPath(folder))
                {
                    string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    if (!string.IsNullOrEmpty(home) && Directory.Exists(home))
                    {
                        target = home;
                        return Disposition.TakeOver;
                    }
                }

                return Disposition.Release;
            }

            try
            {
                if (Directory.Exists(folder))
                {
                    target = folder;
                    return Disposition.TakeOver;
                }
            }
            catch (Exception) { }

            // 文件系统里的"文件"却作为文件夹窗口打开了 —— 只可能是 zip/cab
            // 这类注册了命名空间扩展的容器，它们的内容我们能当目录浏览。
            if (ShellPathInfo.IsContainerFile(folder))
            {
                target = folder;
                return Disposition.TakeOver;
            }

            return Disposition.Wait;
        }

        /// <summary>快速访问（Win10）/ 主文件夹（Win11）的 CLSID。</summary>
        private static bool IsQuickAccessPath(string folder)
        {
            const string quickAccess = "::{679F85CB-0220-4080-B29B-5540CC05AAB6}";
            const string homeFolder = "::{F874310E-B6B7-47DC-BC84-B9E6B38C2A11}";

            StringComparison ignoreCase = StringComparison.OrdinalIgnoreCase;
            string value = folder.Trim();

            return value.StartsWith(quickAccess, ignoreCase) ||
                   value.StartsWith(homeFolder, ignoreCase) ||
                   string.Equals(value, "shell:" + quickAccess, ignoreCase) ||
                   string.Equals(value, "shell:" + homeFolder, ignoreCase);
        }

        #endregion
    }
}
