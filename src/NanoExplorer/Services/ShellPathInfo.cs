using System;
using System.IO;
using NanoExplorer.Interop;

namespace NanoExplorer.Services
{
    /// <summary>
    /// 判断一个路径在 Shell 里到底是"文件夹"还是"普通文件"。
    ///
    /// 只看 Directory.Exists 是不够的：zip/cab 这类压缩包注册了命名空间扩展，
    /// 资源管理器把它们当文件夹打开展示内容，路径却是一个文件。判断依据用
    /// SHParseDisplayName 返回的 SFGAO_FOLDER —— 目录和这类容器都会带上它。
    /// </summary>
    public static class ShellPathInfo
    {
        private const uint SFGAO_FOLDER = 0x20000000;

        /// <summary>目录，或能被当目录浏览的容器文件（zip/cab 等）。</summary>
        public static bool IsShellFolder(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;

            if (path.StartsWith("::", StringComparison.Ordinal) ||
                path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            IntPtr pidl = IntPtr.Zero;
            try
            {
                uint attributes;
                int hr = NativeMethods.SHParseDisplayName(
                    path, IntPtr.Zero, out pidl, SFGAO_FOLDER, out attributes);

                return hr == 0 && (attributes & SFGAO_FOLDER) != 0;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (pidl != IntPtr.Zero) NativeMethods.ILFree(pidl);
            }
        }

        /// <summary>是不是"文件，但 Shell 当文件夹打开"的容器（zip、cab…）。</summary>
        public static bool IsContainerFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;

            try
            {
                if (Directory.Exists(path) || !File.Exists(path)) return false;
            }
            catch (Exception)
            {
                return false;
            }

            return IsShellFolder(path);
        }
    }
}
