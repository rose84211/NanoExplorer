using System.Collections.Generic;
using System.Runtime.Serialization;

namespace NanoExplorer.Models
{
    [DataContract]
    public class BookmarkItem
    {
        [DataMember(Name = "name")]
        public string Name { get; set; }

        [DataMember(Name = "path")]
        public string Path { get; set; }

        public BookmarkItem() { }

        public BookmarkItem(string name, string path)
        {
            Name = name;
            Path = path;
        }
    }

    [DataContract]
    public class AppSettings
    {
        [DataMember(Name = "theme")]
        public string Theme { get; set; }

        [DataMember(Name = "doubleClickBlankToGoUp")]
        public bool DoubleClickBlankToGoUp { get; set; }

        [DataMember(Name = "bookmarks")]
        public List<BookmarkItem> Bookmarks { get; set; }

        [DataMember(Name = "lastPath")]
        public string LastPath { get; set; }

        [DataMember(Name = "windowWidth")]
        public double WindowWidth { get; set; }

        [DataMember(Name = "windowHeight")]
        public double WindowHeight { get; set; }

        [DataMember(Name = "windowMaximized")]
        public bool WindowMaximized { get; set; }

        /// <summary>是否已把"双击文件夹"的默认动作接到本程序。</summary>
        [DataMember(Name = "takeoverEnabled")]
        public bool TakeoverEnabled { get; set; }

        /// <summary>首次运行的接管引导是否已经问过（问过就不再弹，避免每次启动都打扰）。</summary>
        [DataMember(Name = "takeoverPromptAnswered")]
        public bool TakeoverPromptAnswered { get; set; }

        [DataMember(Name = "startWithWindows")]
        public bool StartWithWindows { get; set; }

        /// <summary>左侧导航窗格是否展开。可空：老配置里没有这个字段，按展开处理。</summary>
        [DataMember(Name = "showNavPane")]
        public bool? ShowNavPane { get; set; }

        /// <summary>
        /// 界面字号缩放系数（1.0 = 基准）。0 或缺失表示用默认值，
        /// 具体见 Services/Typography.Normalize。
        /// </summary>
        [DataMember(Name = "fontScale")]
        public double FontScale { get; set; }

        /// <summary>
        /// 文件区查看方式（"mediumIcons" / "details" …）。所有目录共用一份，
        /// 与资源管理器的"应用到所有文件夹"一个意思。缺失时按中图标处理。
        /// </summary>
        [DataMember(Name = "viewMode")]
        public string ViewMode { get; set; }

        /// <summary>
        /// 是否接管"别的程序弹出来的系统资源管理器窗口"（微信的"打开所在文件夹"、
        /// 浏览器下载完成后的"在文件夹中显示"等）。
        /// 可空：老配置里没有这个字段，按开启处理（这正是用户要的效果）。
        /// </summary>
        [DataMember(Name = "takeOverExplorerWindows")]
        public bool? TakeOverExplorerWindows { get; set; }

        /// <summary>缺省视为开启。</summary>
        public bool ShouldTakeOverExplorerWindows
        {
            get { return TakeOverExplorerWindows != false; }
        }

        /// <summary>
        /// 别家程序弹出"打开/保存"对话框时，切回本程序（或任意资源管理器窗口）
        /// 就把对话框带过去。可空：老配置里没有这个字段，按开启处理。
        /// </summary>
        [DataMember(Name = "syncFileDialogs")]
        public bool? SyncFileDialogs { get; set; }

        /// <summary>缺省视为开启。</summary>
        public bool ShouldSyncFileDialogs
        {
            get { return SyncFileDialogs != false; }
        }

        /// <summary>
        /// 关窗口时是否躲进托盘继续在后台跑。
        /// 接管系统资源管理器窗口靠的是本进程里的钩子，进程退出了就不生效，
        /// 所以缺省是"关窗不退出"。
        /// </summary>
        [DataMember(Name = "closeToTray")]
        public bool? CloseToTray { get; set; }

        /// <summary>缺省视为开启。</summary>
        public bool ShouldCloseToTray
        {
            get { return CloseToTray != false; }
        }

        /// <summary>
        /// 是否把运行日志（app.log / error.log）写进配置目录。可空：老配置里没有这个字段，
        /// 默认关闭 —— 日常使用不产生日志，免得安装目录里的日志文件越写越大；
        /// 排查问题时在设置菜单里打开（诊断模式 /diag 或环境变量仍会强制记录）。
        /// </summary>
        [DataMember(Name = "loggingEnabled")]
        public bool? LoggingEnabled { get; set; }

        /// <summary>缺省视为关闭。</summary>
        public bool ShouldLog
        {
            get { return LoggingEnabled == true; }
        }

        /// <summary>
        /// WPF 渲染模式。"software"（缺省）= 软件渲染，规避部分显卡/驱动上硬件加速
        /// 导致自绘界面（标签栏、导航树、工具栏等）不显示的问题，跨机器开箱即用；
        /// "hardware" = 使用系统默认（硬件加速），性能略好但可能存在兼容问题。
        /// 由 RenderModeHelper 在窗口创建时应用，改后需重启程序；命令行 /hw 可临时覆盖。
        /// </summary>
        [DataMember(Name = "renderMode")]
        public string RenderMode { get; set; }

        public AppSettings()
        {
            Theme = "Light";
            DoubleClickBlankToGoUp = true;
            Bookmarks = new List<BookmarkItem>();
            WindowWidth = 1080;
            WindowHeight = 700;
            ShowNavPane = true;
            FontScale = 0.0;
            ViewMode = "mediumIcons";
            RenderMode = "software";
        }
    }
}
