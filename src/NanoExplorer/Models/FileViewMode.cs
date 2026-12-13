using System;
using NanoExplorer.Interop;

namespace NanoExplorer.Models
{
    /// <summary>
    /// 文件区的查看方式。
    ///
    /// 除了"此电脑"（自绘视图，固定磁贴）之外，所有目录共用同一个查看方式，
    /// 与资源管理器的"统一应用到所有文件夹"效果一致：换目录不会跳回默认视图。
    /// </summary>
    public enum FileViewMode
    {
        ExtraLargeIcons,
        LargeIcons,
        MediumIcons,
        SmallIcons,
        List,
        Details,
        Tiles
    }

    public static class FileViewModes
    {
        /// <summary>菜单里的排列顺序（从大到小，和资源管理器一致）。</summary>
        public static readonly FileViewMode[] All =
        {
            FileViewMode.ExtraLargeIcons,
            FileViewMode.LargeIcons,
            FileViewMode.MediumIcons,
            FileViewMode.SmallIcons,
            FileViewMode.List,
            FileViewMode.Details,
            FileViewMode.Tiles
        };

        public static string Describe(FileViewMode mode)
        {
            switch (mode)
            {
                case FileViewMode.ExtraLargeIcons: return "超大图标";
                case FileViewMode.LargeIcons: return "大图标";
                case FileViewMode.MediumIcons: return "中图标";
                case FileViewMode.SmallIcons: return "小图标";
                case FileViewMode.List: return "列表";
                case FileViewMode.Details: return "详细信息";
                case FileViewMode.Tiles: return "平铺";
                default: return "中图标";
            }
        }

        /// <summary>写进配置文件的短标识（改成中文键值以后不好改，这里固定用英文）。</summary>
        public static string ToKey(FileViewMode mode)
        {
            switch (mode)
            {
                case FileViewMode.ExtraLargeIcons: return "extraLargeIcons";
                case FileViewMode.LargeIcons: return "largeIcons";
                case FileViewMode.MediumIcons: return "mediumIcons";
                case FileViewMode.SmallIcons: return "smallIcons";
                case FileViewMode.List: return "list";
                case FileViewMode.Details: return "details";
                case FileViewMode.Tiles: return "tiles";
                default: return "mediumIcons";
            }
        }

        public static FileViewMode Parse(string key, FileViewMode fallback)
        {
            if (string.IsNullOrWhiteSpace(key)) return fallback;

            foreach (FileViewMode mode in All)
            {
                if (string.Equals(ToKey(mode), key.Trim(), StringComparison.OrdinalIgnoreCase))
                    return mode;
            }

            return fallback;
        }

        /// <summary>
        /// 交给系统文件视图的 FOLDERVIEWMODE。
        ///
        /// 图标尺寸（超大 / 大 / 中）在 FOLDERVIEWMODE 里没有对应值 —— 它们都是
        /// FVM_ICON，真正的像素尺寸由 IFolderView2::SetViewModeAndIconSize 指定。
        /// </summary>
        public static uint ToFolderViewMode(FileViewMode mode)
        {
            switch (mode)
            {
                case FileViewMode.SmallIcons: return ShellViewConstants.FVM_SMALLICON;
                case FileViewMode.List: return ShellViewConstants.FVM_LIST;
                case FileViewMode.Details: return ShellViewConstants.FVM_DETAILS;
                case FileViewMode.Tiles: return ShellViewConstants.FVM_TILE;
                default: return ShellViewConstants.FVM_ICON;
            }
        }

        /// <summary>图标边长（96 DPI 下的像素值），只有三种图标视图用得上。</summary>
        public static int IconSize(FileViewMode mode)
        {
            switch (mode)
            {
                case FileViewMode.ExtraLargeIcons: return 256;
                case FileViewMode.LargeIcons: return 96;
                case FileViewMode.MediumIcons: return 48;
                default: return 16;
            }
        }

        public static bool IsIconMode(FileViewMode mode)
        {
            return mode == FileViewMode.ExtraLargeIcons ||
                   mode == FileViewMode.LargeIcons ||
                   mode == FileViewMode.MediumIcons;
        }
    }
}
