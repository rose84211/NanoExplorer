using System;

namespace NanoExplorer.Services
{
    /// <summary>
    /// 鼠标侧键去抖。
    ///
    /// 一次物理按压可能同时产生两条消息：原生视图收到 WM_XBUTTONDOWN，
    /// 鼠标驱动（罗技 / Razer 等）还会另发一条 WM_APPCOMMAND，而 WM_APPCOMMAND
    /// 在没人处理时会沿父窗口链一路往上冒 —— 于是在文件区按一下后退，
    /// 视图处理一次、主窗口钩子又处理一次，历史指针一次退两格。
    /// 这里按方向记一个极短的时间窗，同一方向的重复请求只认第一条。
    ///
    /// 窗口宽度取 120ms：同一次按压产生的多条消息间隔只有几毫秒，
    /// 而人手连续按两下的间隔通常远大于这个值。
    /// </summary>
    internal static class SideKeyGuard
    {
        private const long WindowTicks = 120 * TimeSpan.TicksPerMillisecond;

        private static long _lastBackTicks;
        private static long _lastForwardTicks;

        /// <summary>true 表示这次请求值得处理；false 表示是同一按压的重复消息。</summary>
        public static bool TryAccept(bool back)
        {
            long now = DateTime.UtcNow.Ticks;

            if (back)
            {
                if (now - _lastBackTicks < WindowTicks) return false;
                _lastBackTicks = now;
            }
            else
            {
                if (now - _lastForwardTicks < WindowTicks) return false;
                _lastForwardTicks = now;
            }

            return true;
        }
    }
}
