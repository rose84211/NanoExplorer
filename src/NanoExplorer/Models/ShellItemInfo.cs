using System;

namespace NanoExplorer.Models
{
    /// <summary>Shell 视图里一个条目的详情，供右侧信息栏与状态栏使用。</summary>
    public sealed class ShellItemInfo
    {
        public string ParsingName { get; set; }

        public string DisplayName { get; set; }

        public bool IsDirectory { get; set; }

        /// <summary>字节数；目录或未知为 -1。</summary>
        public long Size { get; set; }

        /// <summary>修改时间；未知为 DateTime.MinValue。</summary>
        public DateTime Modified { get; set; }

        public string TypeName { get; set; }

        public bool HasSize { get { return Size >= 0; } }

        public bool HasModified { get { return Modified > DateTime.MinValue; } }
    }

    /// <summary>左侧导航窗格里的一项（快速访问位置或驱动器）。</summary>
    public sealed class NavPlace
    {
        public string Name { get; set; }

        public string Path { get; set; }

        /// <summary>前置小图标（字符，避免为导航项额外加载 32×32 位图）。</summary>
        public string Glyph { get; set; }

        public NavPlace() { }

        public NavPlace(string name, string path, string glyph)
        {
            Name = name;
            Path = path;
            Glyph = glyph;
        }
    }
}
