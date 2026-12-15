using System;
using System.IO;

namespace NanoExplorer.Services
{
    /// <summary>
    /// 命令行解析。被系统 Shell 调起时，第一个参数就是被双击的路径（文件夹或文件）。
    /// 支持：
    ///   NanoExplorer.exe "D:\Work"      打开指定目录
    ///   NanoExplorer.exe "D:\a.txt"     打开文件所在目录
    ///   /safe                           安全模式：不做任何注册表操作
    ///   /register                       注册接管后退出（供安装/脚本调用；可与 /autostart、/noautostart 连用）
    ///   /unregister | /restore          还原系统默认后退出
    ///   /autostart | /noautostart       写入/移除开机启动项后退出（供安装脚本调用，可与 /register 连用）
    ///   /uninstall [/silent] [/keepconfig]  卸载本程序（系统「设置 → 应用」卸载项调用）
    ///   /diag                           自检模式（等同环境变量 NANOEXPLORER_DIAG=1）
    ///   /sw                             强制软件渲染（缺省行为）
    ///   /hw                             强制硬件加速（覆盖配置，用于排查或性能优先）
    /// </summary>
    public sealed class CommandLineOptions
    {
        public bool SafeMode { get; private set; }
        public bool Register { get; private set; }
        public bool Unregister { get; private set; }
        public bool AutoStart { get; private set; }
        public bool AutoStartOff { get; private set; }
        public bool Uninstall { get; private set; }
        public bool Silent { get; private set; }
        public bool KeepConfig { get; private set; }
        public bool Diagnostics { get; private set; }

        /// <summary>命令行对渲染模式的覆盖（null = 未指定，按配置走）。</summary>
        public string RenderModeOverride { get; private set; }

        /// <summary>要打开的路径；没有则为 null。</summary>
        public string Path { get; private set; }

        public bool IsCommandOnly
        {
            get
            {
                return Register || Unregister || AutoStart || AutoStartOff || Uninstall;
            }
        }

        public static CommandLineOptions Parse(string[] args)
        {
            var options = new CommandLineOptions();
            if (args == null) return options;

            foreach (string raw in args)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;

                string arg = raw.Trim();

                if (arg[0] == '/' || arg[0] == '-')
                {
                    string flag = arg.Substring(1).Trim().ToLowerInvariant();

                    switch (flag)
                    {
                        case "safe":
                        case "safemode":
                            options.SafeMode = true;
                            break;
                        case "register":
                        case "takeover":
                            options.Register = true;
                            break;
                        case "unregister":
                        case "restore":
                            options.Unregister = true;
                            break;
                        case "autostart":
                            options.AutoStart = true;
                            break;
                        case "noautostart":
                            options.AutoStartOff = true;
                            break;
                        case "uninstall":
                            options.Uninstall = true;
                            break;
                        case "silent":
                        case "s":
                        case "quiet":
                            options.Silent = true;
                            break;
                        case "keepconfig":
                        case "keep-config":
                            options.KeepConfig = true;
                            break;
                        case "diag":
                            options.Diagnostics = true;
                            break;
                        case "sw":
                        case "software":
                            options.RenderModeOverride = RenderModeHelper.Software;
                            break;
                        case "hw":
                        case "hardware":
                            options.RenderModeOverride = RenderModeHelper.Hardware;
                            break;
                    }

                    continue;
                }

                if (arg.Length > 1 && arg[0] == '"' && arg[arg.Length - 1] == '"')
                {
                    arg = arg.Substring(1, arg.Length - 2);
                }

                if (string.IsNullOrEmpty(options.Path))
                {
                    options.Path = Normalize(arg);
                }
            }

            return options;
        }

        /// <summary>
        /// 把 Shell 传进来的参数规整成"可直接导航的目录"。
        /// 传入文件时返回其所在目录；传入无法识别的参数返回原值（交给地址解析器去判错）。
        /// </summary>
        public static string Normalize(string arg)
        {
            if (string.IsNullOrWhiteSpace(arg)) return null;

            arg = arg.Trim();

            // Shell 传 "E://" 这种“以反斜杠结尾又带引号”的参数时，命令行解析会把
            // 结尾的 \" 当成转义引号，最终拿到的是 E:"。把残余引号抹掉，
            // 否则盘根会被当成不存在的路径（用户看到的“找不到目录”）。
            arg = arg.Trim('"', '\'').Trim();
            if (arg.Length == 0) return null;

            try
            {
                if (Directory.Exists(arg)) return arg;

                if (File.Exists(arg))
                {
                    // 压缩包这类"能被当文件夹浏览"的容器：直接打开它本身，
                    // 而不是退到所在目录 —— 双击 zip 就是想看里面的内容。
                    if (ShellPathInfo.IsContainerFile(arg)) return arg;

                    // 注意：本类有一个 Path 属性，这里必须写全名，否则会被解析成该属性
                    string dir = System.IO.Path.GetDirectoryName(arg);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) return dir;
                }
            }
            catch (Exception) { }

            // 虚拟文件夹（::{CLSID}）原样交给 Shell 命名空间解析
            if (arg.StartsWith("::", StringComparison.Ordinal)) return arg;

            return arg;
        }
    }
}
