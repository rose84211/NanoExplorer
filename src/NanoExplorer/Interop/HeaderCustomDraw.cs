using System;
using System.Runtime.InteropServices;

namespace NanoExplorer.Interop
{
    /// <summary>
    /// 列标题的自绘拦截。
    ///
    /// 系统文件列表是经典 SysListView32（报表模式），它的列标题在暗色主题下
    /// 只换底色不换字色 —— 黑底黑字，基本看不清。comctl32 的列标题支持
    /// NM_CUSTOMDRAW，这里在 ITEMPREPAINT 阶段把文字颜色改成浅色即可。
    /// </summary>
    internal static class HeaderCustomDraw
    {
        public const int WM_NOTIFY = 0x004E;
        public const int NM_CUSTOMDRAW = -12;

        public const uint CDDS_PREPAINT = 0x00000001;
        public const uint CDDS_ITEMPREPAINT = 0x00010001;
        public const uint CDDS_POSTPAINT = 0x00000002;

        public const int CDRF_DODEFAULT = 0x00000000;
        public const int CDRF_NEWFONT = 0x00000002;
        public const int CDRF_NOTIFYITEMDRAW = 0x00000020;

        private static readonly System.Collections.Generic.HashSet<string> _stages =
            new System.Collections.Generic.HashSet<string>();

        private const int HDM_GETITEMW = 0x120B;
        private const int HDI_TEXT = 0x0002;

        [StructLayout(LayoutKind.Sequential)]
        public struct NMHDR
        {
            public IntPtr hwndFrom;
            public UIntPtr idFrom;
            public uint code;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct NMCUSTOMDRAW
        {
            public NMHDR hdr;
            public uint dwDrawStage;
            public IntPtr hdc;
            public NativeRect rc;
            public IntPtr dwItemSpec;
            public uint uItemState;
            public IntPtr lItemlParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HDITEM
        {
            public uint mask;
            public int cxy;
            public IntPtr pszText;
            public int cchTextMax;
            public int iImage;
            public IntPtr lParam;
            public int iOrder;
            public uint type;
            public IntPtr pvFilter;
            public uint state;
        }

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

        [DllImport("gdi32.dll")]
        private static extern int SetTextColor(IntPtr hdc, int color);

        [DllImport("gdi32.dll")]
        private static extern int SetBkMode(IntPtr hdc, int mode);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr obj);

        // 注意：FillRect 在 user32，不在 gdi32（写错会 EntryPointNotFoundException）
        [DllImport("user32.dll")]
        private static extern int FillRect(IntPtr hdc, ref NativeRect rc, IntPtr brush);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateSolidBrush(int color);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int DrawTextW(IntPtr hdc, string text, int count,
            ref NativeRect rc, uint format);

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

        private const int TRANSPARENT = 1;
        private const uint DT_LEFT = 0x0000;
        private const uint DT_VCENTER = 0x0004;
        private const uint DT_SINGLELINE = 0x0020;
        private const uint DT_END_ELLIPSIS = 0x8000;

        // 暗色下自己定的两个颜色：和列表底色/浅色文字保持一致
        public const int DarkBackground = 0x00252525;   // COLORREF = 0x00BBGGRR
        public const int DarkText = 0x00E8E8E8;

        // 表头 NM_CUSTOMDRAW 在鼠标划过列标题时逐帧触发，画刷缓存下来复用，
        // 避免每次 CreateSolidBrush/DeleteObject 反复创建销毁 GDI 对象。
        private static readonly System.Collections.Generic.Dictionary<int, IntPtr> _brushes =
            new System.Collections.Generic.Dictionary<int, IntPtr>();

        private static IntPtr GetBrush(int color)
        {
            IntPtr brush;
            if (!_brushes.TryGetValue(color, out brush))
            {
                brush = CreateSolidBrush(color);
                _brushes[color] = brush;
            }
            return brush;
        }

        /// <summary>
        /// 处理来自列标题的 NM_CUSTOMDRAW。返回 null 表示"没管，走默认"。
        /// 背景色 / 文字色由调用方按当前主题传入（暗色、护眼绿都需要接管，亮色交给默认绘制）。
        /// </summary>
        public static bool TryHandle(IntPtr lParam, int backgroundColor, int textColor,
            out IntPtr result, out bool handled)
        {
            result = IntPtr.Zero;
            handled = false;

            var hdr = (NMHDR)Marshal.PtrToStructure(lParam, typeof(NMHDR));
            if (hdr.code != unchecked((uint)NM_CUSTOMDRAW)) return false;

            string cls = NativeMethods.GetClassName(hdr.hwndFrom);
            if (cls != "SysHeader32") return false;

            var cd = (NMCUSTOMDRAW)Marshal.PtrToStructure(lParam, typeof(NMCUSTOMDRAW));

            string stageKey = "stage:" + cd.dwDrawStage;
            if (NanoExplorer.App.DiagnosticsEnabled && _stages.Add(stageKey))
                NanoExplorer.App.Note("表头自定义绘制 " + stageKey + " item=" + cd.dwItemSpec);

            if (cd.dwDrawStage == CDDS_PREPAINT)
            {
                // 先要一次逐项回调，否则 ITEMPREPAINT 根本不会来
                result = new IntPtr(CDRF_NOTIFYITEMDRAW);
                handled = true;
                return true;
            }

            if (cd.dwDrawStage != CDDS_ITEMPREPAINT) return false;

            int index = cd.dwItemSpec.ToInt32();
            string text = GetItemText(hdr.hwndFrom, index);

            // 用缓存画刷（见字段定义），不再逐帧建/销画刷。
            NativeRect rc = cd.rc;
            FillRect(cd.hdc, ref rc, GetBrush(backgroundColor));

            SetBkMode(cd.hdc, TRANSPARENT);
            SetTextColor(cd.hdc, textColor);

            var rect = cd.rc;
            rect.Left += 6;
            rect.Right -= 4;
            DrawTextW(cd.hdc, text ?? string.Empty, (text ?? string.Empty).Length, ref rect,
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);

            result = new IntPtr(CDRF_DODEFAULT);
            handled = true;
            return true;
        }

        private static string GetItemText(IntPtr header, int index)
        {
            IntPtr buffer = Marshal.AllocHGlobal(512 * 2);
            try
            {
                var item = new HDITEM
                {
                    mask = HDI_TEXT,
                    pszText = buffer,
                    cchTextMax = 512
                };

                IntPtr itemPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(HDITEM)));
                try
                {
                    Marshal.StructureToPtr(item, itemPtr, false);
                    IntPtr ok = SendMessage(header, HDM_GETITEMW, new IntPtr(index), itemPtr);
                    if (ok == IntPtr.Zero) return string.Empty;

                    var read = (HDITEM)Marshal.PtrToStructure(itemPtr, typeof(HDITEM));
                    return Marshal.PtrToStringUni(read.pszText) ?? string.Empty;
                }
                finally
                {
                    Marshal.FreeHGlobal(itemPtr);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }
}
