using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace NanoExplorerSetup
{
    internal sealed class InstallForm : Form
    {
        private readonly TextBox _dirBox;
        private readonly Button _browseButton;
        private readonly CheckBox _autoStartCheck;
        private readonly CheckBox _desktopCheck;
        private readonly CheckBox _startMenuCheck;
        private readonly CheckBox _launchCheck;
        private readonly Button _installButton;
        private readonly Button _cancelButton;
        private readonly Label _statusLabel;

        private bool _busy;

        public InstallForm()
        {
            string version = SetupCore.Version;

            Text = "NanoExplorer " + version + " 安装";
            ClientSize = new Size(552, 392);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.White;
            Font = new Font("Microsoft YaHei UI", 9F);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch (Exception) { }

            var title = new Label
            {
                Text = "安装 NanoExplorer",
                Font = new Font("Microsoft YaHei UI", 16F, FontStyle.Bold),
                ForeColor = Color.FromArgb(24, 28, 36),
                AutoSize = true,
                Location = new Point(28, 22)
            };
            Controls.Add(title);

            var subtitle = new Label
            {
                Text = "版本 " + version + " · 多标签文件管理器 · 安装包 " + Program.PayloadSizeText(),
                ForeColor = Color.FromArgb(110, 118, 130),
                AutoSize = true,
                Location = new Point(30, 66)
            };
            Controls.Add(subtitle);

            var divider = new Panel
            {
                Location = new Point(28, 96),
                Size = new Size(496, 1),
                BackColor = Color.FromArgb(228, 231, 236)
            };
            Controls.Add(divider);

            var dirLabel = new Label
            {
                Text = "安装目录：",
                AutoSize = true,
                Location = new Point(28, 114)
            };
            Controls.Add(dirLabel);

            // 升级时默认装回原来的目录；没装过就用默认目录（不是安装程序自己所在的目录）
            string initialDir = SetupCore.GetRegisteredInstallDirectory() ?? SetupCore.DefaultTargetDirectory;

            _dirBox = new TextBox
            {
                Location = new Point(28, 140),
                Size = new Size(408, 26),
                Text = initialDir
            };
            Controls.Add(_dirBox);

            _browseButton = new Button
            {
                Text = "浏览...",
                Location = new Point(444, 138),
                Size = new Size(80, 30),
                FlatStyle = FlatStyle.System
            };
            _browseButton.Click += BrowseButton_Click;
            Controls.Add(_browseButton);

            _autoStartCheck = new CheckBox
            {
                Text = "开机时自动启动 NanoExplorer",
                AutoSize = true,
                Location = new Point(30, 188),
                Checked = SetupCore.IsAutoStartEnabled
            };
            Controls.Add(_autoStartCheck);

            _desktopCheck = new CheckBox
            {
                Text = "创建桌面快捷方式",
                AutoSize = true,
                Location = new Point(30, 216),
                Checked = true
            };
            Controls.Add(_desktopCheck);

            _startMenuCheck = new CheckBox
            {
                Text = "创建开始菜单快捷方式",
                AutoSize = true,
                Location = new Point(30, 244),
                Checked = true
            };
            Controls.Add(_startMenuCheck);

            _launchCheck = new CheckBox
            {
                Text = "安装完成后启动 NanoExplorer",
                AutoSize = true,
                Location = new Point(30, 272),
                Checked = true
            };
            Controls.Add(_launchCheck);

            var note = new Label
            {
                Text = "配置文件（settings.json）、收藏与日志都保存在安装目录里，\n卸载或把整个目录拷走时跟着一起走。",
                ForeColor = Color.FromArgb(110, 118, 130),
                Font = new Font("Microsoft YaHei UI", 8.5F),
                AutoSize = true,
                Location = new Point(30, 308)
            };
            Controls.Add(note);

            _statusLabel = new Label
            {
                Text = string.Empty,
                ForeColor = Color.FromArgb(90, 98, 110),
                AutoSize = false,
                Location = new Point(28, 356),
                Size = new Size(280, 22)
            };
            Controls.Add(_statusLabel);

            _installButton = new Button
            {
                Text = "安装",
                Location = new Point(332, 350),
                Size = new Size(92, 32),
                FlatStyle = FlatStyle.System
            };
            _installButton.Click += InstallButton_Click;
            Controls.Add(_installButton);

            _cancelButton = new Button
            {
                Text = "取消",
                Location = new Point(432, 350),
                Size = new Size(92, 32),
                FlatStyle = FlatStyle.System
            };
            _cancelButton.Click += delegate { Close(); };
            Controls.Add(_cancelButton);

            AcceptButton = _installButton;
            CancelButton = _cancelButton;
        }

        private void BrowseButton_Click(object sender, EventArgs e)
        {
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = "选择 NanoExplorer 的安装目录";
                dlg.ShowNewFolderButton = true;
                string current = SetupCore.NormalizeDirectory(_dirBox.Text) ?? SetupCore.DefaultTargetDirectory;
                if (Directory.Exists(current)) dlg.SelectedPath = current;
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    _dirBox.Text = dlg.SelectedPath;
                }
            }
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            _dirBox.Enabled = !busy;
            _browseButton.Enabled = !busy;
            _autoStartCheck.Enabled = !busy;
            _desktopCheck.Enabled = !busy;
            _startMenuCheck.Enabled = !busy;
            _launchCheck.Enabled = !busy;
            _installButton.Enabled = !busy;
            _cancelButton.Enabled = !busy;
            _installButton.Text = busy ? "正在安装..." : "安装";
            UseWaitCursor = busy;
        }

        private void InstallButton_Click(object sender, EventArgs e)
        {
            if (_busy) return;

            string target = SetupCore.NormalizeDirectory(_dirBox.Text);
            if (target == null)
            {
                MessageBox.Show(this, "请填写有效的安装目录（不能是磁盘根目录）。", "NanoExplorer 安装",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                _dirBox.Focus();
                return;
            }
            _dirBox.Text = target;

            bool autoStart = _autoStartCheck.Checked;
            bool desktop = _desktopCheck.Checked;
            bool startMenu = _startMenuCheck.Checked;
            bool launch = _launchCheck.Checked;

            SetBusy(true);
            _statusLabel.Text = "准备安装 ...";

            var thread = new Thread(delegate ()
            {
                SetupResult result = SetupCore.Install(
                    target, autoStart, desktop, startMenu, true, launch,
                    delegate (string message)
                    {
                        try { BeginInvoke((Action)delegate { _statusLabel.Text = message; }); }
                        catch (Exception) { }
                    });

                try { BeginInvoke((Action)delegate { OnInstallFinished(result, target); }); }
                catch (Exception) { }
            });
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        private void OnInstallFinished(SetupResult result, string target)
        {
            SetBusy(false);

            if (!result.Success)
            {
                _statusLabel.Text = "安装未完成";
                MessageBox.Show(this, result.Error ?? "安装失败。", "NanoExplorer 安装",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            string message = "NanoExplorer 已安装到：\n" + target +
                             "\n\n配置文件和日志也保存在这个目录里。" +
                             "\n可在「设置 → 应用」或控制面板的已安装程序里卸载。";
            if (!string.IsNullOrEmpty(result.Warning))
            {
                message += "\n\n以下步骤未完全成功：\n· " + result.Warning;
            }

            MessageBox.Show(this, message, "NanoExplorer 安装",
                MessageBoxButtons.OK,
                string.IsNullOrEmpty(result.Warning) ? MessageBoxIcon.Information : MessageBoxIcon.Warning);

            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_busy)
            {
                e.Cancel = true;
                return;
            }
            base.OnFormClosing(e);
        }
    }
}
