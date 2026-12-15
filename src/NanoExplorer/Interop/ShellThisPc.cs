using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NanoExplorer.Services;

namespace NanoExplorer.Interop
{
    /// <summary>
    /// 外壳命名空间里的一个条目（用于“此电脑”的驱动器/设备，以及便携设备里的子目录）。
    /// </summary>
    public sealed class ShellEntry
    {
        /// <summary>显示名，如“本地磁盘 (C:)”“HUAWEI P30”。</summary>
        public string Name { get; set; }

        /// <summary>桌面绝对解析名（桌面命名空间下的完整 PIDL 字符串）。</summary>
        public string ParsingName { get; set; }

        /// <summary>
        /// 用来导航/右键的路径：文件系统项是真实路径（"C:\"、"C:\Users\..."），
        /// 便携设备（MTP 手机、相机）没有文件系统路径，用它的解析名。
        /// </summary>
        public string Path { get; set; }

        public bool IsFileSystem { get; set; }

        /// <summary>盘符根（C:\ 这类，有容量占用条）。</summary>
        public bool IsDrive { get; set; }

        /// <summary>非文件系统的存储设备（手机、相机、播放器这类 MTP/PTP 设备）。</summary>
        public bool IsDevice { get; set; }

        /// <summary>文件夹（用户文件夹、挂载的虚拟文件夹，或设备里的目录）。</summary>
        public bool IsFolder { get; set; }

        /// <summary>左栏导航树用的 16 DIP 图标（按当前 DPI 取的设备像素）。</summary>
        public ImageSource Icon16 { get; set; }

        /// <summary>“此电脑”磁贴用的图标（文件夹 28 DIP，驱动器/设备 32 DIP）。</summary>
        public ImageSource IconTile { get; set; }
    }

    /// <summary>
    /// “此电脑”命名空间的直接枚举（IShellFolder::EnumObjects）。
    ///
    /// 为什么不用 DriveInfo.GetDrives()：
    ///  - 它只能看盘符，手机/相机这类便携设备（MTP/PTP）根本没有盘符，永远列不出来；
    ///  - 它也不反映外壳的命名空间扩展（映射的网络位置、挂载的虚拟文件夹等）。
    /// 直接问外壳拿到的就是资源管理器在“此电脑”里显示的那一份，插上设备后外壳
    /// 一登记就能看到。
    ///
    /// 调用注意：内部是 STA 下的 COM 调用，统一放到后台 STA 线程或 UI 线程里跑，
    /// 不要从线程池（MTA）线程调用。
    /// </summary>
    public static class ShellThisPc
    {
        public const string ThisPcParsing = "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}";

        private const uint SHCONTF_FOLDERS = 0x00000020;
        private const uint SHCONTF_NONFOLDERS = 0x00000040;
        private const uint SHCONTF_STORAGE = 0x00000800;

        private const uint SFGAO_FOLDER = 0x20000000;
        private const uint SFGAO_FILESYSTEM = 0x40000000;

