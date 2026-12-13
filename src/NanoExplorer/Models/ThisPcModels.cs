using System;
using System.IO;
using System.Windows.Media;

namespace NanoExplorer.Models
{
    /// <summary>“此电脑”视图里“文件夹”分组的一项。</summary>
    public sealed class ThisPcFolder
    {
        public string Name { get; set; }

        public string Path { get; set; }

        public ImageSource Icon { get; set; }
    }

    /// <summary>
    /// “此电脑”视图里“设备和驱动器”分组的一块磁贴：
    /// 名称 + 盘符图标 + 容量占用条 + “xx GB 可用，共 xx GB”（与资源管理器一致）。
    /// </summary>
    public sealed class DriveTile
    {
        public string Name { get; set; }

        public string Path { get; set; }

        public ImageSource Icon { get; set; }

        public long FreeBytes { get; set; }

        public long TotalBytes { get; set; }

        /// <summary>已用百分比（0~100），用于占用条。</summary>
        public double UsagePercent { get; set; }

        /// <summary>占用是否超过 90%（占用条转红提醒清理）。</summary>
        public bool IsCritical { get; set; }

        /// <summary>“31.6 GB 可用，共 149 GB”。</summary>
        public string UsageText { get; set; }

        public bool HasUsage { get; set; }

        public static DriveTile FromDrive(DriveInfo drive)
        {
            string root = drive.Name;
            string letter = root.TrimEnd('\\');

            string label = null;
            try { label = drive.VolumeLabel; }
            catch (Exception) { }

            string name = string.IsNullOrWhiteSpace(label)
                ? (drive.DriveType == DriveType.Network ? "网络驱动器" : "本地磁盘") + " (" + letter + ")"
                : label.Trim() + " (" + letter + ")";

            var tile = new DriveTile
            {
                Name = name,
                Path = root,
                Icon = Services.ShellIconProvider.GetPathIcon(root, 32)
            };

            try
            {
                if (drive.IsReady)
                {
                    long total = drive.TotalSize;
                    long free = drive.TotalFreeSpace;

                    tile.TotalBytes = total;
                    tile.FreeBytes = free;
                    tile.HasUsage = total > 0;
                    tile.UsagePercent = total > 0
                        ? Math.Max(0, Math.Min(100, (total - free) * 100.0 / total))
                        : 0;
                    tile.IsCritical = tile.UsagePercent >= 90;

                    tile.UsageText = Capacity.Format(free) + " 可用，共 " + Capacity.Format(total);
                }
                else
                {
                    tile.UsageText = "未就绪";
                }
            }
            catch (Exception)
            {
                tile.UsageText = "未就绪";
            }

            return tile;
        }
    }

    /// <summary>容量显示：对齐资源管理器的取舍习惯（149 GB / 31.6 GB / 453 GB）。</summary>
    public static class Capacity
    {
        public static string Format(long bytes)
        {
            if (bytes <= 0) return "0 GB";

            double gb = bytes / 1024.0 / 1024.0 / 1024.0;

            if (gb >= 1)
            {
                if (gb >= 100) return Math.Round(gb).ToString("F0") + " GB";
                if (gb >= 10) return Trim(gb.ToString("F1")) + " GB";
                return Trim(gb.ToString("F2")) + " GB";
            }

            double mb = bytes / 1024.0 / 1024.0;
            if (mb >= 1) return Trim(mb.ToString("F0")) + " MB";
            return Math.Max(1, Math.Round(bytes / 1024.0)).ToString("F0") + " KB";
        }

        private static string Trim(string value)
        {
            if (value.EndsWith(".00", StringComparison.Ordinal))
                return value.Substring(0, value.Length - 3);
            if (value.EndsWith("0", StringComparison.Ordinal) && value.IndexOf('.') >= 0)
                return value.Substring(0, value.Length - 1);
            return value;
        }
    }
}
