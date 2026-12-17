using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization.Json;
using NanoExplorer.Models;

namespace NanoExplorer.Services
{
    /// <summary>
    /// 设置与收藏的读写。位置：程序所在目录（安装目录 / 便携目录）下的 settings.json，
    /// 配置、日志都跟着程序目录走，整个目录拷走或卸载时一并处理。
    /// 程序目录写不进去（例如手动解压进了 Program Files）才退回 %APPDATA%\NanoExplorer。
    /// </summary>
    public static class SettingsStore
    {
        private static readonly object ResolveLock = new object();
        private static string _configDirectory;

        public static string ConfigDirectory
        {
            get
            {
                string dir = _configDirectory;
                if (dir != null && Directory.Exists(dir)) return dir;

                lock (ResolveLock)
                {
                    if (_configDirectory == null) _configDirectory = ResolveConfigDirectory();
                    dir = _configDirectory;
                    try
                    {
                        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    }
                    catch (Exception) { }
                    return dir;
                }
            }
        }

        public static string SettingsPath
        {
            get { return Path.Combine(ConfigDirectory, "settings.json"); }
        }

        /// <summary>
        /// 配置目录优先用程序所在目录（安装目录）。首次从旧版本（配置在 %APPDATA%）升上来时，
        /// 把旧的 settings.json 复制一份过来，旧文件保留当备份，不删。
        /// 旧版留下的 shell-backup.json 不再复制：0.9.39 起程序不写注册表，清理旧版接管项时
        /// 安装目录里没有备份也能按「默认值是不是 NanoExplorerOpen」还原，用不着把旧备份带过来。
        /// 复制失败或程序目录不可写时继续用 %APPDATA%\NanoExplorer，避免看起来像丢配置。
        /// </summary>
        private static string ResolveConfigDirectory()
        {
            string legacy = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "NanoExplorer");

            string appDir = GetApplicationDirectory();
            if (string.IsNullOrEmpty(appDir) || SameDirectory(appDir, legacy)) return legacy;

            if (!IsWritableDirectory(appDir)) return legacy;
            if (!TryMigrateLegacyConfig(appDir, legacy)) return legacy;
            return appDir;
        }

        private static string GetApplicationDirectory()
        {
            try
            {
                string dir = AppDomain.CurrentDomain.BaseDirectory;
                if (!string.IsNullOrEmpty(dir))
                {
                    string full = Path.GetFullPath(dir).TrimEnd('\\', '/');
                    if (full.Length > 0) return full;
                }
            }
            catch (Exception) { }

            try
            {
                string location = Assembly.GetExecutingAssembly().Location;
                if (!string.IsNullOrEmpty(location))
                {
                    string dir = Path.GetDirectoryName(location);
                    if (!string.IsNullOrEmpty(dir)) return dir.TrimEnd('\\', '/');
                }
            }
            catch (Exception) { }

            return null;
        }

        private static bool IsWritableDirectory(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                string probe = Path.Combine(dir, ".nano-write-test-" + Guid.NewGuid().ToString("N") + ".tmp");
                using (File.Create(probe)) { }
                File.Delete(probe);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryMigrateLegacyConfig(string appDir, string legacyDir)
        {
            try
            {
                foreach (string name in new[] { "settings.json" })
                {
                    string target = Path.Combine(appDir, name);
                    string source = Path.Combine(legacyDir, name);
                    if (File.Exists(target) || !File.Exists(source)) continue;
                    File.Copy(source, target, false);
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool SameDirectory(string a, string b)
        {
            try
            {
                return string.Equals(
                    Path.GetFullPath(a).TrimEnd('\\', '/'),
                    Path.GetFullPath(b).TrimEnd('\\', '/'),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static AppSettings Load()
        {
            try
            {
                if (!File.Exists(SettingsPath)) return CreateDefault();

                using (var stream = File.OpenRead(SettingsPath))
                {
                    var serializer = new DataContractJsonSerializer(typeof(AppSettings));
                    var settings = serializer.ReadObject(stream) as AppSettings;
                    if (settings == null) return CreateDefault();
                    if (settings.Bookmarks == null) settings.Bookmarks = CreateDefault().Bookmarks;

                    // 旧版本把"此电脑"当成收藏项，现在它是导航树根节点，读入时清掉避免重复。
                    settings.Bookmarks = settings.Bookmarks
                        .Where(b => b != null && !NavTreeBuilder.IsThisPcPath(b.Path))
                        .ToList();
                    return settings;
                }
            }
            catch (Exception)
            {
                // 配置损坏时退回默认值，不阻断启动。
                return CreateDefault();
            }
        }

        public static void Save(AppSettings settings)
        {
            if (settings == null) return;
            try
            {
                string temp = SettingsPath + ".tmp";
                using (var stream = File.Create(temp))
                {
                    var serializer = new DataContractJsonSerializer(typeof(AppSettings));
                    serializer.WriteObject(stream, settings);
                }
                if (File.Exists(SettingsPath)) File.Delete(SettingsPath);
                File.Move(temp, SettingsPath);
            }
            catch (Exception)
            {
                // 保存失败不影响使用。
            }
        }

        /// <summary>首次运行的默认收藏。</summary>
        public static AppSettings CreateDefault()
        {
            var settings = new AppSettings();
            settings.Bookmarks = new[]
            {
                new BookmarkItem("桌面", SpecialFolderPath(Environment.SpecialFolder.Desktop)),
                new BookmarkItem("下载", SpecialFolderPath(Environment.SpecialFolder.UserProfile) == null ? null : Path.Combine(SpecialFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")),
                new BookmarkItem("文档", SpecialFolderPath(Environment.SpecialFolder.MyDocuments)),
                new BookmarkItem("图片", SpecialFolderPath(Environment.SpecialFolder.MyPictures))
            }.Where(b => !string.IsNullOrEmpty(b.Path)).ToList();

            settings.LastPath = NavTreeBuilder.ThisPcPath;
            return settings;
        }

        private static string SpecialFolderPath(Environment.SpecialFolder folder)
        {
            try
            {
                string path = Environment.GetFolderPath(folder);
                return string.IsNullOrEmpty(path) ? null : path;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
