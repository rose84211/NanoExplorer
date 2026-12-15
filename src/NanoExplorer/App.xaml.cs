using System;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using NanoExplorer.Interop;
using NanoExplorer.Models;
using NanoExplorer.Services;

namespace NanoExplorer
{
    public partial class App : Application
    {
        private SingleInstanceBridge _bridge;
        private static bool _diagnosticsFromArgs;
        private static bool _uninstalling;
        private static bool? _loggingFromSettings;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

            CommandLineOptions options = CommandLineOptions.Parse(e.Args);
            _diagnosticsFromArgs = options.Diagnostics;

            // 日志默认关闭：只有配置里打开「记录运行日志」，或诊断模式（/diag、
            // NANOEXPLORER_DIAG=1）才写 app.log / error.log，避免安装目录里日志越积越大。
            // 配置在这里读一次，主流程直接复用；卸载分支不写日志（安装目录马上要清空）。
            AppSettings settings = null;
            if (options.Uninstall)
            {
                _loggingFromSettings = false;
            }
            else
            {
                settings = SettingsStore.Load();
                _loggingFromSettings = settings.ShouldLog;
            }

            LogInfo(string.Format(
                "启动 NanoExplorer {0} | 64位进程={1} | 管理员={2} | OS={3} | 参数=[{4}]",
                typeof(App).Assembly.GetName().Version,
                Environment.Is64BitProcess,
                IsElevatedProcess(),
                Environment.OSVersion.VersionString,
                string.Join(" ", e.Args ?? new string[0])));

            // 卸载：系统「设置 → 应用」的卸载项调用的就是 NanoExplorer.exe /uninstall。
            // 不走单实例转发，自己把其他实例结束掉后清理安装目录。
            if (options.Uninstall)
            {
                _uninstalling = true;
                int code = UninstallService.Run(options.Silent, options.KeepConfig);
                Shutdown(code);
                return;
            }

            // 0.9.14 起不再有搜索索引，顺手清掉老版本留下的缓存（全盘那份有几十 MB）。
            RemoveLegacyIndexCache();

            // 安装/卸载/还原这类命令行动作不启动界面，做完就退。
            if (options.IsCommandOnly)
            {
                RunMaintenanceCommand(options);
                return;
            }

            // 0.9.18 起不再提权：浏览文件只需要普通用户权限，之前那套"引导进程 →
            // 计划任务拉起管理员实例"是为全盘 USN 索引服务的，而那套索引 0.9.14 就删了。
            // 现在本进程就是唯一进程，启动只有一次 .NET/WPF 初始化。
            StartupClock.Mark("进入 OnStartup");

            // 单实例：第二个进程只负责把路径转发给已运行的窗口，然后自己退出。
            _bridge = new SingleInstanceBridge();
            if (!_bridge.TryAcquire())
            {
                string payload = string.IsNullOrEmpty(options.Path)
                    ? SingleInstanceBridge.ActivateCommand
                    : SingleInstanceBridge.OpenCommand + options.Path;

                bool sent = SingleInstanceBridge.TrySend(payload);
                StartupClock.Mark("转发给已有实例");
                LogInfo("转发请求给已运行实例: " + sent + " payload=" + payload);

                Shutdown(sent ? 0 : 1);
                return;
            }

            _bridge.RequestReceived += OnExternalRequest;
            _bridge.StartListening();

            StartupClock.Mark("单实例就绪");

            ThemeKind kind = ThemeManager.Parse(settings.Theme);

            // 进程取向先定下来，再建窗口：系统文件视图里的 DirectUI 控件
            // 是在创建时读这个取向的，晚设置的话列标题会保持浅色（黑字黑底看不清）。
            DarkModeThread.ApplyProcessWide(kind == ThemeKind.Dark);
            ThemeManager.Apply(kind);

            StartupClock.Mark("配置与主题就绪");

            var window = new MainWindow(settings, options);
            MainWindow = window;