        /// <summary>
        /// 枚举“此电脑”下的直接子项：用户文件夹、盘符、便携设备都会返回。
        /// 结果里按 <see cref="ShellEntry.IsDrive"/> / <see cref="ShellEntry.IsDevice"/> /
        /// <see cref="ShellEntry.IsFolder"/> 区分，调用方各取所需。
        /// 失败时返回空表（不会抛异常），由调用方决定要不要走兜底。
        /// </summary>
        public static List<ShellEntry> EnumerateThisPc()
        {
            var entries = new List<ShellEntry>();
            IntPtr rootPidl = IntPtr.Zero;
            IntPtr desktopPtr = IntPtr.Zero;
            IntPtr folderPtr = IntPtr.Zero;
            IntPtr enumPtr = IntPtr.Zero;
            IShellFolder desktop = null;
            IShellFolder folder = null;
            IEnumIDList enumerator = null;

            try
            {
                uint attrs;
                int hr = NativeMethods.SHParseDisplayName(ThisPcParsing, IntPtr.Zero, out rootPidl, 0, out attrs);
                if (hr != 0 || rootPidl == IntPtr.Zero) return entries;

                hr = NativeMethods.SHGetDesktopFolder(out desktopPtr);
                if (hr != 0 || desktopPtr == IntPtr.Zero) return entries;
                desktop = (IShellFolder)Marshal.GetObjectForIUnknown(desktopPtr);
                Marshal.Release(desktopPtr);
                desktopPtr = IntPtr.Zero;

                Guid iidFolder = ShellGuids.IID_IShellFolder;
                hr = desktop.BindToObject(rootPidl, IntPtr.Zero, ref iidFolder, out folderPtr);
                if (hr != 0 || folderPtr == IntPtr.Zero) return entries;
                folder = (IShellFolder)Marshal.GetObjectForIUnknown(folderPtr);
                Marshal.Release(folderPtr);
                folderPtr = IntPtr.Zero;

                hr = folder.EnumObjects(IntPtr.Zero, SHCONTF_FOLDERS | SHCONTF_NONFOLDERS | SHCONTF_STORAGE, out enumPtr);
                if (hr != 0 || enumPtr == IntPtr.Zero) return entries;
                enumerator = (IEnumIDList)Marshal.GetObjectForIUnknown(enumPtr);
                Marshal.Release(enumPtr);
                enumPtr = IntPtr.Zero;

                int smallPx = ShellIconProvider.PixelsForDips(16);
                IntPtr apidl = Marshal.AllocCoTaskMem(IntPtr.Size);
                try
                {
                    while (true)
                    {
                        IntPtr child;
                        uint fetched;
                        if (enumerator.Next(1, out child, out fetched) != 0 || fetched == 0 || child == IntPtr.Zero) break;

                        IntPtr abs = IntPtr.Zero;
                        try
                        {
                            uint a = 0xFFFFFFFF;
                            Marshal.WriteIntPtr(apidl, child);
                            if (folder.GetAttributesOf(1, apidl, ref a) != 0) continue;

                            abs = NativeMethods.ILCombine(rootPidl, child);
                            if (abs == IntPtr.Zero) continue;

                            string display = NativeMethods.GetNameFromIDList(abs, Sigdn.NormalDisplay);
                            string parsing = NativeMethods.GetNameFromIDList(abs, Sigdn.DesktopAbsoluteParsing);
                            string fsPath = NativeMethods.GetNameFromIDList(abs, Sigdn.FileSysPath);

                            if (string.IsNullOrEmpty(display))
                                display = !string.IsNullOrEmpty(fsPath) ? fsPath : parsing;
                            if (string.IsNullOrEmpty(display)) continue;

                            bool fs = (a & SFGAO_FILESYSTEM) != 0;
                            bool drive = fs && IsDriveRootPath(fsPath);

                            var entry = new ShellEntry
                            {
                                Name = display,
                                ParsingName = parsing,
                                Path = !string.IsNullOrEmpty(fsPath) ? fsPath : parsing,
                                IsFileSystem = fs,
                                IsDrive = drive,
                                IsDevice = !fs,
                                IsFolder = fs && !drive
                            };

                            int tileDip = drive || !fs ? 32 : 28;
                            FillIcons(rootPidl, child, smallPx, ShellIconProvider.PixelsForDips(tileDip), entry);
                            entries.Add(entry);
                        }
                        catch (Exception)
                        {
                            // 单个条目坏了不影响其余项
                        }
                        finally
                        {
                            if (abs != IntPtr.Zero) NativeMethods.ILFree(abs);
                            Marshal.FreeCoTaskMem(child);
                        }
                    }
                }
                finally
                {
                    Marshal.FreeCoTaskMem(apidl);
                }
            }
            catch (Exception)
            {
            }
            finally
            {
                ReleaseCom(enumerator);
                ReleaseCom(folder);
                ReleaseCom(desktop);
                if (enumPtr != IntPtr.Zero) Marshal.Release(enumPtr);
                if (folderPtr != IntPtr.Zero) Marshal.Release(folderPtr);
                if (desktopPtr != IntPtr.Zero) Marshal.Release(desktopPtr);
                if (rootPidl != IntPtr.Zero) NativeMethods.ILFree(rootPidl);
            }

            return entries;
        }

