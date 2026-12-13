using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace NanoExplorer.Services
{
    /// <summary>
    /// 诊断用途：把窗口所在屏幕区域抓成 PNG，用于自动化验证界面渲染情况。
    /// 仅在诊断模式下调用，正常运行不参与任何流程。
    /// </summary>
    public static class ScreenCapture
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(
            IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private static readonly IntPtr HWND_TOP = IntPtr.Zero;

        public static bool BringToFront(Window window)
        {
            IntPtr handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return false;

            SetWindowPos(handle, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            return SetForegroundWindow(handle);
        }

        public static string CaptureWindowToFile(Window window, string filePath)
        {
            IntPtr handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return "窗口句柄无效";

            // 屏幕区域拷贝会被其他窗口遮挡，抓图前先把目标窗口提到最前。
            BringToFront(window);
            System.Threading.Thread.Sleep(150);

            RECT rect;
            if (!GetWindowRect(handle, out rect)) return "无法获取窗口矩形";

            int width = rect.Right - rect.Left;
            int height = rect.Bottom - rect.Top;
            if (width <= 0 || height <= 0) return "窗口尺寸无效";

            try
            {
                using (var bitmap = new Bitmap(width, height))
                {
                    using (Graphics graphics = Graphics.FromImage(bitmap))
                    {
                        graphics.CopyFromScreen(
                            rect.Left, rect.Top, 0, 0,
                            new System.Drawing.Size(width, height),
                            CopyPixelOperation.SourceCopy);
                    }
                    bitmap.Save(filePath, ImageFormat.Png);
                }
                return "OK " + width + "x" + height;
            }
            catch (Exception ex)
            {
                return "失败: " + ex.Message;
            }
        }
    }
}
