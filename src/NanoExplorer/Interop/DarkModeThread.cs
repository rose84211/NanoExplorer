using System;

namespace NanoExplorer.Interop
{
    /// <summary>
    /// 进程级的明暗取向（uxtheme 未文档化接口）。
    ///
    /// 必须在**创建任何窗口之前**调用：系统文件视图里的 DirectUI 控件在构造时
    /// 会读一次进程取向来决定配色，事后改取向不会让已经建好的控件换色。
    /// 这也是为什么单靠 SetWindowTheme 只能把列表背景刷黑、列标题的字还是黑的。
    /// </summary>
    public static class DarkModeThread
    {
        public static bool IsDark { get; private set; }

        /// <summary>0 = 默认，1 = 允许暗色，2 = 强制暗色。</summary>
        public static void ApplyProcessWide(bool dark)
        {
            IsDark = dark;

            try
            {
                NativeMethods.SetPreferredAppMode(dark ? 2 : 1);
                NativeMethods.FlushMenuThemes();
            }
            catch (Exception)
            {
                // 老系统（Win10 1809 之前）没有这些导出，忽略即可。
            }
        }
    }
}