        /// <summary>
        /// 枚举任意外壳文件夹的子项（便携设备里的"内部存储 / SD 卡 / 文件夹"走这里）。
        /// foldersOnly 为 true 时只要文件夹（左栏导航树展开用）。
        /// </summary>
        public static List<ShellEntry> EnumerateChildren(string folderPath, int iconDip, bool foldersOnly)
        {
            var entries = new List<ShellEntry>();
            if (string.IsNullOrEmpty(folderPath)) return entries;

            IntPtr folderPidl = IntPtr.Zero;
            IntPtr desktopPtr = IntPtr.Zero;
            IntPtr folderPtr = IntPtr.Zero;
            IntPtr enumPtr = IntPtr.Zero;
            IShellFolder desktop = null;
            IShellFolder folder = null;
            IEnumIDList enumerator = null;

            try
            {
                uint attrs;
                int hr = NativeMethods.SHParseDisplayName(folderPath, IntPtr.Zero, out folderPidl, 0, out attrs);
                if (hr != 0 || folderPidl == IntPtr.Zero) return entries;

                hr = NativeMethods.SHGetDesktopFolder(out desktopPtr);
                if (hr != 0 || desktopPtr == IntPtr.Zero) return entries;
                desktop = (IShellFolder)Marshal.GetObjectForIUnknown(desktopPtr);
                Marshal.Release(desktopPtr);
                desktopPtr = IntPtr.Zero;

                Guid iidFolder = ShellGuids.IID_IShellFolder;
                hr = desktop.BindToObject(folderPidl, IntPtr.Zero, ref iidFolder, out folderPtr);
                if (hr != 0 || folderPtr == IntPtr.Zero) return entries;
                folder = (IShellFolder)Marshal.GetObjectForIUnknown(folderPtr);
                Marshal.Release(folderPtr);
                folderPtr = IntPtr.Zero;

                uint flags = SHCONTF_FOLDERS | (foldersOnly ? 0u : SHCONTF_NONFOLDERS);
                hr = folder.EnumObjects(IntPtr.Zero, flags, out enumPtr);
                if (hr != 0 || enumPtr == IntPtr.Zero) return entries;
                enumerator = (IEnumIDList)Marshal.GetObjectForIUnknown(enumPtr);
                Marshal.Release(enumPtr);
                enumPtr = IntPtr.Zero;

                int smallPx = ShellIconProvider.PixelsForDips(iconDip <= 0 ? 16 : iconDip);
                IntPtr apidl = Marshal.AllocCoTaskMem(IntPtr.Size);
                try
                {
                    while (true)
                    {
                        IntPtr child;
                        uint fetched;
                        if (enumerator.Next(1, out child, out fetched) != 0 || fetched == 0 || child == IntPtr.Zero) break;

                        IntPtr abs = IntPtr.Zero;
                        try
                        {
                            uint a = 0xFFFFFFFF;
                            Marshal.WriteIntPtr(apidl, child);
                            if (folder.GetAttributesOf(1, apidl, ref a) != 0) continue;

                            abs = NativeMethods.ILCombine(folderPidl, child);
                            if (abs == IntPtr.Zero) continue;

                            string display = NativeMethods.GetNameFromIDList(abs, Sigdn.NormalDisplay);
                            string parsing = NativeMethods.GetNameFromIDList(abs, Sigdn.DesktopAbsoluteParsing);
                            string fsPath = NativeMethods.GetNameFromIDList(abs, Sigdn.FileSysPath);

                            if (string.IsNullOrEmpty(display))
                                display = !string.IsNullOrEmpty(fsPath) ? fsPath : parsing;
                            if (string.IsNullOrEmpty(display)) continue;

                            bool fs = (a & SFGAO_FILESYSTEM) != 0;
                            bool isFolder = (a & SFGAO_FOLDER) != 0;

                            var entry = new ShellEntry
                            {
                                Name = display,
                                ParsingName = parsing,
                                Path = !string.IsNullOrEmpty(fsPath) ? fsPath : parsing,
                                IsFileSystem = fs,
                                IsFolder = isFolder,
                                IsDevice = false,
                                IsDrive = false
                            };

                            FillIcons(folderPidl, child, smallPx, smallPx, entry);
                            entries.Add(entry);
                        }
                        catch (Exception)
                        {
                        }
                        finally
                        {
                            if (abs != IntPtr.Zero) NativeMethods.ILFree(abs);
                            Marshal.FreeCoTaskMem(child);
                        }
                    }
                }
                finally
                {
                    Marshal.FreeCoTaskMem(apidl);
                }
            }
            catch (Exception)
            {
            }
            finally
            {
                ReleaseCom(enumerator);
                ReleaseCom(folder);
                ReleaseCom(desktop);
                if (enumPtr != IntPtr.Zero) Marshal.Release(enumPtr);
                if (folderPtr != IntPtr.Zero) Marshal.Release(folderPtr);
                if (desktopPtr != IntPtr.Zero) Marshal.Release(desktopPtr);
                if (folderPidl != IntPtr.Zero) NativeMethods.ILFree(folderPidl);
            }

            return entries;
        }

