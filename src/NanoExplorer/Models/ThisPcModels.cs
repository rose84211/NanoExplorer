using System;
using System.ComponentModel;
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
    public sealed class DriveTile : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        public string Name { get; set; }

        public string Path { get; set; }

        public ImageSource Icon { get; set; }

        private long _freeBytes;
        public long FreeBytes
        {
            get { return _freeBytes; }
            set { if (_freeBytes != value) { _freeBytes = value; Raise("FreeBytes"); } }
        }

        private long _totalBytes;
        public long TotalBytes
        {
            get { return _totalBytes; }
            set { if (_totalBytes != value) { _totalBytes = value; Raise("TotalBytes"); } }
        }

        private double _usagePercent;

        /// <summary>已用百分比（0~100），用于占用条。</summary>
        public double UsagePercent
        {
            get { return _usagePercent; }
            set { if (Math.Abs(_usagePercent - value) > 0.0001) { _usagePercent = value; Raise("UsagePercent"); } }
        }

        private bool _isCritical;

        /// <summary>占用是否超过 90%（占用条转红提醒清理）。</summary>
        public bool IsCritical
        {
            get { return _isCritical; }
            set { if (_isCritical != value) { _isCritical = value; Raise("IsCritical"); } }
        }

        private string _usageText;

        /// <summary>“31.6 GB 可用，共 149 GB”。</summary>
        public string UsageText
        {
            get { return _usageText; }
            set { if (!string.Equals(_usageText, value, StringComparison.Ordinal)) { _usageText = value; Raise("UsageText"); } }
        }

        private bool _hasUsage;

        public bool HasUsage
        {
            get { return _hasUsage; }
            set { if (_hasUsage != value) { _hasUsage = value; Raise("HasUsage"); } }
        }

        private void Raise(string propertyName)
        {
            PropertyChangedEventHandler handler = PropertyChanged;
            if (handler != null) handler(this, new PropertyChangedEventArgs(propertyName));
        }

        /// <summary>
        /// 盘符集合没变、只是容量变了时，把新读到的容量写进这块磁贴（触发属性通知，
        /// 界面原地刷新，选中项和滚动位置都不动）。
        /// </summary>
        public void UpdateCapacityFrom(DriveTile other)
        {
            if (other == null) return;

            HasUsage = other.HasUsage;
            TotalBytes = other.TotalBytes;
            FreeBytes = other.FreeBytes;
            UsagePercent = other.UsagePercent;
            IsCritical = other.IsCritical;
            UsageText = other.UsageText;
        }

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

            tile.ApplyCapacity(drive);
            return tile;
        }

        /// <summary>
        /// 由外壳枚举结果生成磁贴：
        ///  - 盘符：名称/图标来自外壳（和资源管理器一致），容量再问 DriveInfo 读；
        ///  - 便携设备（手机/相机，MTP）：没有盘符也没有容量，只显示图标和名称。
        /// </summary>
        public static DriveTile FromShellEntry(Interop.ShellEntry entry)
        {
            var tile = new DriveTile
            {
                Name = entry.Name,
                Path = entry.Path,
                Icon = entry.IconTile
            };

            if (entry.IsFileSystem)
            {
                try
                {
                    tile.ApplyCapacity(new DriveInfo(entry.Path));
                }
                catch (Exception)
                {
                    tile.UsageText = "未就绪";
                }
            }
            else
            {
                // 便携设备没有"可用/共多少 GB"这一说：不画占用条，写一行说明
                tile.HasUsage = false;
                tile.UsageText = "便携设备";
            }

            return tile;
        }

        private void ApplyCapacity(DriveInfo drive)
        {
            try
            {
                if (drive.IsReady)
                {
                    long total = drive.TotalSize;
                    long free = drive.TotalFreeSpace;

                    TotalBytes = total;
                    FreeBytes = free;
                    HasUsage = total > 0;
                    UsagePercent = total > 0
                        ? Math.Max(0, Math.Min(100, (total - free) * 100.0 / total))
                        : 0;
                    IsCritical = UsagePercent >= 90;

                    UsageText = Capacity.Format(free) + " 可用，共 " + Capacity.Format(total);
                }
                else
                {
                    UsageText = "未就绪";
                }
            }
            catch (Exception)
            {
                UsageText = "未就绪";
            }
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
