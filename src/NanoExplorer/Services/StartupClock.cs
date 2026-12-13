using System;
using System.Diagnostics;
using System.Windows.Threading;

namespace NanoExplorer.Services
{
    /// <summary>
    /// 启动耗时打点。
    ///
    /// 0.9.18 起是单进程启动，"点一下到看见窗口"只有一次 .NET/WPF 初始化；
    /// 而 0.9.13–0.9.17 是"普通权限引导进程 → 计划任务拉起管理员实例"的双进程形态，
    /// 那段时间里有两段完整的初始化。给每个阶段记一条毫秒数，
    /// 报"启动慢"时直接看 app.log 里这几行。
    ///
    /// 打点只写几行日志，成本约 1ms/次，开机路径上可以常驻。
    /// </summary>
    internal static class StartupClock
    {
        private static readonly Stopwatch Watch = Stopwatch.StartNew();

        /// <summary>本类第一次被用到时，进程其实已经跑了一小段（.NET/WPF 初始化），把这部分补进去。</summary>
        private static readonly long ProcessOffsetMs = MeasureProcessOffset();

        private static long MeasureProcessOffset()
        {
            try
            {
                DateTime started = Process.GetCurrentProcess().StartTime;
                long ms = (long)(DateTime.Now - started).TotalMilliseconds;
                return ms > 0 && ms < 60000 ? ms : 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>从进程创建算起已经过去多少毫秒。</summary>
        public static long ElapsedMs
        {
            get { return ProcessOffsetMs + Watch.ElapsedMilliseconds; }
        }

        public static void Mark(string stage)
        {
            App.Note("启动耗时 " + stage + " = " + ElapsedMs + "ms");
        }

        private static bool _stallWatcherRunning;

        /// <summary>
        /// 启动期"界面卡顿"探针。
        ///
        /// 前面几个打点只说明"程序自己算到哪一步了"。还有一种更常见的慢法：
        /// 窗口已经出来了，但 UI 线程又被别的事占住（读盘符、问 Shell 要网络图标、
        /// 枚举目录），用户看到的仍然是"卡着不动"，照样算进"启动慢"。
        /// 这里用 15ms 心跳量出这段时间里最长的一次停顿，报慢时能和别的打点对上。
        /// </summary>
        public static void WatchStartupStalls(int seconds)
        {
            if (_stallWatcherRunning) return;
            _stallWatcherRunning = true;

            Stopwatch own = Stopwatch.StartNew();
            long last = 0;
            long worstGap = 0;
            long worstAt = 0;
            long deadline = Math.Max(1, seconds) * 1000L;

            var timer = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromMilliseconds(15)
            };

            timer.Tick += (s, e) =>
            {
                long now = own.ElapsedMilliseconds;
                long gap = now - last;
                last = now;

                // 第一拍会把"首帧渲染"这段算进来，正是我们想量的东西
                if (gap > worstGap)
                {
                    worstGap = gap;
                    worstAt = now;
                }

                if (now < deadline) return;

                timer.Stop();

                // 减掉 15ms 心跳本身的基线
                long stall = Math.Max(0, worstGap - 15);
                App.Note(string.Format("启动期界面最长停顿: {0}ms（第 {1}ms 处；超过 200ms 说明有同步 I/O 占着 UI 线程）",
                    stall, worstAt));
            };

            timer.Start();
        }
    }
}