        /// <summary>"C:\" 这种盘符根（区别于 "C:\Users\..." 或 UNC 路径）。</summary>
        private static bool IsDriveRootPath(string path)
        {
            return !string.IsNullOrEmpty(path) && path.Length == 3 &&
                   char.IsLetter(path[0]) && path[1] == ':' && path[2] == '\\';
        }

        /// <summary>
        /// 给一个子项取图标：一次 IShellItem 同时取小图标与磁贴图标。
        /// 便携设备的图标没有"路径"可查，只能这样从外壳条目上拿。
        /// </summary>
        private static void FillIcons(IntPtr parentPidl, IntPtr childPidl, int smallPx, int tilePx, ShellEntry entry)
        {
            IntPtr itemPtr = IntPtr.Zero;
            object item = null;
            try
            {
                Guid iidItem = ShellGuids.IID_IShellItem;
                int hr = NativeMethods.SHCreateItemWithParent(parentPidl, IntPtr.Zero, childPidl, ref iidItem, out itemPtr);
                if (hr != 0 || itemPtr == IntPtr.Zero) return;

                item = Marshal.GetObjectForIUnknown(itemPtr);
                Marshal.Release(itemPtr);
                itemPtr = IntPtr.Zero;

                var factory = item as IShellItemImageFactory;
                if (factory == null) return;

                entry.Icon16 = CreateImage(factory, smallPx);
                entry.IconTile = tilePx == smallPx ? entry.Icon16 : CreateImage(factory, tilePx);
            }
            catch (Exception)
            {
            }
            finally
            {
                if (itemPtr != IntPtr.Zero)
                {
                    try { Marshal.Release(itemPtr); } catch (Exception) { }
                }
                if (item != null)
                {
                    try { Marshal.FinalReleaseComObject(item); } catch (Exception) { }
                }
            }
        }

        private static ImageSource CreateImage(IShellItemImageFactory factory, int pixels)
        {
            if (pixels <= 0) return null;

            IntPtr hBitmap = IntPtr.Zero;
            try
            {
                int hr = factory.GetImage(new NativeSize(pixels, pixels), ShellItemImageFlags.IconOnly, out hBitmap);
                if (hr != 0 || hBitmap == IntPtr.Zero) return null;

                BitmapSource source = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                if (hBitmap != IntPtr.Zero)
                {
                    try { NativeMethods.DeleteObject(hBitmap); } catch (Exception) { }
                }
            }
        }

        private static void ReleaseCom(object com)
        {
            if (com == null) return;
            try { Marshal.FinalReleaseComObject(com); } catch (Exception) { }
        }
    }
}
