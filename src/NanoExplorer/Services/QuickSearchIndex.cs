using System;
using System.Collections.Generic;
using System.IO;

namespace NanoExplorer.Services
{
    /// <summary>快速搜索里的一行（当前目录下的一个条目）。</summary>
    internal sealed class QuickSearchEntry
    {
        public string Name { get; set; }
        public string FullPath { get; set; }
        public bool IsDirectory { get; set; }

        /// <summary>这一行不是目录里的条目，而是"用户输入的完整路径 → 跳到这儿"。</summary>
        public bool IsPathRow { get; set; }
    }

    /// <summary>一次快速搜索的结果：要么是目录（跳进去），要么是文件（交给默认程序）。</summary>
    internal sealed class QuickSearchResult
    {
        public string Path { get; set; }
        public bool IsDirectory { get; set; }
    }

    /// <summary>
    /// Ctrl+G 快速跳转的匹配逻辑。刻意和界面分开：这里全是纯函数，
    /// 不碰任何 WPF 类型，方便放进独立工程里跑用例（目录里几千项时的
    /// 排序、多关键词、路径识别都靠它）。
    /// </summary>
    internal static class QuickSearchIndex
    {
        /// <summary>一次最多列出的行数。再多也没人看，还拖慢重建。</summary>
        public const int MaxRows = 100;

        /// <summary>
        /// 读取目录下的条目。只取名字和类型，不访问大小/时间 —— 那些属性在
        /// 网络盘上会把一次枚举从毫秒级拖到秒级，而这里用不到。
        /// </summary>
        public static List<QuickSearchEntry> Load(string directory)
        {
            var list = new List<QuickSearchEntry>();

            if (string.IsNullOrEmpty(directory)) return list;

            try
            {
                var info = new DirectoryInfo(directory);
                if (!info.Exists) return list;

                foreach (FileSystemInfo item in info.EnumerateFileSystemInfos())
                {
                    string name = item.Name;
                    if (string.IsNullOrEmpty(name)) continue;

                    bool isDir = (item.Attributes & FileAttributes.Directory) != 0;
                    list.Add(new QuickSearchEntry
                    {
                        Name = name,
                        FullPath = Path.Combine(directory, name),
                        IsDirectory = isDir
                    });

                    // 极端目录（几十万项）不该把内存吃光，也不该让用户等
                    if (list.Count >= 60000) break;
                }
            }
            catch (Exception)
            {
                // 无权限、网络断开、目录已被删 —— 都当作"没有条目"，
                // 界面会显示"没有匹配项"，用户还能继续输入路径直接跳。
            }

            list.Sort((a, b) =>
            {
                if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });

            return list;
        }

        /// <summary>
        /// 按查询词过滤并排序。空格分隔的多个词要求"全部命中"（顺序无关），
        /// 和 Listary 的习惯一致：输入 <c>报 27</c> 能命中「报表2027.xlsx」。
        /// </summary>
        public static List<QuickSearchEntry> Filter(
            IList<QuickSearchEntry> entries, string query, int maxRows)
        {
            var result = new List<QuickSearchEntry>();
            if (entries == null || entries.Count == 0) return result;
            if (maxRows <= 0) maxRows = MaxRows;

            string trimmed = (query ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                // 空查询：直接给排在最前面的那些（目录优先），用户按回车就能进第一个
                int take = Math.Min(maxRows, entries.Count);
                for (int i = 0; i < take; i++) result.Add(entries[i]);
                return result;
            }

            string[] tokens = trimmed.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0) tokens = new[] { trimmed };

            var scored = new List<KeyValuePair<int, QuickSearchEntry>>();

            for (int i = 0; i < entries.Count; i++)
            {
                QuickSearchEntry entry = entries[i];
                int score = Score(entry, tokens);
                if (score < 0) continue;
                scored.Add(new KeyValuePair<int, QuickSearchEntry>(score, entry));
            }

            // 同分时保持 Load 里排好的顺序（目录在前、名字升序）：
            // List.Sort 不稳定，所以把原始下标也塞进比较，避免每次输入同一串字
            // 结果顺序都在跳。
            var indexed = new List<Tuple<int, int, QuickSearchEntry>>(scored.Count);
            for (int i = 0; i < scored.Count; i++)
            {
                indexed.Add(Tuple.Create(scored[i].Key, i, scored[i].Value));
            }

            indexed.Sort((a, b) =>
            {
                if (a.Item1 != b.Item1) return b.Item1.CompareTo(a.Item1);
                return a.Item2.CompareTo(b.Item2);
            });

