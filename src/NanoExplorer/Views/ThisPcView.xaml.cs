using System;
using System.Collections;
using System.Collections.Generic;
using System.Windows.Controls;
using System.Windows.Input;
using NanoExplorer.Models;

namespace NanoExplorer.Views
{
    /// <summary>
    /// “此电脑”的自绘视图。
    ///
    /// 为什么不用系统视图：系统的“此电脑”是一张普通列表，没法在盘符下面画
    /// “可用 / 共 / 占用条”。这里按资源管理器的分组和磁贴样式自己画一份。
    /// </summary>
    public partial class ThisPcView : UserControl
    {
        public ThisPcView()
        {
            InitializeComponent();
        }

        /// <summary>双击（或回车）某个位置，请求打开它。</summary>
        public event EventHandler<string> OpenRequested;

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
            if (e.Key != Key.Enter) return;

            OpenSelected(sender as ListBox);
            e.Handled = true;
        }

        private void OpenSelected(ListBox list)
        {
            if (list == null) return;

            var folder = list.SelectedItem as ThisPcFolder;
            if (folder != null)
            {
                Raise(folder.Path);
                return;
            }

            var drive = list.SelectedItem as DriveTile;
            if (drive != null) Raise(drive.Path);
        }

        private void Raise(string path)
        {
            if (string.IsNullOrEmpty(path)) return;

            var handler = OpenRequested;
            if (handler != null) handler(this, path);
        }
    }
}
