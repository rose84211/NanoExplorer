using System;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using NanoExplorer.Models;

namespace NanoExplorer.Services
{
    /// <summary>设置与收藏的读写。位置：%APPDATA%\NanoExplorer\settings.json</summary>
    public static class SettingsStore
    {
        public static string ConfigDirectory
        {
            get
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "NanoExplorer");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                return dir;
            }
        }

        public static string SettingsPath
        {
            get { return Path.Combine(ConfigDirectory, "settings.json"); }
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
