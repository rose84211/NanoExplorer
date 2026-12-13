using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NanoExplorer.Interop;

namespace NanoExplorer.Services
{
    /// <summary>
    /// 系统图标与类型名。按扩展名缓存，所以一个列表里几百条结果也只会真正
    /// 调用 SHGetFileInfo 十几次——这是结果列表能"秒出"的另一半原因。
    /// </summary>
    public static class ShellIconProvider
    {
        private static readonly object Sync = new object();
        private static readonly System.Collections.Generic.Dictionary<string, ImageSource> SmallCache =
            new System.Collections.Generic.Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);
        private static readonly System.Collections.Generic.Dictionary<string, ImageSource> LargeCache =
            new System.Collections.Generic.Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);
        private static readonly System.Collections.Generic.Dictionary<string, string> TypeCache =
            new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly System.Collections.Generic.Dictionary<string, ImageSource> PathCache =
            new System.Collections.Generic.Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);
        // PathCache 按完整路径缓存，收藏/虚拟目录多了会缓慢增长且每项是一份位图。
        // 设上限，超了整表清空重建（图标再取一次很便宜，远比无限占用内存好）。
        private const int PathCacheLimit = 320;

        public static ImageSource GetSmallIcon(string path, bool isDirectory)
        {
            return GetIcon(path, isDirectory, true);
        }

        public static ImageSource GetLargeIcon(string path, bool isDirectory)
        {
            return GetIcon(path, isDirectory, false);
        }

        /// <summary>
        /// 通用文件夹图标。目录树里成百上千个子目录图标完全一样，
        /// 逐个去问 Shell 会让展开一个目录花掉好几秒。
        /// </summary>
        public static ImageSource GetFolderIcon(int size)
        {
            return GetIcon("folder", true, size <= 20);
        }

        /// <summary>
        /// 按“真实路径”取图标：驱动器、已知文件夹（桌面/下载/文档…）、
        /// 虚拟位置（此电脑、网络、控制面板）都从 Shell 条目上取原生图标。
        /// </summary>
        public static ImageSource GetPathIcon(string path, int size)
        {
            if (string.IsNullOrEmpty(path)) return null;

            // 外面传的是「显示尺寸（DIP）」，真正向 Shell 要的是「设备像素」：
            // 125% 缩放下 16 DIP 占 20 个像素，拿 16px 的图去铺就会被拉伸发虚。
            int pixels = PixelsForDips(size);
            string key = "p:" + path + "@" + pixels;

            lock (Sync)
            {
                ImageSource cached;
                if (PathCache.TryGetValue(key, out cached)) return cached;
            }

            ImageSource image = CreatePathIcon(path, pixels);

            lock (Sync)
            {
                if (PathCache.Count >= PathCacheLimit) PathCache.Clear();
                PathCache[key] = image;
            }

            return image;
        }

        /// <summary>
        /// 把「显示尺寸（DIP）」换算成实际需要的设备像素。
        ///
        /// Shell 图标不是矢量，是 ICO 里 16/20/24/32/48/256 几个固定位图档，小图标档
        /// 只有 16px。本程序是系统 DPI 感知的（manifest dpiAware=true），150% 缩放下
        /// 16 DIP 要占 24 个设备像素；若只拿 16px 的图，WPF 就会拉伸，边缘发虚。
        /// 所以按当前 DPI 直接问 Shell 要那么大的图，显示时是 1:1，不用重采样。
        /// </summary>
        public static int PixelsForDips(int dipSize)
        {
            if (dipSize <= 0) return 16;

            int pixels = (int)Math.Ceiling(dipSize * SystemScale);
            return pixels < 8 ? 8 : pixels;
        }

        private static double _systemScale = -1;

        /// <summary>系统缩放比（1.0 = 100%）。缓存：会话内不会变，变了要重启才准。</summary>
        private static double SystemScale
        {
            get
            {
                if (_systemScale > 0) return _systemScale;

                double scale = 1.0;
                try
                {
                    uint dpi = 0;

                    // Win10 1607+ 才有 GetDpiForSystem；老系统退回取屏幕 DC 的 LOGPIXELSX
                    try { dpi = NativeMethods.GetDpiForSystem(); }
                    catch (Exception) { }

                    if (dpi == 0)
                    {
                        IntPtr dc = NativeMethods.GetDC(IntPtr.Zero);
                        if (dc != IntPtr.Zero)
                        {
                            dpi = (uint)NativeMethods.GetDeviceCaps(dc, 88 /* LOGPIXELSX */);
                            NativeMethods.ReleaseDC(IntPtr.Zero, dc);
                        }
                    }

                    if (dpi >= 72 && dpi <= 960) scale = dpi / 96.0;
                }
                catch (Exception) { }

                _systemScale = scale;
                return scale;
            }
        }

        private static ImageSource CreatePathIcon(string path, int size)
        {
            // 一、Shell 条目图标（最准：桌面/下载/文档 有各自的专用图标）
            IntPtr hBitmap = IntPtr.Zero;
            object item = null;
            try
            {
                NativeMethods.SHCreateItemFromParsingName(
                    path, IntPtr.Zero, ShellGuids.IID_IShellItemImageFactory, out item);

                var factory = item as IShellItemImageFactory;
                if (factory != null)
                {
                    // 只要 IconOnly：返回的就是 size×size，显示时 1:1，不做第二次重采样。
                    // （带 BiggerSizeOk 会拿到更大的图，反而要在 WPF 里再缩一遍。）
                    int hr = factory.GetImage(
                        new NativeSize(size, size),
                        ShellItemImageFlags.IconOnly,
                        out hBitmap);

                    if (hr == 0 && hBitmap != IntPtr.Zero)
                    {
                        BitmapSource source = Imaging.CreateBitmapSourceFromHBitmap(
                            hBitmap, IntPtr.Zero, Int32Rect.Empty,
                            BitmapSizeOptions.FromEmptyOptions());
                        source.Freeze();
                        return source;
                    }
                }
            }
            catch (Exception) { }
            finally
            {
                if (hBitmap != IntPtr.Zero)
                {
                    try { NativeMethods.DeleteObject(hBitmap); }
                    catch (Exception) { }
                }
                // item 是每次取图标新建的 IShellItem RCW，不释放会随调用次数累积。
                if (item != null)
                {
                    try { Marshal.FinalReleaseComObject(item); }
                    catch (Exception) { }
                }
            }

            // 二、退回到按真实路径查 SHGetFileInfo（不带 USEFILEATTRIBUTES 才会读磁盘上的真实属性）
            try
            {
                var info = new ShFileInfo();
                uint flags = SearchNative.SHGFI_ICON |
                             (size > 16 ? SearchNative.SHGFI_LARGEICON : SearchNative.SHGFI_SMALLICON);

                IntPtr result = SearchNative.SHGetFileInfo(
                    path, SearchNative.FILE_ATTRIBUTE_NORMAL, ref info,
                    (uint)Marshal.SizeOf(typeof(ShFileInfo)), flags);

                if (result != IntPtr.Zero && info.hIcon != IntPtr.Zero)
                {
                    try
                    {
                        BitmapSource source = Imaging.CreateBitmapSourceFromHIcon(
                            info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                        source.Freeze();
                        return source;
                    }
                    finally
                    {
                        SearchNative.DestroyIcon(info.hIcon);
                    }
                }
            }
            catch (Exception) { }

            return null;
        }

        private static ImageSource GetIcon(string path, bool isDirectory, bool small)
        {
            // 小图标档（SHGFI_SMALLICON）只有 16px 一种。125% / 150% 缩放下它要占
            // 20 / 24 个设备像素，拿 16px 的原图去铺 = 上采样，边缘必糊。
            // 这种时候改要 32px 的大图标，让 WPF 用 HighQuality 缩下来
            // （32→20 是下采样，比 16→20 干净得多）；100% 缩放仍用原生 16px，最锐。
            bool useLarge = PixelsForDips(small ? 16 : 32) > 16;

            string key = CacheKey(path, isDirectory) + "@" + (useLarge ? 32 : 16);
            var cache = useLarge ? LargeCache : SmallCache;

            lock (Sync)
            {
                ImageSource cached;
                if (cache.TryGetValue(key, out cached)) return cached;
            }

            ImageSource image = CreateIcon(path, isDirectory, useLarge);

            lock (Sync)
            {
                cache[key] = image;
            }

            return image;
        }

        public static string GetTypeName(string path, bool isDirectory)
        {
            string key = CacheKey(path, isDirectory);

            lock (Sync)
            {
                string cached;
                if (TypeCache.TryGetValue(key, out cached)) return cached;
            }

            string name = QueryTypeName(path, isDirectory);

            lock (Sync)
            {
                TypeCache[key] = name;
            }

            return name;
        }

        private static string CacheKey(string path, bool isDirectory)
        {
            if (isDirectory) return "<dir>";

            string extension = string.Empty;
            try { extension = System.IO.Path.GetExtension(path) ?? string.Empty; }
            catch (Exception) { }

            return extension.Length == 0 ? "<file>" : extension.ToLowerInvariant();
        }

        private static string ProbePath(string path, bool isDirectory)
        {
            // 带 SHGFI_USEFILEATTRIBUTES 时系统只按扩展名查注册表，不会碰磁盘，
            // 所以用一个假文件名即可，避免为每条结果做一次 IO。
            if (isDirectory) return "folder";
            return "probe" + (CacheKey(path, false) == "<file>" ? string.Empty : CacheKey(path, false));
        }

        private static string QueryTypeName(string path, bool isDirectory)
        {
            try
            {
                var info = new ShFileInfo();
                uint attributes = isDirectory
                    ? SearchNative.FILE_ATTRIBUTE_DIRECTORY
                    : SearchNative.FILE_ATTRIBUTE_NORMAL;

                IntPtr result = SearchNative.SHGetFileInfo(
                    ProbePath(path, isDirectory), attributes, ref info,
                    (uint)Marshal.SizeOf(typeof(ShFileInfo)),
                    SearchNative.SHGFI_TYPENAME | SearchNative.SHGFI_USEFILEATTRIBUTES);

                if (result != IntPtr.Zero && !string.IsNullOrEmpty(info.szTypeName))
                    return info.szTypeName;
            }
            catch (Exception) { }

            return isDirectory ? "文件夹" : "文件";
        }

        private static ImageSource CreateIcon(string path, bool isDirectory, bool small)
        {
            try
            {
                var info = new ShFileInfo();
                uint attributes = isDirectory
                    ? SearchNative.FILE_ATTRIBUTE_DIRECTORY
                    : SearchNative.FILE_ATTRIBUTE_NORMAL;

                uint flags = SearchNative.SHGFI_ICON | SearchNative.SHGFI_USEFILEATTRIBUTES |
                             (small ? SearchNative.SHGFI_SMALLICON : SearchNative.SHGFI_LARGEICON);

                IntPtr result = SearchNative.SHGetFileInfo(
                    ProbePath(path, isDirectory), attributes, ref info,
                    (uint)Marshal.SizeOf(typeof(ShFileInfo)), flags);

                if (result == IntPtr.Zero || info.hIcon == IntPtr.Zero) return null;

                try
                {
                    BitmapSource source = Imaging.CreateBitmapSourceFromHIcon(
                        info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    source.Freeze();
                    return source;
                }
                finally
                {
                    SearchNative.DestroyIcon(info.hIcon);
                }
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
