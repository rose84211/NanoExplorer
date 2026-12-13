using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using NanoExplorer.Interop;

namespace NanoExplorer.Services
{
    /// <summary>
    /// 让「打开 / 保存」对话框跟着当前的文件管理器窗口走。
    ///
    /// 场景：在某个程序里点了"打开"或"另存为"，对话框停在一个不相干的目录；
    /// 用户懒得在对话框里一层层点进去，于是切到 NanoExplorer（或资源管理器）
    /// 用自己熟悉的界面找到目录 —— 切回来时，对话框已经站在那个目录上了。
    ///
    /// 做法分三步，全部是公开 API，不需要往别人进程里注入任何东西：
    ///   ① 用 EVENT_SYSTEM_FOREGROUND 钩子盯住前台窗口的变化；
    ///   ② 前台是"文件对话框"就记住它；前台变成 NanoExplorer / 资源管理器时，
    ///      读出那个窗口正在显示的目录（NanoExplorer 直接给，资源管理器问 Shell 要）；
    ///   ③ 把目录塞进对话框的文件名输入框，再按一次"打开"——
    ///      对话框自己会把"一个已存在目录"解释成"跳到那里"，这是通用项对话框
    ///      内建的行为，不是我们模拟出来的。
    ///
    /// 为什么路径必须带尾部反斜杠：不带的话 "C:\某个已有目录" 在保存对话框里
    /// 会被当成"要保存的文件名"，按下去就直接保存了。带反斜杠语义明确是目录。
    ///
    /// 已知边界（写在这里，免得以后当成 bug 反复查）：
    ///   · 只认标准的 #32770 通用项对话框（系统所有"打开/保存"、Chrome/微信等
    ///     大多数程序的另存为都是它）。Office、Adobe 这类自绘的对话框不认。
    ///   · 对方程序以管理员权限运行时，普通权限的我们写不进去（UIPI 拦截）。
    ///   · 钩子是常驻的，所以本程序得在后台跑着（关窗留托盘时同样有效）。
    /// </summary>
    public sealed class FileDialogSync : IDisposable
    {
        /// <summary>对话框"打开/保存"按钮的命令 ID。</summary>
        private const int IdOk = 1;

        /// <summary>必须用字段接住：SetWinEventHook 只存函数指针，委托被回收就断线了。</summary>
        private readonly NativeMethods.WinEventProc _hookProc;

        private Thread _thread;
        private uint _threadId;
        private IntPtr _hook;
        private volatile bool _running;

        /// <summary>当前记着的那个文件对话框（已经让出前台，等用户切回来）。</summary>
        private IntPtr _dialog;

        /// <summary>上一次推给这个对话框的目录，用来防止同一个目录被反复推。</summary>
        private string _lastPushed;

        private long _pushedCount;

        public FileDialogSync()
        {
            _hookProc = OnForeground;
        }

        /// <summary>本程序主窗口句柄：前台变成它时，把它的当前目录推给对话框。</summary>
        public IntPtr LocalWindow { get; set; }

        /// <summary>取本程序当前目录（界面线程提供的委托，任何线程都能调）。</summary>
        public Func<string> LocalPathProvider { get; set; }

        public bool IsRunning
        {
            get { return _running; }
        }

        /// <summary>累计成功推送次数，设置界面和日志用。</summary>
        public long PushedCount
        {
            get { return Interlocked.Read(ref _pushedCount); }
        }

        /// <summary>当前记着的对话框（没有就是 Zero），排查时用。</summary>
        public IntPtr DialogWindow
        {
            get { return _dialog; }
        }

        #region 启动 / 停止

