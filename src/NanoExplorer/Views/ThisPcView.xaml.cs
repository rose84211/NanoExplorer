using System;
using System.Collections;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using NanoExplorer.Interop;
using NanoExplorer.Models;

namespace NanoExplorer.Views
{
    /// <summary>
    /// “此电脑”的自绘视图。
    ///
    /// 为什么不用系统视图：系统的“此电脑”是一张普通列表，没法在盘符下面画
    /// “可用 / 共 / 占用条”。这里按资源管理器的分组和磁贴样式自己画一份。
    /// 右键菜单没有外壳站点可用，走 ShellContextMenu（IContextMenu）自己拉原生菜单。
    /// </summary>
    public partial class ThisPcView : UserControl
    {
        public ThisPcView()
        {
            InitializeComponent();
        }

        /// <summary>双击（或回车）某个位置，请求打开它。</summary>
        public event EventHandler<string> OpenRequested;

        /// <summary>右键菜单「在新标签页中打开」。</summary>
        public event EventHandler<string> OpenInNewTabRequested;

        /// <summary>右键菜单「复制路径」。</summary>
        public event EventHandler<string> CopyPathRequested;

        public void Load(IList<ThisPcFolder> folders, IList<DriveTile> drives, bool drivesPending = false)
        {
            FolderList.ItemsSource = folders;
            DriveList.ItemsSource = drives;

            FolderHeaderText.Text = "文件夹 (" + folders.Count + ")";
            DriveHeaderText.Text = "设备和驱动器 (" + drives.Count + ")";

            // 驱动器是后台读的：读之前先摆一版"只有文件夹"的界面，
            // 这一会儿不能显示"没有驱动器"的提示，否则会闪一下误导用户。
            EmptyHint.Visibility = drives.Count == 0 && !drivesPending
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;
        }

        /// <summary>
        /// 驱动器/设备集合没变（同样的路径、名称、顺序）时，只把新容量写进现有磁贴，
        /// 不换 ItemsSource —— 选中项和滚动位置都不会丢，也不会闪一下。
        /// 集合变了（插拔设备、卷标改名）返回 false，由调用方整页重摆。
        /// </summary>
        public bool TryUpdateDrivesInPlace(IList<DriveTile> drives)
        {
            if (drives == null) return false;

            var current = DriveList.ItemsSource as IList<DriveTile>;
            if (current == null || current.Count != drives.Count) return false;

            for (int i = 0; i < current.Count; i++)
            {
                DriveTile oldTile = current[i];
                DriveTile newTile = drives[i];
                if (oldTile == null || newTile == null) return false;
                if (!string.Equals(oldTile.Path, newTile.Path, StringComparison.OrdinalIgnoreCase)) return false;
                if (!string.Equals(oldTile.Name, newTile.Name, StringComparison.Ordinal)) return false;
            }

            for (int i = 0; i < current.Count; i++)
                current[i].UpdateCapacityFrom(drives[i]);

            return true;
        }

        public int ItemCount
        {
            get { return CountOf(FolderList) + CountOf(DriveList); }
        }

        /// <summary>自检用：第一块驱动器磁贴对应的路径。</summary>
        public string FirstDrivePath()
        {
            var items = DriveList.ItemsSource as IList<DriveTile>;
            if (items == null || items.Count == 0) return null;

            return items[0].Path;
        }

        public void ClearSelection()
        {
            FolderList.SelectedItem = null;
            DriveList.SelectedItem = null;
        }

        private static int CountOf(ItemsControl list)
        {
            var items = list == null ? null : list.ItemsSource as ICollection;
            return items == null ? 0 : items.Count;
        }

        private void List_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            OpenSelected(sender as ListBox);
        }

        private void List_KeyDown(object sender, KeyEventArgs e)
        {
            var list = sender as ListBox;
            if (list == null) return;

            // 菜单键 / Shift+F10：对当前选中项弹右键菜单（和资源管理器一致）
            if (e.Key == Key.Apps || (e.Key == Key.F10 && (Keyboard.Modifiers & ModifierKeys.Shift) != 0))
            {
                object data = list.SelectedItem;
                if (data != null && !string.IsNullOrEmpty(PathOf(data)))
                {
                    Point? point = null;
                    var container = list.ItemContainerGenerator.ContainerFromItem(data) as FrameworkElement;
                    if (container != null && container.IsVisible)
                    {
                        point = container.PointToScreen(new Point(0, container.ActualHeight));
                    }

                    e.Handled = true;
                    Dispatcher.BeginInvoke(
                        new Action(() => ShowItemMenu(data, point)),
                        DispatcherPriority.Input);
                }
                return;
            }

            if (e.Key != Key.Enter) return;

            OpenSelected(list);
            e.Handled = true;
        }

