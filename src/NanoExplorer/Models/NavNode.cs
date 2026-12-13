using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Media;

namespace NanoExplorer.Models
{
    public enum NavNodeKind
    {
        /// <summary>“快速访问”根节点。</summary>
        QuickAccess,

        /// <summary>“此电脑”根节点。</summary>
        ThisPc,

        /// <summary>“网络”“控制面板”这类没有本地子目录的根节点。</summary>
        Place,

        /// <summary>普通目录，展开时枚举子目录。</summary>
        Folder,

        /// <summary>驱动器盘根，展开时枚举子目录。</summary>
        Drive,

        /// <summary>收藏夹里的目录（右键可重命名 / 删除）。</summary>
        Bookmark
    }

    /// <summary>
    /// 左侧导航树的一个节点。
    ///
    /// 子节点是“展开时才枚举”的：树里可能有上万层目录，全部预先读出来既慢又没意义。
    /// 枚举到空目录时会把加号收起来，避免用户点开一个空壳。
    /// </summary>
    public sealed class NavNode : INotifyPropertyChanged
    {
        private bool _isExpanded;
        private bool _isSelected;
        private bool _showExpander;
        private bool _loaded;

        private ImageSource _icon;

        public NavNode(NavNodeKind kind, string name, string path)
        {
            Kind = kind;
            Name = name ?? string.Empty;
            Path = path;
            Children = new ObservableCollection<NavNode>();
        }

        public NavNodeKind Kind { get; private set; }

        public string Name { get; set; }

        /// <summary>要导航到的位置；根节点为空（点它只展开，不导航）。</summary>
        public string Path { get; set; }

        /// <summary>没有系统图标时用字符代替（例如“快速访问”的星星）。</summary>
        public string Glyph { get; set; }

        public BookmarkItem Bookmark { get; set; }

        /// <summary>根节点（快速访问 / 此电脑 / 网络 / 控制面板）：点击只切换展开。</summary>
        public bool IsRoot { get; set; }

        /// <summary>
        /// 固定展开、不允许收起（"此电脑"用）。置位后 IsExpanded 只能为 true，
        /// 避免用户误折叠后盘符列表消失；点击该节点改为导航，见 MainWindow。
        /// </summary>
        public bool IsExpansionLocked { get; set; }

        public ObservableCollection<NavNode> Children { get; private set; }

        /// <summary>展开时调用，返回该节点的直接子节点。</summary>
        public Func<NavNode, IEnumerable<NavNode>> Loader { get; set; }

        public event PropertyChangedEventHandler PropertyChanged;

        public ImageSource Icon
        {
            get { return _icon; }
            set
            {
                if (ReferenceEquals(_icon, value)) return;
                _icon = value;
                Raise("Icon");
            }
        }

        /// <summary>是否显示加号 / 减号。空目录会被收起加号。</summary>
        public bool ShowExpander
        {
            get { return _showExpander; }
            set
            {
                if (_showExpander == value) return;
                _showExpander = value;
                Raise("ShowExpander");
            }
        }

        public bool IsExpanded
        {
            get { return _isExpanded; }
            set
            {
                // 固定展开的节点：忽略任何收起请求
                if (IsExpansionLocked && !value) value = true;
                if (_isExpanded == value) return;
                _isExpanded = value;
                Raise("IsExpanded");

                if (value) Load();
            }
        }

        public bool IsSelected
        {
            get { return _isSelected; }
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                Raise("IsSelected");
            }
        }

        /// <summary>已枚举过子节点（避免重复读盘）。</summary>
        public bool IsLoaded { get { return _loaded; } }

        /// <summary>重新枚举子节点（刷新用）。</summary>
        public void Invalidate()
        {
            _loaded = false;
            Children.Clear();
        }

        public void Load()
        {
            if (_loaded) return;
            _loaded = true;

            Children.Clear();
            if (Loader == null) return;

            IEnumerable<NavNode> items = null;
            try
            {
                items = Loader(this);
            }
            catch (Exception)
            {
                items = null;
            }

            if (items == null) return;

            foreach (NavNode child in items)
            {
                if (child != null) Children.Add(child);
            }

            // 空目录不必留着加号
            if (Children.Count == 0) ShowExpander = false;
        }

        private void Raise(string property)
        {
            var handler = PropertyChanged;
            if (handler != null) handler(this, new PropertyChangedEventArgs(property));
        }
    }
}