        public void Start()
        {
            if (_running) return;

            _running = true;
            _thread = new Thread(HookThread)
            {
                IsBackground = true,
                Name = "NanoExplorer.DialogSync"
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
                NativeMethods.PostThreadMessage(id, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
            }

            try
            {
                if (_thread != null) _thread.Join(1500);
            }
            catch (Exception) { }

            _thread = null;
            _threadId = 0;
            _dialog = IntPtr.Zero;
            _lastPushed = null;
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

                // 注意这里没有 WINEVENT_SKIPOWNPROCESS：本程序自己被激活时，
                // 同样要把当前目录推给对话框 —— 那才是最顺手的场景。
                _hook = NativeMethods.SetWinEventHook(
                    NativeMethods.EVENT_SYSTEM_FOREGROUND, NativeMethods.EVENT_SYSTEM_FOREGROUND,
                    IntPtr.Zero, _hookProc, 0, 0, NativeMethods.WINEVENT_OUTOFCONTEXT);

                if (_hook == IntPtr.Zero)
                {
                    App.Note("对话框跟随：SetWinEventHook 返回 0，功能不可用");
                    _running = false;
                    return;
                }

                App.Note("对话框跟随钩子已安装（线程=" + _threadId + "）");

                // 装钩子之前就已经开着的对话框收不到事件，启动时补一次
                IntPtr current = NativeMethods.GetForegroundWindow();
                if (IsFileDialog(current))
                {
                    _dialog = current;
                    App.Note("对话框跟随：启动时已有文件对话框 [" + NativeMethods.GetWindowTitle(current) + "]");
                }

                NativeMethods.MSG msg;
                while (_running && NativeMethods.GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
                {
                    NativeMethods.TranslateMessage(ref msg);
                    NativeMethods.DispatchMessage(ref msg);
                }
            }
            catch (Exception ex)
            {
                App.Note("对话框跟随线程异常: " + ex.Message);
            }
            finally
            {
                if (_hook != IntPtr.Zero)
                {
                    NativeMethods.UnhookWinEvent(_hook);
                    _hook = IntPtr.Zero;
                }

                try { NativeMethods.CoUninitialize(); }
                catch (Exception) { }
            }
        }

        private void OnForeground(
            IntPtr hook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint thread, uint time)
        {
            if (!_running || hwnd == IntPtr.Zero) return;

            try
            {
                // ① 前台换成了文件对话框：记住它，等用户从别处回来
                if (IsFileDialog(hwnd))
                {
                    if (_dialog != hwnd)
                    {
                        _dialog = hwnd;
                        _lastPushed = null;
                        App.Diag("对话框跟随：发现文件对话框 [" + NativeMethods.GetWindowTitle(hwnd) + "]");
                    }
                    return;
                }

                if (_dialog == IntPtr.Zero) return;

                // 对话框被关掉（或被程序自己换成一个新的）就不再跟
                if (!IsFileDialog(_dialog))
                {
                    _dialog = IntPtr.Zero;
                    _lastPushed = null;
                    return;
                }

                // ② 用户切到了某个能"提供目录"的窗口
                string source = ResolveSourceFolder(hwnd);
                if (string.IsNullOrEmpty(source)) return;

                // 同一个对话框、同一个目录只推一次：来回 Alt+Tab 不会重复按"打开"
                if (string.Equals(source, _lastPushed, StringComparison.OrdinalIgnoreCase)) return;

                // ③ 推过去
                if (PushFolder(_dialog, source))
                {
                    _lastPushed = source;
                    Interlocked.Increment(ref _pushedCount);
                }
            }
            catch (Exception ex)
            {
                // 这个回调在钩子线程上，异常抛出去会把线程带走
                App.Diag("对话框跟随出错: " + ex.Message);
            }
        }

        /// <summary>
        /// 这个前台窗口能提供目录吗？能就给出来，不能给 null。
        /// </summary>
        private string ResolveSourceFolder(IntPtr hwnd)
        {
            IntPtr root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);

            // ① 本程序：直接给当前标签的目录
            IntPtr local = LocalWindow;
            if (local != IntPtr.Zero && root == local)
            {
                Func<string> provider = LocalPathProvider;
                string path = provider == null ? null : provider();
                return IsRealFolder(path) ? path.TrimEnd('\\') : null;
            }

            // ② 系统资源管理器：问 Shell 要它正在显示的目录。
            //    刚激活时文档可能还没建好，给几次重试机会。
            string cls = NativeMethods.GetClassName(root);
            if (cls != "CabinetWClass" && cls != "ExploreWClass") return null;

            for (int attempt = 0; attempt < 3; attempt++)
            {
                ShellWindowProbe.WindowInfo info;
                if (ShellWindowProbe.TryRead(root, out info))
                {
                    string folder = !string.IsNullOrEmpty(info.Folder) ? info.Folder : FolderFromUrl(info.Url);
                    // "此电脑"、回收站这类虚拟位置对话框去不了，别硬推
                    return IsRealFolder(folder) ? folder.TrimEnd('\\') : null;
                }

                Thread.Sleep(60);
            }

            App.Diag("对话框跟随：读不出资源管理器窗口的目录 " + root);
            return null;
        }

        private static bool IsRealFolder(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (path.StartsWith("::", StringComparison.Ordinal)) return false;
            if (path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)) return false;

            try
            {
                return Directory.Exists(path);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string FolderFromUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            if (!url.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return null;

            try
            {
                return new Uri(url).LocalPath;
            }
            catch (Exception)
            {
                return null;
            }
        }

        #endregion

        #region 对话框识别与推送（公开，便于自检和外部调用）

        /// <summary>
        /// 是不是一个"打开/保存"对话框。
        /// 判据：#32770 顶层窗口 + 里面既有文件视图（DUIViewWndClassName，
        /// XP 风格是 SHELLDLL_DefView）、又有文件名下拉框（ComboBoxEx32）。
        /// 两个都要，才不会把普通的消息框、属性页当成对话框去塞路径。
        /// </summary>
        public static bool IsFileDialog(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            if (!NativeMethods.IsWindow(hwnd)) return false;
            if (NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT) != hwnd) return false;
            if (!NativeMethods.IsWindowVisible(hwnd)) return false;
            if (NativeMethods.GetClassName(hwnd) != "#32770") return false;

            var children = new List<IntPtr>();
            CollectDescendants(hwnd, children);

            bool hasView = false;
            bool hasNameBox = false;

            foreach (IntPtr child in children)
            {
                string cls = NativeMethods.GetClassName(child);
                if (cls == "DUIViewWndClassName" || cls == "SHELLDLL_DefView") hasView = true;
                else if (cls == "ComboBoxEx32") hasNameBox = true;

                if (hasView && hasNameBox) return true;
            }

            return false;
        }