        /// <summary>
        /// 右键磁贴：先选中它（和资源管理器一致），再延后一拍弹菜单。
        /// 不直接在这条鼠标事件里弹，是因为 TrackPopupMenuEx 自带模态循环，
        /// 菜单项里再开属性框/新窗口时容易和 WPF 的输入派发重入。
        /// </summary>
        private void List_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            var list = sender as ListBox;
            if (list == null) return;

            var container = ItemsControl.ContainerFromElement(list, e.OriginalSource as DependencyObject) as ListBoxItem;
            if (container == null) return;      // 点在空白处，不拦

            object data = container.DataContext;
            if (string.IsNullOrEmpty(PathOf(data))) return;

            if (!ReferenceEquals(list.SelectedItem, data)) list.SelectedItem = data;
            container.Focus();

            e.Handled = true;
            Dispatcher.BeginInvoke(
                new Action(() => ShowItemMenu(data, null)),
                DispatcherPriority.Input);
        }

        /// <summary>
        /// 弹某个磁贴的右键菜单：外壳项（打开 / 属性 / 格式化…）由原生菜单直接执行，
        /// 本程序追加的项通过事件交回主窗口处理。
        /// </summary>
        private void ShowItemMenu(object data, Point? screenPoint)
        {
            string path = PathOf(data);
            if (string.IsNullOrEmpty(path)) return;

            IntPtr owner = OwnerHandle();
            int custom = 0;
            bool shown = screenPoint.HasValue
                ? ShellContextMenu.TryShow(owner, path,
                    (int)Math.Round(screenPoint.Value.X), (int)Math.Round(screenPoint.Value.Y), out custom)
                : ShellContextMenu.TryShowAtCursor(owner, path, out custom);

            if (!shown)
            {
                // 原生菜单建不起来时至少还能打开、新标签页打开、复制路径
                ShowFallbackMenu(path);
                return;
            }

            if (custom == ShellContextMenu.CommandOpenInNewTab) Raise(OpenInNewTabRequested, path);
            else if (custom == ShellContextMenu.CommandCopyPath) Raise(CopyPathRequested, path);
        }

        private void ShowFallbackMenu(string path)
        {
            var menu = new ContextMenu
            {
                Style = TryFindResource("MenuContext") as Style
            };

            var open = CreateMenuItem("打开");
            open.Click += (s, e) => Raise(OpenRequested, path);
            menu.Items.Add(open);

            var newTab = CreateMenuItem("在新标签页中打开");
            newTab.Click += (s, e) => Raise(OpenInNewTabRequested, path);
            menu.Items.Add(newTab);

            menu.Items.Add(new Separator { Style = TryFindResource("MenuSeparator") as Style });

            var copy = CreateMenuItem("复制路径");
            copy.Click += (s, e) => Raise(CopyPathRequested, path);
            menu.Items.Add(copy);

            menu.PlacementTarget = this;
            menu.Placement = PlacementMode.MousePoint;
            menu.IsOpen = true;
        }

        private MenuItem CreateMenuItem(string header)
        {
            return new MenuItem
            {
                Header = header,
                Style = TryFindResource("MenuContextItem") as Style
            };
        }

        private IntPtr OwnerHandle()
        {
            Window window = Window.GetWindow(this);
            if (window == null) return IntPtr.Zero;
            return new WindowInteropHelper(window).Handle;
        }

        private static string PathOf(object item)
        {
            var folder = item as ThisPcFolder;
            if (folder != null) return folder.Path;

            var drive = item as DriveTile;
            return drive != null ? drive.Path : null;
        }

        private void OpenSelected(ListBox list)
        {
            if (list == null) return;

            string path = PathOf(list.SelectedItem);
            if (!string.IsNullOrEmpty(path)) Raise(OpenRequested, path);
        }

        private void Raise(EventHandler<string> handler, string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            if (handler != null) handler(this, path);
        }
    }
}
