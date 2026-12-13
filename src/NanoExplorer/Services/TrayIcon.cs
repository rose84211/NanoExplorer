using System;
using System.Drawing;
using System.IO;
using System.Windows;

namespace NanoExplorer.Services
{
    /// <summary>
    /// 托盘图标 / 右键菜单。
    ///
    /// 为什么需要它：接管系统资源管理器窗口靠的是本进程里的 WinEvent 钩子，
    /// 进程一退出钩子就没了。以前关掉窗口 = 进程结束 = 接管失效，
    /// 于是"Win+E"、"微信点文件"又回到系统资源管理器，看起来像功能没做。
    /// 现在关窗默认躲进托盘，钩子继续在后台待命。
    /// </summary>
    public sealed class TrayIcon : IDisposable
    {
        private System.Windows.Forms.NotifyIcon _icon;
        private System.Windows.Forms.ContextMenuStrip _menu;
        private System.Windows.Forms.ToolStripMenuItem _takeoverItem;
        private Icon _ownedIcon;
        private bool _balloonShown;

        /// <summary>双击托盘 / 菜单"打开窗口"。</summary>
        public event Action ShowRequested;

        /// <summary>菜单"退出"：真的结束进程。</summary>
        public event Action ExitRequested;

        /// <summary>菜单"接管系统文件管理器窗口"被点。</summary>
        public event Action TakeoverToggleRequested;

        public bool IsVisible
        {
            get { return _icon != null && _icon.Visible; }
        }

        public void Show()
        {
            if (_icon != null)
            {
                _icon.Visible = true;
                return;
            }

            _menu = new System.Windows.Forms.ContextMenuStrip();

            var open = new System.Windows.Forms.ToolStripMenuItem("打开主窗口");
            open.Font = new Font(open.Font, System.Drawing.FontStyle.Bold);
            open.Click += (s, e) => Raise(ShowRequested);
            _menu.Items.Add(open);

            _menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());

            _takeoverItem = new System.Windows.Forms.ToolStripMenuItem("接管系统文件管理器窗口")
            {
                CheckOnClick = false
            };
            _takeoverItem.Click += (s, e) => Raise(TakeoverToggleRequested);
            _menu.Items.Add(_takeoverItem);

            _menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());

            var exit = new System.Windows.Forms.ToolStripMenuItem("退出 NanoExplorer");
            exit.Click += (s, e) => Raise(ExitRequested);
            _menu.Items.Add(exit);

            _ownedIcon = LoadIcon();

            _icon = new System.Windows.Forms.NotifyIcon
            {
                Icon = _ownedIcon,
                Text = "NanoExplorer",
                Visible = true,
                ContextMenuStrip = _menu
            };

            _icon.DoubleClick += (s, e) => Raise(ShowRequested);
        }

        public void Hide()
        {
            if (_icon == null) return;
            _icon.Visible = false;
        }

        /// <summary>同步菜单里的勾选状态。</summary>
        public void SetTakeoverChecked(bool value)
        {
            if (_takeoverItem == null) return;

            _takeoverItem.Checked = value;
            _takeoverItem.Text = value
                ? "接管系统文件管理器窗口（已开启）"
                : "接管系统文件管理器窗口（已关闭）";
        }

        /// <summary>第一次躲进托盘时提示一次，别每次关窗都弹。</summary>
        public void ShowBackgroundHint()
        {
            if (_balloonShown || _icon == null) return;
            _balloonShown = true;

            try
            {
                _icon.ShowBalloonTip(4000, "NanoExplorer 仍在后台运行",
                    "Win+E、微信“打开所在文件夹”会继续接管。右键托盘图标可以真正退出。",
                    System.Windows.Forms.ToolTipIcon.Info);
            }
            catch (Exception) { }
        }

        private static Icon LoadIcon()
        {
            try
            {
                Stream stream = Application.GetResourceStream(
                    new Uri("pack://application:,,,/Assets/app.ico"))?.Stream;

                if (stream != null)
                {
                    using (stream)
                    {
                        return new Icon(stream);
                    }
                }
            }
            catch (Exception) { }

            // 资源读不到就退回系统图标，别为了一个图标让托盘起不来
            return SystemIcons.Application;
        }

        private static void Raise(Action handler)
        {
            if (handler == null) return;

            try { handler(); }
            catch (Exception ex) { App.Diag("托盘菜单出错: " + ex.Message); }
        }

        public void Dispose()
        {
            if (_icon != null)
            {
                try
                {
                    _icon.Visible = false;
                    _icon.Dispose();
                }
                catch (Exception) { }

                _icon = null;
            }

            if (_menu != null)
            {
                try { _menu.Dispose(); }
                catch (Exception) { }
                _menu = null;
            }

            if (_ownedIcon != null)
            {
                try { _ownedIcon.Dispose(); }
                catch (Exception) { }
                _ownedIcon = null;
            }
        }
    }
}
