using System;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace NanoExplorerSetup
{
    /// <summary>卸载窗口：先用一句话问清楚要不要保留配置，再执行卸载。</summary>
    internal sealed class UninstallForm : Form
    {
        private readonly Label _statusLabel;
        private readonly Button _closeButton;
        private bool _started;
        private bool _busy;

        public UninstallForm()
        {
            Text = "卸载 NanoExplorer";
            ClientSize = new Size(470, 150);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.White;
            Font = new Font("Microsoft YaHei UI", 9F);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch (Exception) { }

            var title = new Label
            {
                Text = "正在卸载 NanoExplorer ...",
                Font = new Font("Microsoft YaHei UI", 12F, FontStyle.Bold),
                ForeColor = Color.FromArgb(24, 28, 36),
                AutoSize = true,
                Location = new Point(24, 22)
            };
            Controls.Add(title);

            _statusLabel = new Label
            {
                Text = string.Empty,
                ForeColor = Color.FromArgb(110, 118, 130),
                AutoSize = true,
                Location = new Point(26, 64)
            };
            Controls.Add(_statusLabel);

            _closeButton = new Button
            {
                Text = "关闭",
                Location = new Point(360, 104),
                Size = new Size(86, 30),
                FlatStyle = FlatStyle.System,
                Enabled = false
            };
            _closeButton.Click += delegate { Close(); };
            Controls.Add(_closeButton);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);

            if (_started) return;
            _started = true;

            string dir = SetupCore.GetInstalledDirectory();

            DialogResult answer = MessageBox.Show(this,
                "确定要卸载 NanoExplorer 吗？\n\n" +
                "「是」：卸载程序，保留配置文件（settings.json）\n" +
                "「否」：卸载程序，并删除全部配置\n" +
                "「取消」：不卸载\n\n" +
                "安装目录：" + dir,
                "卸载 NanoExplorer",
                MessageBoxButtons.YesNoCancel,
                MessageBoxIcon.Question);
            if (answer == DialogResult.Cancel)
            {
                Close();
                return;
            }

            bool deleteConfig = answer == DialogResult.No;
            _busy = true;
            _statusLabel.Text = "准备卸载 ...";

            var thread = new Thread(delegate ()
            {
                SetupResult result = SetupCore.Uninstall(dir, deleteConfig,
                    delegate (string message)
                    {
                        try { BeginInvoke((Action)delegate { _statusLabel.Text = message; }); }
                        catch (Exception) { }
                    });

                try { BeginInvoke((Action)delegate { OnUninstallFinished(result); }); }
                catch (Exception) { }
            });
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        private void OnUninstallFinished(SetupResult result)
        {
            _busy = false;
            _closeButton.Enabled = true;

            if (!result.Success)
            {
                _statusLabel.Text = "卸载未完成";
                MessageBox.Show(this, result.Error ?? "卸载失败。", "卸载 NanoExplorer",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            string message = "NanoExplorer 已卸载。";
            if (!string.IsNullOrEmpty(result.Warning))
            {
                message += "\n\n以下步骤未完全成功：\n· " + result.Warning;
            }
            MessageBox.Show(this, message, "卸载 NanoExplorer",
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