            int count = Math.Min(maxRows, indexed.Count);
            for (int i = 0; i < count; i++) result.Add(indexed[i].Item3);

            return result;
        }

        /// <summary>
        /// 打分：越像"用户想要的那个"分越高。返回 -1 表示不匹配。
        /// </summary>
        private static int Score(QuickSearchEntry entry, string[] tokens)
        {
            string name = entry.Name ?? string.Empty;
            int total = 0;

            for (int t = 0; t < tokens.Length; t++)
            {
                string token = tokens[t];
                int index = name.IndexOf(token, StringComparison.OrdinalIgnoreCase);
                if (index < 0) return -1;

                if (index == 0)
                {
                    total += 100;
                    // 整名相等 > 整名是前缀 > 只是开头几个字相同
                    if (name.Length == token.Length) total += 200;
                    else total += 60;
                }
                else
                {
                    // 出现得越靠前越可能是用户想找的
                    total += Math.Max(5, 40 - index);
                }
            }

            // 同分时目录略微优先：这类搜索多数是"跳去某个文件夹"
            if (entry.IsDirectory) total += 8;

            // 名字越长，同样命中的"可信度"越低（避免 a 命中一大堆长名字）
            total -= Math.Min(20, name.Length / 8);

            return total;
        }

        /// <summary>
        /// 输入的是不是一个"路径"而不是"关键词"。用于支持直接粘一个
        /// C:\... 或 \\服务器\共享 过去就跳。
        /// </summary>
        public static bool LooksLikePath(string query)
        {
            if (string.IsNullOrEmpty(query)) return false;

            string q = query.Trim();
            if (q.Length == 0) return false;

            if (q == ".." || q == ".") return true;
            if (q.StartsWith("~", StringComparison.Ordinal)) return true;
            if (q.StartsWith(@"\\", StringComparison.Ordinal)) return true;

            // 盘符：C: 或 C:\...
            if (q.Length >= 2 && q[1] == ':' && char.IsLetter(q[0])) return true;

            // 带分隔符的一律先当路径试一下（存在才算，见 ResolvePathQuery）
            return q.IndexOf('\\') >= 0 || q.IndexOf('/') >= 0;
        }

        /// <summary>
        /// 把输入解析成真正的路径。解析不出来（或者解析出来但不存在）返回 null，
        /// 调用方会退回成普通关键词过滤。
        /// </summary>
        public static string ResolvePathQuery(string query, string currentDirectory)
        {
            if (!LooksLikePath(query)) return null;

            string q = query.Trim().Trim('"');
            string resolved = null;

            try
            {
                if (q == "." || q == @".\")
                {
                    resolved = currentDirectory;
                }
                else if (q == ".." || q == @"..\")
                {
                    resolved = Path.GetDirectoryName(
                        (currentDirectory ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar));
                }
                else if (q.StartsWith("~", StringComparison.Ordinal))
                {
                    string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    string rest = q.TrimStart('~').TrimStart('\\', '/');
                    resolved = rest.Length == 0 ? home : Path.Combine(home, rest);
                }
                else if (Path.IsPathRooted(q))
                {
                    resolved = q;
                }
                else if (!string.IsNullOrEmpty(currentDirectory))
                {
                    resolved = Path.Combine(currentDirectory, q);
                }

                if (string.IsNullOrEmpty(resolved)) return null;

                resolved = Path.GetFullPath(resolved).TrimEnd(Path.DirectorySeparatorChar);
                if (resolved.Length == 0) return null;
                if (resolved.Length == 2 && resolved[1] == ':') resolved += "\\";   // C: → C:\

                // 只有真实存在才算（否则 "a\b" 这种关键词会被误当成路径）
                if (Directory.Exists(resolved) || File.Exists(resolved)) return resolved;
            }
            catch (Exception)
            {
                // 非法字符、路径过长 —— 当关键词处理即可
            }

            return null;
        }

        /// <summary>把绝对路径缩成"相对当前目录"的短形式，用于行右侧的说明。</summary>
        public static string DescribeLocation(string fullPath, string currentDirectory)
        {
            if (string.IsNullOrEmpty(fullPath)) return string.Empty;

            if (!string.IsNullOrEmpty(currentDirectory))
            {
                string dir = currentDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (fullPath.StartsWith(dir, StringComparison.OrdinalIgnoreCase))
                {
                    return fullPath.Substring(dir.Length);
                }
            }

            return fullPath;
        }
    }
}
