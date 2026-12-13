using System;
using System.Windows;
using System.Windows.Interop;

namespace NanoExplorer.Services
{
    /// <summary>
    /// 以代码方式控制本程序窗口的 WPF 渲染模式，取代全局注册表
    /// HKCU\Software\Microsoft\Avalon.Graphics\DisableHWAcceleration。
    /// 好处：跨机器开箱即用，只作用于本程序，不污染其它 WPF 程序。
    ///
    /// 背景：部分显卡/驱动上 WPF 硬件加速渲染失败时，自绘界面（标签栏、
    /// 导航树、工具栏、地址栏、状态栏）不会被绘制，只剩内嵌的原生文件视图，
    /// 表现为"界面显示不全"。软件渲染可规避该兼容问题，对文件管理器这类
    /// 界面的性能影响可忽略。
    /// </summary>
    public static class RenderModeHelper
    {
        public const string Software = "software";
        public const string Hardware = "hardware";

        /// <summary>把配置值翻译成 WPF 枚举。null / 未知值一律按软件渲染处理。</summary>
        public static System.Windows.Interop.RenderMode Resolve(string configured)
        {
            if (string.Equals(configured, Hardware, StringComparison.OrdinalIgnoreCase))
                return System.Windows.Interop.RenderMode.Default;
            return System.Windows.Interop.RenderMode.SoftwareOnly;
        }

        /// <summary>
        /// 在 SourceInitialized（HWND 已建、首帧未渲染）时应用。返回是否成功。
        /// </summary>
        public static bool Apply(Window window, string configured)
        {
            if (window == null) return false;

            try
            {
                HwndSource source = PresentationSource.FromVisual(window) as HwndSource;
                HwndTarget target = source == null ? null : source.CompositionTarget as HwndTarget;
                if (target == null)
                {
                    App.Note("渲染模式：拿不到 HwndTarget，跳过设置");
                    return false;
                }

                var mode = Resolve(configured);
                target.RenderMode = mode;
                App.Diag("渲染模式=" + mode + " 配置值=" + (configured ?? "<未设置>"));
                return true;
            }
            catch (Exception ex)
            {
                // 设置失败不能阻断窗口显示，记一笔即可。
                App.Note("设置渲染模式失败: " + ex.Message);
                return false;
            }
        }
    }
}
