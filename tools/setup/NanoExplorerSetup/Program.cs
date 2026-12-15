using System;
using System.IO;
using System.Windows.Forms;

namespace NanoExplorerSetup
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            SetupOptions options = SetupOptions.Parse(args);

            if (options.Silent)
            {
                return RunSilent(options);
            }

            if (options.Uninstall)
            {
                Application.Run(new UninstallForm());
                return 0;
            }

            Application.Run(new InstallForm());
            return 0;
        }

        /// <summary>
        /// 静默模式（/silent）：脚本、批量部署用。
        ///   安装：Setup.exe /silent [/dir=目录] [/autostart] [/no-launch] [/no-shortcuts]
        ///   卸载：Setup.exe /uninstall /silent [/dir=目录] [/keepconfig]
        /// </summary>
        private static int RunSilent(SetupOptions options)
        {
            try
            {
                if (options.Uninstall)
                {
                    string dir = options.HasDir && SetupCore.NormalizeDirectory(options.TargetDir) != null
                        ? SetupCore.NormalizeDirectory(options.TargetDir)
                        : SetupCore.GetInstalledDirectory();
                    SetupResult result = SetupCore.Uninstall(dir, !options.KeepConfig, null);
                    return result.Success ? 0 : 1;
                }

                string target = options.HasDir
                    ? SetupCore.NormalizeDirectory(options.TargetDir)
                    : SetupCore.DefaultTargetDirectory;
                if (target == null) return 2;

                SetupResult install = SetupCore.Install(
                    target,
                    options.AutoStart,
                    !options.NoShortcuts,
                    !options.NoShortcuts,
                    !options.NoShortcuts,
                    !options.NoLaunch,
                    null);
                return install.Success ? 0 : 1;
            }
            catch (Exception)
            {
                return 1;
            }
        }

        /// <summary>取安装包里内嵌的主程序大小，供界面显示。</summary>
        public static string PayloadSizeText()
        {
            try
            {
                using (Stream s = typeof(Program).Assembly.GetManifestResourceStream("NanoExplorer.exe"))
                {
                    if (s == null) return string.Empty;
                    double kb = s.Length / 1024.0;
                    return kb >= 1024 ? (kb / 1024.0).ToString("0.0") + " MB" : kb.ToString("0") + " KB";
                }
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }
    }
}
