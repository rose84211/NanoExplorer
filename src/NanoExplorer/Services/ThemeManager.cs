using System;
using System.Windows;

namespace NanoExplorer.Services
{
    public enum ThemeKind
    {
        Light,
        Dark,
        Green
    }

    /// <summary>
    /// 主题切换：替换 Application 级合并字典实现全局换肤。
    /// 所有控件颜色都通过 DynamicResource 引用，因此无需重建窗口。
    /// </summary>
    public static class ThemeManager
    {
        private const string MarkerKey = "__NanoExplorerThemeMarker";

        public static ThemeKind Current { get; private set; }

        public static event EventHandler ThemeChanged;

        public static ThemeKind Parse(string value)
        {
            if (string.Equals(value, "Dark", StringComparison.OrdinalIgnoreCase)) return ThemeKind.Dark;
            if (string.Equals(value, "Green", StringComparison.OrdinalIgnoreCase)) return ThemeKind.Green;
            return ThemeKind.Light;
        }

        /// <summary>按「浅色 → 深色 → 护眼绿 → 浅色」循环切换（工具栏主题按钮用）。</summary>
        public static ThemeKind Toggle()
        {
            ThemeKind next = Current == ThemeKind.Light
                ? ThemeKind.Dark
                : Current == ThemeKind.Dark ? ThemeKind.Green : ThemeKind.Light;
            Apply(next);
            return next;
        }

        public static void Apply(ThemeKind kind)
        {
            var app = Application.Current;
            if (app == null) return;

            var merged = app.Resources.MergedDictionaries;

            for (int i = merged.Count - 1; i >= 0; i--)
            {
                if (merged[i].Contains(MarkerKey)) merged.RemoveAt(i);
            }

            var dictionary = new ResourceDictionary
            {
                Source = new Uri(
                    "pack://application:,,,/NanoExplorer;component/Themes/" + kind + ".xaml",
                    UriKind.Absolute)
            };
            dictionary[MarkerKey] = true;
            merged.Add(dictionary);

            Current = kind;

            var handler = ThemeChanged;
            if (handler != null) handler(null, EventArgs.Empty);
        }
    }
}
