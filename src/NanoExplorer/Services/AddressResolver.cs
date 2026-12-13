using System;
using System.IO;

namespace NanoExplorer.Services
{
    public enum AddressKind
    {
        /// <summary>存在的文件夹，应在本标签内导航。</summary>
        Folder,

        /// <summary>存在的文件，交给系统默认程序打开。</summary>
        File,

        /// <summary>虚拟文件夹（"::{CLSID}"、"shell:..."），交给 Shell 解析。</summary>
        Virtual,

        /// <summary>无法识别的输入，保持当前位置并提示。</summary>
        Invalid
    }

    public sealed class AddressResult
    {
        public AddressKind Kind { get; set; }
        public string Target { get; set; }
        public string Message { get; set; }
    }

    /// <summary>
    /// 地址栏输入的解析与校验。
    ///
    /// 存在的意义：Shell 的 SHParseDisplayName 对不存在的路径会做"尽力解析"，
    /// 结果是用户打错一个字母，视图却跳到了别的目录（甚至上一级），
    /// 看起来像"输入无效但界面偷偷跳走了"。这里先把文件系统路径用
    /// Directory.Exists / File.Exists 判定，只有真正存在才放行；
    /// 不存在的路径一律停留在原地并给出明确提示。
    /// </summary>
    public static class AddressResolver
    {
        public static AddressResult Resolve(string raw, string currentFolder)
        {
            string input = Normalize(raw);
            if (input.Length == 0)
                return Invalid("请输入要打开的文件夹路径");

            // Shell 命名空间：:: 开头的 CLSID、shell: 开头的已知文件夹
            if (input.StartsWith("::", StringComparison.Ordinal) ||
                input.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            {
                return new AddressResult { Kind = AddressKind.Virtual, Target = input };
            }

            // 允许直接输入"此电脑""桌面""下载"这类友好名称
            string known = MapWellKnownFolder(input);
            if (known != null)
            {
                return new AddressResult { Kind = AddressKind.Virtual, Target = known };
            }

            // 非法分隔符组合（例如 C::\ ），必须先拦下，
            // 否则会落到 Shell 的宽松解析上，跳到一个莫名其妙的位置。
            if (input.IndexOf("::", StringComparison.Ordinal) > 0 || input.IndexOf(":\\\\", StringComparison.Ordinal) > 0)
                return Invalid("路径格式不正确：" + input);

            if (input.StartsWith("\\\\", StringComparison.Ordinal))
            {
                if (Directory.Exists(input)) return Folder(input);
                if (File.Exists(input)) return FileResult(input);
                return Invalid("找不到“" + input + "”，请检查网络位置是否可访问");
            }

            if (LooksLikeDrivePath(input))
            {
                string path = input.Length == 2 ? input + "\\" : input;
                if (Directory.Exists(path)) return Folder(path);
                if (File.Exists(path)) return FileResult(path);
                return Invalid("找不到“" + input + "”，请检查路径是否正确");
            }

            // 相对路径：按当前所在目录解析，与资源管理器行为一致
            if (!string.IsNullOrEmpty(currentFolder) && IsFileSystemFolder(currentFolder))
            {
                string combined = null;
                try
                {
                    combined = Path.GetFullPath(Path.Combine(currentFolder, input));
                }
                catch (Exception) { }

                if (!string.IsNullOrEmpty(combined))
                {
                    if (Directory.Exists(combined)) return Folder(combined);
                    if (File.Exists(combined)) return FileResult(combined);
                }
            }

            return Invalid("找不到“" + input + "”，请检查路径是否正确");
        }

        /// <summary>去掉引号、展开环境变量、统一分隔符。</summary>
        private static string Normalize(string raw)
        {
            string s = (raw ?? string.Empty).Trim();
            if (s.Length == 0) return s;

            if (s.Length > 1 &&
                ((s[0] == '"' && s[s.Length - 1] == '"') ||
                 (s[0] == '\'' && s[s.Length - 1] == '\'')))
            {
                s = s.Substring(1, s.Length - 2).Trim();
            }

            try
            {
                s = Environment.ExpandEnvironmentVariables(s);
            }
            catch (Exception) { }

            if (!s.StartsWith("::", StringComparison.Ordinal) &&
                !s.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            {
                s = s.Replace('/', '\\');
            }

            return s.Trim();
        }

        /// <summary>把常见的友好名称映射到 shell: 已知文件夹（不受系统语言影响）。</summary>
        private static string MapWellKnownFolder(string input)
        {
            switch (input.ToLowerInvariant())
            {
                case "此电脑":
                case "我的电脑":
                case "计算机":
                case "this pc":
                case "my computer":
                    return "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}";
                case "桌面":
                case "desktop":
                    return "shell:Desktop";
                case "下载":
                case "downloads":
                    return "shell:Downloads";
                case "文档":
                case "documents":
                    return "shell:Personal";
                case "图片":
                case "pictures":
                    return "shell:My Pictures";
                case "音乐":
                case "music":
                    return "shell:My Music";
                case "视频":
                case "videos":
                    return "shell:My Video";
                case "回收站":
                case "recycle bin":
                    return "shell:RecycleBinFolder";
                default:
                    return null;
            }
        }

        private static bool LooksLikeDrivePath(string s)        {
            return s.Length >= 2 && char.IsLetter(s[0]) && s[1] == ':';
        }

        private static bool IsFileSystemFolder(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (path.StartsWith("\\\\", StringComparison.Ordinal)) return true;
            return path.Length > 1 && path[1] == ':' && path[0] != ':';
        }

        private static AddressResult Folder(string path)
        {
            return new AddressResult { Kind = AddressKind.Folder, Target = path };
        }

        private static AddressResult FileResult(string path)
        {
            return new AddressResult { Kind = AddressKind.File, Target = path };
        }

        private static AddressResult Invalid(string message)
        {
            return new AddressResult { Kind = AddressKind.Invalid, Message = message };
        }
    }
}