        /// <summary>把对话框切到指定目录。成功返回 true。</summary>
        public static bool PushFolder(IntPtr dialog, string folder)
        {
            if (string.IsNullOrEmpty(folder)) return false;
            if (!IsFileDialog(dialog)) return false;

            string target = folder.TrimEnd('\\');
            if (!IsRealFolder(target)) return false;

            IntPtr edit = FindFileNameEdit(dialog);
            if (edit == IntPtr.Zero)
            {
                App.Note("对话框跟随：对话框里找不到文件名输入框 " + dialog);
                return false;
            }

            string current = NativeMethods.GetWindowTextCross(edit);
            if (current == null) current = string.Empty;
            current = current.Trim();

            // 已经站在这个目录上：不再按"打开"，否则打开对话框会直接确认
            if (string.Equals(current.TrimEnd('\\'), target, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // 用户可能已经敲了文件名：跳过去之后补回去（只补纯名字，带路径的不补）
            string restore = current;
            if (restore.Length > 0 &&
                (restore.IndexOf('\\') >= 0 || restore.IndexOf('/') >= 0 || restore.IndexOf(':') >= 0))
            {
                restore = null;
            }

            if (!NativeMethods.SetWindowTextCross(edit, target + "\\"))
            {
                App.Note("对话框跟随：写入路径失败（对方可能以管理员权限运行）");
                return false;
            }

            // 按"打开/保存"键。对话框发现文件名框里是一个已存在的目录，
            // 就会导航过去而不是确认 —— 这是我们依赖的唯一一处对话框内部行为。
            NativeMethods.PostMessage(dialog, NativeMethods.WM_COMMAND, new IntPtr(IdOk), IntPtr.Zero);

            App.Note("对话框跟随: " + target +
                     (current.Length == 0 ? string.Empty : "（原内容=[" + current + "]）"));

            if (restore != null) RestoreFileNameLater(edit, restore, target);
            return true;
        }

        /// <summary>读对话框文件名框里的内容（自检 / 日志用）。</summary>
        public static string ReadFileNameBox(IntPtr dialog)
        {
            IntPtr edit = FindFileNameEdit(dialog);
            return edit == IntPtr.Zero ? null : NativeMethods.GetWindowTextCross(edit);
        }

        /// <summary>
        /// 跳转完成后把用户原来的文件名补回去。
        ///
        /// 只在"输入框已经被清空"或"仍然是那个目录"时才写 —— 用户已经开始
        /// 敲新名字的话，绝不覆盖。延迟取 450ms：导航是异步的，太早写会被吞掉。
        /// </summary>
        private static void RestoreFileNameLater(IntPtr edit, string name, string folder)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    Thread.Sleep(450);
                    if (!NativeMethods.IsWindow(edit)) return;

                    string now = NativeMethods.GetWindowTextCross(edit);
                    if (now == null) return;

                    now = now.Trim();
                    if (now.Length > 0 &&
                        !string.Equals(now.TrimEnd('\\'), folder, StringComparison.OrdinalIgnoreCase))
                    {
                        return;   // 用户自己动了，别管
                    }

                    NativeMethods.SetWindowTextCross(edit, name);
                }
                catch (Exception) { }
            });
        }

        private static IntPtr FindFileNameEdit(IntPtr dialog)
        {
            var children = new List<IntPtr>();
            CollectDescendants(dialog, children);

            // 标准结构：文件名是一个 ComboBoxEx32，里面套着真正的 Edit
            foreach (IntPtr child in children)
            {
                if (NativeMethods.GetClassName(child) != "ComboBoxEx32") continue;

                var inside = new List<IntPtr>();
                CollectDescendants(child, inside);
                foreach (IntPtr edit in inside)
                {
                    if (NativeMethods.GetClassName(edit) != "Edit") continue;
                    if (!NativeMethods.IsWindowVisible(edit)) continue;
                    return edit;
                }
            }

            // 兜底：对话框里第一个看得见的 Edit
            foreach (IntPtr child in children)
            {
                if (NativeMethods.GetClassName(child) != "Edit") continue;
                if (!NativeMethods.IsWindowVisible(child)) continue;
                return child;
            }

            return IntPtr.Zero;
        }

        /// <summary>EnumChildWindows 会把所有子孙一次给全，不用自己递归。</summary>
        private static void CollectDescendants(IntPtr parent, List<IntPtr> into)
        {
            NativeMethods.EnumChildWindows(parent, delegate (IntPtr child, IntPtr param)
            {
                into.Add(child);
                return true;
            }, IntPtr.Zero);
        }

        #endregion
    }
}
