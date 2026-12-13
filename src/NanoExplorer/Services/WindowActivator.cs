using System;
using System.Windows;
using System.Windows.Interop;
using NanoExplorer.Interop;

namespace NanoExplorer.Services
{
    /// <summary>
    /// 把窗口可靠地抢到前台并拿到键盘焦点。
    ///
    /// 背景：双击文件夹时 Shell 会启动一个新的 NanoExplorer 进程，它把路径经
    /// 命名管道转给已运行的实例后自己退出。此时已运行实例并不是前台进程，
    /// 也没有收到用户输入，Windows 的前台锁定（Foreground Lock）会拒绝它的
    /// SetForegroundWindow —— 表现就是"任务栏闪一下，但焦点还在原来的程序"。
    ///
    /// 这里用一套广为验证的组合拳绕开限制：
    ///   1. 还原/显示窗口（含从托盘唤回、最小化还原）；
    ///   2. AttachThreadInput 把自己的输入队列临时挂到当前前台线程；
    ///   3. SetWindowPos 置顶再取消置顶，强制抬高 Z 序；
    ///   4. SetForegroundWindow + SetActiveWindow + SetFocus 真正抢焦点；
    ///   5. 分离输入队列；仍失败时模拟一次 Alt 解除锁定再试。
    /// 全程只短暂改变 Z 序和输入队列，不写任何注册表。
    /// </summary>
    public static class WindowActivator
    {
        /// <summary>把指定窗口强制带到前台；返回结束时它是否真的成为前台窗口。</summary>
        public static bool ForceActivate(Window window)
        {
            if (window == null) return false;

            IntPtr handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return false;

            return ForceActivate(handle, window);
        }

        /// <summary>只按 Win32 句柄激活（WPF 的 Show/Activate 由调用方在 UI 线程上完成）。</summary>
        public static bool ForceActivate(IntPtr handle, Window window = null)
        {
            if (handle == IntPtr.Zero) return false;

            try
            {
                // 1) 还原最小化 / 确保可见（托盘唤起时窗口是 Hidden，Show 在 UI 线程完成）
                if (NativeMethods.IsIconic(handle))
                    NativeMethods.ShowWindow(handle, NativeMethods.SW_RESTORE);
                else
                    NativeMethods.ShowWindow(handle, NativeMethods.SW_SHOW);

                // 2) 已经是前台就不折腾，避免无谓的置顶闪烁
                IntPtr before = NativeMethods.GetForegroundWindow();
                if (before == handle)
                {
                    if (window != null) window.Activate();
                    App.Diag("窗口激活: 本来就是前台 hwnd=" + handle.ToString("X"));
                    return true;
                }

                uint foregroundThread = NativeMethods.GetWindowThreadProcessId(before, IntPtr.Zero);
                uint thisThread = NativeMethods.GetCurrentThreadId();

                bool attached = false;
                if (foregroundThread != 0 && foregroundThread != thisThread)
                    attached = NativeMethods.AttachThreadInput(thisThread, foregroundThread, true);

                try
                {
                    // 3) 抬高 Z 序：临时置顶再取消，窗口会留在最上层附近
                    NativeMethods.SetWindowPos(handle, NativeMethods.HWND_TOPMOST,
                        0, 0, 0, 0,
                        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_SHOWWINDOW);
                    NativeMethods.SetWindowPos(handle, NativeMethods.HWND_NOTOPMOST,
                        0, 0, 0, 0,
                        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_SHOWWINDOW);

                    NativeMethods.BringWindowToTop(handle);
                    NativeMethods.SetForegroundWindow(handle);
                    NativeMethods.SetActiveWindow(handle);

                    if (window != null) window.Activate();
                }
                finally
                {
                    if (attached)
                        NativeMethods.AttachThreadInput(thisThread, foregroundThread, false);
                }

                bool ok = NativeMethods.GetForegroundWindow() == handle;

                // 4) 兜底：前台锁定仍没解开时，模拟一次 Alt 制造"用户输入"再抢
                if (!ok)
                {
                    App.Diag("窗口激活: 常规方式未成功，尝试 Alt 兜底");
                    SimulateAlt();
                    NativeMethods.BringWindowToTop(handle);
                    NativeMethods.SetForegroundWindow(handle);
                    if (window != null) window.Activate();
                    ok = NativeMethods.GetForegroundWindow() == handle;
                }

                App.Diag(string.Format(
                    "窗口激活: hwnd={0} 前台原={1} 前台现={2} 附加线程={3} 结果={4}",
                    handle.ToString("X"), before.ToString("X"),
                    NativeMethods.GetForegroundWindow().ToString("X"),
                    attached ? "是" : "否", ok ? "成功" : "失败"));

                return ok;
            }
            catch (Exception ex)
            {
                App.Diag("窗口激活异常: " + ex.Message);
                return false;
            }
        }

        /// <summary>快速按下并松开 Alt，解除 Windows 的前台锁定。</summary>
        private static void SimulateAlt()
        {
            const byte vkAlt = 0x12; // VK_MENU
            NativeMethods.keybd_event(vkAlt, 0, 0, UIntPtr.Zero);
            NativeMethods.keybd_event(vkAlt, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
        }
    }
}
