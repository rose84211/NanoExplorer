using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using NanoExplorer.Interop;
using NanoExplorer.Models;

namespace NanoExplorer.Services
{
    /// <summary>
    /// 左侧导航树的内容工厂：完全按资源管理器的结构铺开 ——
    /// 快速访问 / 此电脑 / 网络 / 控制面板，此电脑下再挂用户文件夹与驱动器。
    /// 其中"控制面板"只是一条外部快捷方式：点了交给系统窗口打开，程序内不展开它的选项。
    /// </summary>
    public static class NavTreeBuilder
    {
        public const string ThisPcPath = "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}";
        public const string NetworkPath = "::{F02C1A0D-BE21-4350-88B0-7367FC96EF3C}";
        public const string ControlPanelPath = "::{26EE0668-A00A-44D7-9371-BEB064C98683}";
        /// <summary>"所有控制面板项"（经典列表视图的根）。</summary>
        public const string ControlPanelAllItemsPath = "::{21EC2020-3AEA-1069-A2DD-08002B30309D}";
        public const string RecycleBinPath = "::{645FF040-5081-101B-9F08-00AA002F954E}";

        /// <summary>单个目录最多列出多少个子目录（超大目录只列前 N 个，防止一次读盘卡住界面）。</summary>
        private const int MaxChildFolders = 400;

        private static readonly string[] DefaultSkip =
        {
            "$RECYCLE.BIN", "System Volume Information", "Config.Msi", "Recovery"
        };

        public static string DesktopPath
        {
            get { return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory); }
        }

        public static string DownloadsPath
        {
            get
            {
                string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return Path.Combine(profile, "Downloads");
            }
        }

        public static string PicturesPath
        {
            get { return Environment.GetFolderPath(Environment.SpecialFolder.MyPictures); }
        }