            // Ctrl+C / Ctrl+V 的兜底：文件区是用来宾原生列表托管的，键盘消息由那个
            // 子窗口直接收走，WPF 这边根本看不到；而焦点一旦落在工具栏 / 侧栏 / 标签栏，
            // 按键又反过来只走 WPF 那条路。两头都接才不会"有时候没反应"。
            ComponentDispatcher.ThreadPreprocessMessage += OnThreadPreprocessMessage;

            StartupClock.Mark("主窗口已构造");

            window.Show();

            StartupClock.Mark("主窗口已显示（等待首帧 / 首个目录）");

            // 首帧之后还有一段"窗口出来了但点不动"的时间（读盘、问 Shell 要图标等）。
            // 这里起一个心跳探针量最长停顿，报"启动慢"时能直接看到是不是被它吃掉了。
            StartupClock.WatchStartupStalls(6);

            // 程序被移动过之后，注册表里的旧路径会失效，这里静默修好。
            if (!options.SafeMode)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (ShellIntegration.IsInstalled || ShellIntegration.HasBackup)
                    {
                        bool healthy = ShellIntegration.EnsureHealthy();
                        LogInfo("接管健康检查: " + ShellIntegration.GetStatus() + " healthy=" + healthy);
                    }
                }), DispatcherPriority.ApplicationIdle);
            }
        }

        /// <summary>
        /// 当前进程是否管理员权限。0.9.18 起程序不再自提权，这个值只写进日志，
        /// 用来区分"用户自己右键以管理员运行"和正常启动（排查拖放、虚拟化目录时有用）。
        /// </summary>
        private static bool IsElevatedProcess()
        {
            try
            {
                using (System.Security.Principal.WindowsIdentity identity =
                       System.Security.Principal.WindowsIdentity.GetCurrent())
                {
                    return new System.Security.Principal.WindowsPrincipal(identity)
                        .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 0.9.14 移除了全盘搜索，老版本在配置目录留下的索引缓存（全盘那份几十 MB）
        /// 已经没有用了，启动时顺手删掉。删不掉（被占用/无权限）就当作不存在。
        /// </summary>
        private static void RemoveLegacyIndexCache()
        {
            try
            {
                string dir = SettingsStore.ConfigDirectory;
                foreach (string name in new[] { "search-index-all.bin", "search-index-user.bin" })
                {
                    string path = Path.Combine(dir, name);
                    if (File.Exists(path)) File.Delete(path);
                }
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 线程级快捷键过滤：Ctrl+C / Ctrl+X / Ctrl+V / Ctrl+A。
        ///
        /// 放在这里而不是只放视图子类过程里，是因为按键到底落在哪个窗口取决于焦点：
        /// 焦点在文件区时消息被原生列表收走（视图子类能接），焦点在地址栏 / 侧栏 /
        /// 标签栏时只走 WPF（视图子类收不到）。两条路都在，用户按下去就一定有反应。
        /// </summary>
        private static void OnThreadPreprocessMessage(ref MSG msg, ref bool handled)
        {
            if (handled) return;
            if (msg.message != 0x0100 /* WM_KEYDOWN */) return;

            int key = (int)msg.wParam;
            bool clipboard = key == NativeMethods.VK_C || key == NativeMethods.VK_V ||
                             key == NativeMethods.VK_X;
            bool selectAll = key == NativeMethods.VK_A;
            bool quickSearch = key == NativeMethods.VK_G;
            if (!clipboard && !selectAll && !quickSearch) return;

            // 长按产生的自动重复不要连做（复制无所谓，粘贴会粘出好几份）
            if (((long)msg.lParam & 0x40000000L) != 0) return;

            // 必须有 Ctrl、且没有 Alt（AltGr = Ctrl+Alt，不能当快捷键）
            if ((NativeMethods.GetKeyState(NativeMethods.VK_CONTROL) & 0x8000) == 0) return;
            if ((NativeMethods.GetKeyState(NativeMethods.VK_MENU) & 0x8000) != 0) return;

            bool shift = (NativeMethods.GetKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0;

            Application app = Current;
            if (app == null) return;

            var window = app.MainWindow as NanoExplorer.MainWindow;
            if (window == null) return;

            try
            {
                // Ctrl+Shift+C = 复制当前目录路径（和资源管理器同款）。
                // 只有 C 有带 Shift 的变体；Ctrl+Shift+V / Ctrl+Shift+X 不存在，照旧走文件操作。
                if (shift && key == NativeMethods.VK_C)
                {
                    if (window.TryHandleCopyPath()) handled = true;
                }
                else if (!shift && quickSearch)
                {
                    // 面板是模态的，不能在消息泵回调里直接开（会在同一条消息里再起
                    // 一个消息循环）。交给 Dispatcher 下一拍，先把这条按键吃掉。
                    handled = true;
                    window.QueueQuickSearch();
                }
                else if (!shift && selectAll)
                {
                    if (window.TryHandleSelectAll()) handled = true;
                }
                else if (!shift && window.TryHandleClipboardShortcut(key))
                {
                    handled = true;
                }
            }
            catch (Exception ex)
            {
                // 这个回调跑在消息泵里，异常抛出去会直接把进程带走（不经过
                // DispatcherUnhandledException），所以这里必须自己兜住。
                Note("Ctrl+C/V/A 处理失败: " + ex.Message);
            }
        }

        /// <summary>被系统 Shell 调起时（双击文件夹交给已运行实例）执行。</summary>
        private void OnExternalRequest(string payload)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                NanoExplorer.MainWindow window = MainWindow as NanoExplorer.MainWindow;
                if (window != null) window.HandleExternalRequest(payload);
            }));
        }

        private void RunMaintenanceCommand(CommandLineOptions options)
        {
            string message;
            bool ok = true;

            // 文件夹 / 盘符 / 此电脑的打开方式（安装器、install.cmd 调用）
            if (options.Register || options.Unregister)
            {
                if (options.Unregister)
                {
                    ok = ShellIntegration.Uninstall(out message);
                    ShellIntegration.SetAutoStart(false);

                    // 顺手清掉老版本留下的计划任务（开机启动 + 提权通道），卸载后不留尾巴。
                    ShellIntegration.RemoveLegacyElevationTasks();
                }
                else
                {
                    ok = ShellIntegration.Install(out message);

                    // 从 ≤0.9.17 升级上来时，旧的两个计划任务还指着本程序：开机启动那个
                    // 会以管理员拉起、提权那个已经没人调用。这里（安装/卸载这种一次性路径）
                    // 顺手清掉；日常启动不做这件事，免得每次开机都多起一个 schtasks 进程。
                    ShellIntegration.RemoveLegacyElevationTasks();
                }

                LogInfo("命令行维护: " + message);

                if (!ok)
                {
                    MessageBox.Show(message, "NanoExplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                else if (DiagnosticsEnabled)
                {
                    LogInfo("命令行维护完成: " + message + " 当前状态=" + ShellIntegration.GetStatus());
                }
            }

            // 开机启动项（安装器、install.cmd 调用）。
            // 0.9.37 起可以和 /register 写在同一条命令行里（/register /autostart），
            // 安装器只需要起一个隐藏子进程，不再连着起两个。
            if (options.AutoStart || options.AutoStartOff)
            {
                bool enable = options.AutoStart;
                bool autoOk = ShellIntegration.SetAutoStart(enable);
                string autoMessage = enable ? "已写入开机启动项" : "已移除开机启动项";

                LogInfo("命令行维护: " + autoMessage + " 结果=" + autoOk);
                if (!autoOk)
                {
                    ok = false;
                    MessageBox.Show(autoMessage + "失败（可以直接在程序里用 ⚙ 菜单重试）",
                        "NanoExplorer", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }

            Shutdown(ok ? 0 : 1);
        }

        private void OnProcessExit(object sender, EventArgs e)
        {
            LogInfo("[app] ProcessExit 触发");
            if (_bridge != null)
            {
                _bridge.Dispose();
                _bridge = null;
            }
        }

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            LogError(e.Exception);
            e.Handled = true;

            string detail = e.Exception == null ? string.Empty : e.Exception.Message;
            MessageBox.Show(
                LoggingEnabled
                    ? "发生了未预期的问题，已记录到日志：\n" + SettingsStore.ConfigDirectory +
                      "\n\n软件会尝试继续运行。\n\n" + detail
                    : "发生了未预期的问题：\n" + detail +
                      "\n\n软件会尝试继续运行。\n\n" +
                      "可在右上角 ⚙ 菜单里打开「记录运行日志」，\n" +
                      "之后出问题的详情会写进配置目录的 error.log，方便反馈排查。",
                "NanoExplorer",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }

        private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            LogError(e.ExceptionObject as Exception);
        }

        /// <summary>诊断模式（环境变量 NANOEXPLORER_DIAG=1 或 /diag），仅用于自动化验证。</summary>
        public static bool DiagnosticsEnabled
        {
            get
            {
                return _diagnosticsFromArgs ||
                       Environment.GetEnvironmentVariable("NANOEXPLORER_DIAG") == "1";
            }
        }

        /// <summary>
        /// 是否把运行日志（app.log / error.log）写进配置目录。
        /// 唯一持久开关是设置里的「记录运行日志」，缺省关闭；
        /// 诊断模式（/diag 或 NANOEXPLORER_DIAG=1）强制打开，自动化验证不受影响。
        /// </summary>
        public static bool LoggingEnabled
        {
            get
            {
                if (DiagnosticsEnabled) return true;
                if (_loggingFromSettings == null)
                {
                    try { _loggingFromSettings = SettingsStore.Load().ShouldLog; }
                    catch (Exception) { _loggingFromSettings = false; }
                }
                return _loggingFromSettings.Value;
            }
        }

        /// <summary>设置菜单里切换「记录运行日志」时同步，立即生效。</summary>
        public static void SetLoggingEnabled(bool enabled)
        {
            _loggingFromSettings = enabled;
        }

        public static void Diag(string message)
        {
            if (DiagnosticsEnabled) LogInfo(message);
        }

        /// <summary>
        /// 关键事件（导航失败、启动打点这类"用户会报 bug、但诊断模式抓不到"的情况），
        /// 和普通日志一样受「记录运行日志」开关控制；关着时不写文件。
        /// </summary>
        public static void Note(string message)
        {
            LogInfo(message);
        }

        private const long AppLogMaxBytes = 1024 * 1024;      // app.log 上限 1 MB
        private const long ErrorLogMaxBytes = 512 * 1024;     // error.log 上限 512 KB

        private static void LogError(Exception ex)
        {
            if (ex == null || _uninstalling || !LoggingEnabled) return;

            try
            {
                string path = Path.Combine(SettingsStore.ConfigDirectory, "error.log");
                AppendCapped(path,
                    "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + ex + Environment.NewLine + Environment.NewLine,
                    ErrorLogMaxBytes);
            }
            catch (Exception) { }
        }

        private static void LogInfo(string message)
        {
            // 卸载已经/正在清空安装目录，别再把 app.log 写回去
            if (_uninstalling) return;
            if (!LoggingEnabled) return;
            try
            {
                string path = Path.Combine(SettingsStore.ConfigDirectory, "app.log");
                AppendCapped(path,
                    "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + message + Environment.NewLine,
                    AppLogMaxBytes);
            }
            catch (Exception) { }
        }

        /// <summary>追加一行日志；文件超过上限就清空重来，开着日志也不会无限长大。</summary>
        private static void AppendCapped(string path, string text, long maxBytes)
        {
            try
            {
                var info = new FileInfo(path);
                if (info.Exists && info.Length + System.Text.Encoding.UTF8.GetByteCount(text) > maxBytes)
                    File.Delete(path);
            }
            catch (Exception) { }

            File.AppendAllText(path, text);
        }
    }
}