        public static string DocumentsPath
        {
            get { return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments); }
        }

        public static string MusicPath
        {
            get { return Environment.GetFolderPath(Environment.SpecialFolder.MyMusic); }
        }

        public static string VideosPath
        {
            get { return Environment.GetFolderPath(Environment.SpecialFolder.MyVideos); }
        }

        public static string Objects3DPath
        {
            get
            {
                string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return Path.Combine(profile, "3D Objects");
            }
        }

        /// <summary>
        /// 是不是控制面板这一族位置（分类根 / 所有项 / 它们下面的子项）。
        /// 这些位置是 DirectUI 虚拟目录，系统视图在我们的宿主里画不出来，
        /// 要走自绘磁贴视图。
        /// </summary>
        public static bool IsControlPanelPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            return path.StartsWith(ControlPanelPath, StringComparison.OrdinalIgnoreCase) ||
                   path.StartsWith(ControlPanelAllItemsPath, StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsThisPcPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;

            string value = path.Trim();
            if (string.Equals(value, ThisPcPath, StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(value, "shell:" + ThisPcPath, StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(value, "此电脑", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        #region 建树

        /// <summary>四个根节点。子节点在展开时才枚举。</summary>
        public static List<NavNode> BuildRoots(IList<BookmarkItem> bookmarks)
        {
            var roots = new List<NavNode>(4);

            var quick = new NavNode(NavNodeKind.QuickAccess, "快速访问", null)
            {
                Glyph = "★",
                IsRoot = true,
                ShowExpander = true
            };
            quick.Loader = node => BuildQuickAccessChildren(bookmarks);
            roots.Add(quick);

            // "此电脑"固定展开、不显示折叠箭头（与 Win10/11 资源管理器一致）：
            // 子项始终可见，点它本身改为导航到"此电脑"视图，而不是收起。
            var thisPc = new NavNode(NavNodeKind.ThisPc, "此电脑", ThisPcPath)
            {
                IsRoot = true,
                ShowExpander = false,
                IsExpansionLocked = true
            };
            thisPc.Loader = BuildThisPcChildren;
            roots.Add(thisPc);

            var network = new NavNode(NavNodeKind.Place, "网络", NetworkPath)
            {
                IsRoot = true,
                ShowExpander = false
            };
            roots.Add(network);

            // 只当快捷方式用：点击时由 MainWindow 直接交给系统资源管理器打开，
            // 不在程序里列出控制面板的分类和各项设置。
            var controlPanel = new NavNode(NavNodeKind.Place, "控制面板", ControlPanelPath)
            {
                IsRoot = true,
                ShowExpander = false
            };
            roots.Add(controlPanel);

            return roots;
        }

        /// <summary>快速访问：用户常用的 4 个位置 + 用户自己的收藏。</summary>
        public static List<NavNode> BuildQuickAccessChildren(IList<BookmarkItem> bookmarks)
        {
            var list = new List<NavNode>();

            AddFolder(list, "桌面", DesktopPath);
            AddFolder(list, "下载", DownloadsPath);
            AddFolder(list, "文档", DocumentsPath);
            AddFolder(list, "图片", PicturesPath);

            if (bookmarks != null)
            {
                foreach (BookmarkItem bookmark in bookmarks)
                {
                    if (bookmark == null || string.IsNullOrWhiteSpace(bookmark.Path)) continue;

                    // "此电脑" 已经是根节点，再作为收藏子项出现就成了重复行。
                    if (IsThisPcPath(bookmark.Path) || string.Equals(bookmark.Path, NetworkPath, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(bookmark.Path, ControlPanelPath, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (list.Any(n => string.Equals(n.Path, bookmark.Path, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    if (list.Any(n => string.Equals(n.Name, bookmark.Name, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    list.Add(CreateBookmarkNode(bookmark));
                }
            }

            return list;
        }

        /// <summary>此电脑：先 6 个用户文件夹，再驱动器（与资源管理器顺序一致）。</summary>
        public static List<NavNode> BuildThisPcChildren(NavNode parent)
        {
            var list = new List<NavNode>();

            AddFolder(list, "3D 对象", Objects3DPath);
            AddFolder(list, "视频", VideosPath);
            AddFolder(list, "图片", PicturesPath);
            AddFolder(list, "文档", DocumentsPath);
            AddFolder(list, "下载", DownloadsPath);
            AddFolder(list, "音乐", MusicPath);
            AddFolder(list, "桌面", DesktopPath);

            // 驱动器放后台线程读：DriveInfo 会真的去问每个卷（网络映射盘断开时
            // 单个盘就能卡一两秒），而"此电脑"根节点每次启动都会自动展开，
            // 以前这段同步枚举直接把 UI 线程占住 —— 窗口出来了却点不动。
            AppendDriveNodesAsync(parent, list.Count);

            return list;
        }

        /// <summary>
        /// 后台枚举驱动器，完成后回 UI 线程追加到 <paramref name="parent"/> 下。
        /// </summary>
        private static void AppendDriveNodesAsync(NavNode parent, int index)
        {
            if (parent == null) return;

            var thread = new Thread(() =>
            {
                List<NavNode> drives = null;
                try
                {
                    drives = BuildDriveNodes();
                }
                catch (Exception)
                {
                    return;
                }

                if (drives == null || drives.Count == 0) return;

                Application app = Application.Current;
                if (app == null) return;

                app.Dispatcher.BeginInvoke(new Action(() =>
                {
                    // 枚举期间用户可能刷新过（插拔盘会 Invalidate 重建），
                    // 那时 parent 的子项已经不是我们出发时的样子，别再往里塞旧结果。
                    if (!parent.IsLoaded) return;
                    if (parent.Children.Count != index) return;

                    foreach (NavNode drive in drives)
                    {
                        if (drive != null) parent.Children.Add(drive);
                    }

                    App.Diag("导航树驱动器: " + drives.Count + " 个（后台枚举完成）");
                }));
            })
            {
                IsBackground = true,
                Name = "NanoExplorer.Drives"
            };

            // 取盘符图标要走 Shell，给个 STA 更稳（图标本身在后台线程就已经 Freeze 过）
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        /// <summary>
        /// 重新读盘符 / 设备并原地换掉“此电脑”下的驱动器节点（插拔 U 盘、手机、映射网络盘后用）。
        ///
        /// 和 <see cref="NavNode.Invalidate"/> 全量重建不同：先比对，盘符没变就什么都不做
        /// （设备变化消息常连发几条，全量重建会把用户展开的目录收起来、还会闪一下）；
        /// 真变了也只换驱动器那几项，上面 7 个用户文件夹保持不动。
        /// </summary>
        public static void RefreshDriveNodesAsync(NavNode parent)
        {
            if (parent == null) return;

            var thread = new Thread(() =>
            {
                List<NavNode> drives = null;
                try
                {
                    drives = BuildDriveNodes();
                }
                catch (Exception)
                {
                    return;
                }

                if (drives == null || drives.Count == 0) return;

                Application app = Application.Current;
                if (app == null) return;

                app.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!parent.IsLoaded) return;   // 整棵树已经重建过，不往旧节点里塞
                    ApplyDriveNodes(parent, drives);
                }));
            })
            {
                IsBackground = true,
                Name = "NanoExplorer.RefreshDrives"
            };

            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        private static void ApplyDriveNodes(NavNode parent, List<NavNode> drives)
        {
            var existing = new List<NavNode>();
            foreach (NavNode child in parent.Children)
            {
                if (child != null && child.Kind == NavNodeKind.Drive) existing.Add(child);
            }

            bool same = existing.Count == drives.Count;
            if (same)
            {
                for (int i = 0; i < drives.Count; i++)
                {
                    if (!string.Equals(existing[i].Path, drives[i].Path, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(existing[i].Name, drives[i].Name, StringComparison.Ordinal))
                    {
                        same = false;
                        break;
                    }
                }
            }

            if (same) return;

            foreach (NavNode old in existing)
            {
                parent.Children.Remove(old);
            }

            foreach (NavNode drive in drives)
            {
                if (drive != null) parent.Children.Add(drive);
            }

            App.Diag("导航树驱动器更新: " + drives.Count + " 个");
        }

        /// <summary>
        /// 根节点（此电脑 / 网络 / 控制面板）的图标在后台线程取。
        ///
        /// 这三个都是虚拟位置，走 SHCreateItemFromParsingName；其中"网络"会真的去
        /// 实例化网络外壳命名空间，机器上网络发现慢的时候这一次能卡上一两秒。
        /// 以前它在 MainWindow 构造函数里同步跑，等于直接加在"开窗"上。
        /// </summary>
        public static void ResolveRootIconsAsync(IList<NavNode> roots)
        {
            if (roots == null || roots.Count == 0) return;

            var pending = new List<NavNode>();
            foreach (NavNode root in roots)
            {
                if (root == null || root.Icon != null) continue;
                if (root.Kind == NavNodeKind.QuickAccess) continue;      // 用字符 ★，不取图标
                if (string.IsNullOrEmpty(root.Path)) continue;
                pending.Add(root);
            }

            if (pending.Count == 0) return;

            var thread = new Thread(() =>
            {
                var resolved = new List<KeyValuePair<NavNode, ImageSource>>();
                foreach (NavNode node in pending)
                {
                    ImageSource icon = null;
                    try
                    {
                        icon = ShellIconProvider.GetPathIcon(node.Path, 16);
                    }
                    catch (Exception) { }

                    if (icon != null)
                    {
                        resolved.Add(new KeyValuePair<NavNode, ImageSource>(node, icon));
                    }
                }

                App.Diag("导航根图标: 取到 " + resolved.Count + "/" + pending.Count);

                if (resolved.Count == 0) return;

                Application app = Application.Current;
                if (app == null) return;

                app.Dispatcher.BeginInvoke(new Action(() =>
                {
                    foreach (var pair in resolved)
                    {
                        pair.Key.Icon = pair.Value;
                    }
                }));
            })
            {
                IsBackground = true,
                Name = "NanoExplorer.NavIcons"
            };

            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        public static List<NavNode> BuildDriveNodes()
        {
            var list = new List<NavNode>();

            // 走外壳枚举“此电脑”：盘符和便携设备（MTP 手机 / 相机）都在这儿，
            // 插上设备后外壳一登记就能列出来（DriveInfo 根本看不见手机）。
            try
            {
                foreach (ShellEntry entry in ShellThisPc.EnumerateThisPc())
                {
                    if (entry == null) continue;
                    if (!entry.IsDrive && !entry.IsDevice) continue;   // 文件夹由上面固定的用户文件夹负责
                    if (string.IsNullOrEmpty(entry.Path)) continue;

                    var node = new NavNode(NavNodeKind.Drive, entry.Name, entry.Path)
                    {
                        Icon = entry.Icon16,
                        ShowExpander = true
                    };
                    node.Loader = entry.IsFileSystem
                        ? (Func<NavNode, IEnumerable<NavNode>>)BuildFolderChildren
                        : BuildShellChildren;
                    list.Add(node);
                }
            }
            catch (Exception) { }

            if (list.Count > 0) return list;

            // 外壳枚举没给结果时退回 DriveInfo：至少保证盘符还在
            try
            {
                foreach (DriveInfo drive in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (drive.DriveType != DriveType.Fixed &&
                            drive.DriveType != DriveType.Removable &&
                            drive.DriveType != DriveType.Network) continue;

                        if (!drive.IsReady) continue;

                        string root = drive.Name;
                        string letter = root.TrimEnd('\\');

                        string label = null;
                        try { label = drive.VolumeLabel; }
                        catch (Exception) { }

                        string name = string.IsNullOrWhiteSpace(label)
                            ? (drive.DriveType == DriveType.Network ? "网络驱动器" : "本地磁盘") + " (" + letter + ")"
                            : label.Trim() + " (" + letter + ")";

                        var node = new NavNode(NavNodeKind.Drive, name, root)
                        {
                            Icon = ShellIconProvider.GetPathIcon(root, 16),
                            ShowExpander = true
                        };
                        node.Loader = BuildFolderChildren;
                        list.Add(node);
                    }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }

            return list;
        }

        /// <summary>
        /// 便携设备（手机 / 相机）或其它非文件系统位置下的子目录：
        /// 没有真实路径可读盘，只能同样从外壳命名空间里枚举。
        /// 子目录继续用本方法做 Loader，展开时逐层再枚举。
        /// </summary>
        public static List<NavNode> BuildShellChildren(NavNode parent)
        {
            var list = new List<NavNode>();
            if (parent == null || string.IsNullOrEmpty(parent.Path)) return list;

            foreach (ShellEntry entry in ShellThisPc.EnumerateChildren(parent.Path, 16, true))
            {
                if (entry == null || string.IsNullOrEmpty(entry.Path)) continue;

                var node = new NavNode(NavNodeKind.Folder, entry.Name, entry.Path)
                {
                    Icon = entry.Icon16,
                    // 便携设备的目录里还能不能再展开事先不知道，先给加号；
                    // 真展开发现是空的，NavNode 会把加号收起来。
                    ShowExpander = true
                };
                node.Loader = entry.IsFileSystem ? BuildFolderChildren : BuildShellChildren;
                list.Add(node);
            }

            return list;
        }

        /// <summary>普通目录的子目录列表（跳过隐藏 / 系统目录，按名称排序）。</summary>
        public static List<NavNode> BuildFolderChildren(NavNode parent)
        {
            var list = new List<NavNode>();
            if (parent == null || string.IsNullOrEmpty(parent.Path)) return list;

            string[] dirs;
            try
            {
                dirs = Directory.GetDirectories(parent.Path);
            }
            catch (Exception)
            {
                return list;
            }

            Array.Sort(dirs, StringComparer.CurrentCultureIgnoreCase);

            foreach (string dir in dirs)
            {
                if (list.Count >= MaxChildFolders) break;

                string name;
                try { name = Path.GetFileName(dir); }
                catch (Exception) { continue; }

                if (string.IsNullOrEmpty(name)) continue;
                if (DefaultSkip.Any(s => string.Equals(s, name, StringComparison.OrdinalIgnoreCase))) continue;

                if (IsHiddenOrSystem(dir)) continue;

                var node = new NavNode(NavNodeKind.Folder, name, dir)
                {
                    Icon = ShellIconProvider.GetFolderIcon(16),
                    // 先乐观地给出加号；真展开发现是空目录时，Load 会把加号收起来。
                    ShowExpander = true
                };
                node.Loader = BuildFolderChildren;
                list.Add(node);
            }

            return list;
        }

        private static void AddFolder(List<NavNode> list, string name, string path)
        {
            if (string.IsNullOrEmpty(path)) return;

            try
            {
                if (!Directory.Exists(path)) return;
            }
            catch (Exception)
            {
                return;
            }

            var node = new NavNode(NavNodeKind.Folder, name, path)
            {
                Icon = ShellIconProvider.GetPathIcon(path, 16),
                ShowExpander = true
            };
            node.Loader = BuildFolderChildren;
            list.Add(node);
        }

        private static NavNode CreateBookmarkNode(BookmarkItem bookmark)
        {
            bool isDir = false;
            try { isDir = Directory.Exists(bookmark.Path); }
            catch (Exception) { }

            var node = new NavNode(NavNodeKind.Bookmark, bookmark.Name, bookmark.Path)
            {
                Bookmark = bookmark,
                Icon = ShellIconProvider.GetPathIcon(bookmark.Path, 16),
                ShowExpander = isDir
            };
            node.Loader = BuildFolderChildren;
            return node;
        }

        #endregion

        #region 辅助

        private static bool IsHiddenOrSystem(string path)
        {
            try
            {
                var info = new DirectoryInfo(path);
                FileAttributes attributes = info.Attributes;
                return (attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;
            }
            catch (Exception)
            {
                return true;
            }
        }

        private static bool HasSubFolder(string path)
        {
            try
            {
                using (IEnumerator<string> iterator = Directory.EnumerateDirectories(path).GetEnumerator())
                {
                    while (iterator.MoveNext())
                    {
                        string candidate = iterator.Current;
                        if (string.IsNullOrEmpty(candidate)) continue;
                        if (IsHiddenOrSystem(candidate)) continue;
                        return true;
                    }
                }
            }
            catch (Exception) { }

            return false;
        }

        #endregion
    }
}
